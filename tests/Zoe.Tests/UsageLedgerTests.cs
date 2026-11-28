using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Zoe.AI.DependencyInjection;
using Zoe.AI.Interfaces;
using Zoe.AI.Services;
using Zoe.Application.Interfaces;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Infrastructure.DependencyInjection;

namespace Zoe.Tests;

public class UsageLedgerTests
{
    private static readonly TimeZoneInfo CustomZone = TimeZoneInfo.CreateCustomTimeZone(
        "ZoeTestPlus10",
        TimeSpan.FromHours(10),
        "Zoe Test +10",
        "Zoe Test +10",
        "Zoe Test +11",
        [
            TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(
                DateTime.MinValue.Date,
                DateTime.MaxValue.Date,
                TimeSpan.FromHours(1),
                TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 2, 0, 0), 10, 1, DayOfWeek.Sunday),
                TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new DateTime(1, 1, 1, 3, 0, 0), 4, 1, DayOfWeek.Sunday))
        ]);

    [Theory]
    [InlineData(1_000_000, 0, 0, 0, 4.00)]
    [InlineData(0, 1_000_000, 0, 0, 20.00)]
    [InlineData(0, 0, 1_000_000, 0, 0.20)]
    [InlineData(0, 0, 0, 1_000_000, 5.00)]
    [InlineData(250_000, 50_000, 500_000, 100_000, 2.60)]
    public void Cost_CalculatesExactDecimalAcrossAllFourTokenTypes(
        int inputTokens,
        int outputTokens,
        int cacheReadTokens,
        int cacheWriteTokens,
        decimal expectedUsd)
    {
        var ledger = new UsageLedger(
            new InMemoryOutboundLogRepository(),
            new FakeTimeProvider(),
            NullLogger<UsageLedger>.Instance);

        var cost = ledger.Cost(new LlmUsage(
            "claude-opus-5-5",
            inputTokens,
            outputTokens,
            cacheReadTokens,
            cacheWriteTokens));

        Assert.Equal(expectedUsd, cost);
    }

    [Fact]
    public void Cost_MatchesModelCaseInsensitivelyAndSnapshotDateAlias()
    {
        var ledger = new UsageLedger(
            new InMemoryOutboundLogRepository(),
            new FakeTimeProvider(),
            NullLogger<UsageLedger>.Instance);

        var upper = ledger.Cost(new LlmUsage("CLAUDE-OPUS-5-5", 1_000_000, 0, 0, 0));
        var dated = ledger.Cost(new LlmUsage("claude-opus-5-5-20260701", 1_000_000, 0, 0, 0));

        Assert.Equal(4.00m, upper);
        Assert.Equal(4.00m, dated);
    }

    [Fact]
    public void Cost_UnknownModel_ReturnsZeroAndLogsWarning()
    {
        var logger = new RecordingLogger<UsageLedger>();
        var ledger = new UsageLedger(
            new InMemoryOutboundLogRepository(),
            new FakeTimeProvider(),
            logger);

        var cost = ledger.Cost(new LlmUsage("claude-unknown-9", 500_000, 100_000, 50_000, 25_000));

        Assert.Equal(0m, cost);
        var warning = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Contains("claude-unknown-9", warning.Message);
    }

    [Fact]
    public void LoadPricing_ReadsConfiguredRatesAndFallsBackToDefaultsWhenAbsent()
    {
        var emptyConfig = new ConfigurationBuilder().Build();
        var defaultPricing = UsageLedger.LoadPricing(emptyConfig);
        Assert.True(defaultPricing.ContainsKey("claude-opus-5-5"));

        var customConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Claude:Pricing:claude-custom:InputPerMTok"] = "3.50",
                ["Claude:Pricing:claude-custom:OutputPerMTok"] = "15.00",
                ["Claude:Pricing:claude-custom:CacheReadPerMTok"] = "0.30",
                ["Claude:Pricing:claude-custom:CacheWritePerMTok"] = "4.25"
            })
            .Build();

        var ledger = new UsageLedger(
            new InMemoryOutboundLogRepository(),
            new FakeTimeProvider(),
            NullLogger<UsageLedger>.Instance,
            UsageLedger.LoadPricing(customConfig));

        var cost = ledger.Cost(new LlmUsage("claude-custom", 1_000_000, 1_000_000, 1_000_000, 1_000_000));
        Assert.Equal(23.05m, cost);
    }

    [Fact]
    public async Task MonthToDateAndBreakdown_UseLocalCalendarMonthBoundariesAndGroupByJob()
    {
        // Local time is 2026-11-15 12:00 +11:00 (DST active in CustomZone).
        var clock = new FakeTimeProvider(LocalDay.At(new DateOnly(2026, 11, 15), new TimeOnly(12, 0), CustomZone));
        clock.SetLocalTimeZone(CustomZone);

        var logRepo = new InMemoryOutboundLogRepository();
        var novStart = LocalDay.Range(new DateOnly(2026, 11, 1), CustomZone).Start; // 2026-10-31 13:00Z
        var decStart = LocalDay.Range(new DateOnly(2026, 12, 1), CustomZone).Start; // 2026-11-30 13:00Z

        // 1 second before local November 1 -> belongs to October, excluded.
        await logRepo.AddAsync(LogEntry(novStart.AddSeconds(-1), nameof(LlmJob.Nudge), 9.99m));
        // Exactly local November 1 00:00 (which is still October 31 in UTC!) -> included.
        await logRepo.AddAsync(LogEntry(novStart, nameof(LlmJob.Nudge), 1.25m));
        await logRepo.AddAsync(LogEntry(novStart.AddDays(5), nameof(LlmJob.Nudge), 0.75m));
        await logRepo.AddAsync(LogEntry(novStart.AddDays(10), nameof(LlmJob.DailyReflection), 3.50m));
        await logRepo.AddAsync(LogEntry(novStart.AddDays(12), nameof(LlmJob.Chat), null));
        await logRepo.AddAsync(LogEntry(novStart.AddDays(13), "UnknownJobName", 0.50m));
        // Exactly local December 1 00:00 -> belongs to December, excluded.
        await logRepo.AddAsync(LogEntry(decStart, nameof(LlmJob.WeeklyReview), 8.88m));

        var ledger = new UsageLedger(logRepo, clock, NullLogger<UsageLedger>.Instance);

        var monthToDate = await ledger.GetMonthToDateAsync();
        Assert.Equal(6.00m, monthToDate);

        var breakdown = await ledger.GetMonthBreakdownAsync();
        Assert.Equal(3, breakdown.Count);
        Assert.Equal((LlmJob.DailyReflection, 1, 3.50m), breakdown[0]);
        Assert.Equal((LlmJob.Nudge, 2, 2.00m), breakdown[1]);
        Assert.Equal((LlmJob.Chat, 1, 0m), breakdown[2]);
    }

    [Fact]
    public async Task RedactingLlmClient_PopulatesCostUsdOnOutboundLogEntry()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 10, 9, 0, 0, TimeSpan.Zero));
        var logRepo = new InMemoryOutboundLogRepository();
        var ledger = new UsageLedger(logRepo, clock, NullLogger<UsageLedger>.Instance);
        var settingsRepo = new InMemorySettingsRepository(new UserSettings { MonthlyBudgetUsd = 15m });

        var inner = new CountingLlmClient(_ => new LlmResponse(
            "Focus on your priority.",
            new LlmUsage("claude-opus-5-5", 100_000, 50_000, 500_000, 100_000),
            IsFallback: false));

        var client = new RedactingLlmClient(
            inner,
            OutboundRedactor.CreateDefault(),
            logRepo,
            clock,
            ledger,
            settingsRepo);

        var response = await client.CompleteAsync(new LlmRequest(LlmJob.Nudge, LlmEffort.Low, "System", "Prompt"));

        Assert.False(response.IsFallback);
        Assert.Equal(1, inner.Calls);
        var entry = Assert.Single(logRepo.Entries);
        // 100k*4 + 50k*20 + 500k*0.2 + 100k*5 = 400k + 1M + 100k + 500k = 2.00 USD
        Assert.Equal(2.00m, entry.CostUsd);
        Assert.Equal(2.00m, await ledger.GetMonthToDateAsync());
    }

    [Fact]
    public async Task BudgetGuard_FallsBackAtCapNotifiesOncePerMonthSurvivesRestartAndResetsNextMonth()
    {
        var clock = new FakeTimeProvider(LocalDay.At(new DateOnly(2026, 11, 10), new TimeOnly(9, 0), CustomZone));
        clock.SetLocalTimeZone(CustomZone);

        var logRepo = new InMemoryOutboundLogRepository();
        var ledger = new UsageLedger(logRepo, clock, NullLogger<UsageLedger>.Instance);
        var settingsRepo = new InMemorySettingsRepository(new UserSettings { MonthlyBudgetUsd = 2.00m });
        var eventStore = new InMemoryEventStore();
        var eventBus = new RecordingEventBus(eventStore);
        var notifications = new RecordingNotificationService();

        // Each live call costs exactly $1.00 (250k input tokens * $4/MTok).
        var inner = new CountingLlmClient(_ => new LlmResponse(
            "Live Claude answer",
            new LlmUsage("claude-opus-5-5", 250_000, 0, 0, 0),
            IsFallback: false));

        RedactingLlmClient CreateClient() => new(
            inner,
            OutboundRedactor.CreateDefault(),
            logRepo,
            clock,
            ledger,
            settingsRepo,
            new RuleBasedLlmClient(),
            eventBus,
            notifications,
            eventStore: eventStore);

        var client = CreateClient();

        // Call 1 & 2 in November bring spend to $2.00 (at the cap).
        var first = await client.CompleteAsync(new LlmRequest(LlmJob.Nudge, LlmEffort.Low, "Sys", "One"));
        var second = await client.CompleteAsync(new LlmRequest(LlmJob.Nudge, LlmEffort.Low, "Sys", "Two"));
        Assert.False(first.IsFallback);
        Assert.False(second.IsFallback);
        Assert.Equal(2, inner.Calls);
        Assert.Empty(eventBus.Published);
        Assert.Empty(notifications.InfoNotices);

        // Call 3 in November is at the cap -> falls back without calling inner, notifies once.
        var third = await client.CompleteAsync(new LlmRequest(LlmJob.Nudge, LlmEffort.Low, "Sys", "Three"));
        Assert.True(third.IsFallback);
        Assert.Null(third.Usage);
        Assert.Equal(2, inner.Calls);

        var novEvent = Assert.Single(eventBus.Published);
        Assert.Equal(EventType.BudgetReached, novEvent.Type);
        Assert.Equal("2026-11", novEvent.Payload.Get("month"));

        var novNotice = Assert.Single(notifications.InfoNotices);
        Assert.Equal("Claude budget reached", novNotice.Title);
        Assert.Equal("Claude budget reached — Zoe will use offline messages until December 1.", novNotice.Message);

        // Call 4 in November -> falls back again, NO duplicate event or notification.
        var fourth = await client.CompleteAsync(new LlmRequest(LlmJob.DailyReflection, LlmEffort.Medium, "Sys", "Four"));
        Assert.True(fourth.IsFallback);
        Assert.Equal(2, inner.Calls);
        Assert.Single(eventBus.Published);
        Assert.Single(notifications.InfoNotices);

        // Simulated restart in the same month: fresh RedactingLlmClient reads BudgetReached from IEventStore.
        var restartedClient = CreateClient();
        var fifth = await restartedClient.CompleteAsync(new LlmRequest(LlmJob.Chat, LlmEffort.Low, "Sys", "Five"));
        Assert.True(fifth.IsFallback);
        Assert.Equal(2, inner.Calls);
        Assert.Single(eventBus.Published);
        Assert.Single(notifications.InfoNotices);

        // Advance into December (local calendar month boundary) -> spend resets, calls reach inner again!
        var dec1Local = LocalDay.At(new DateOnly(2026, 12, 1), new TimeOnly(0, 5), CustomZone);
        clock.Advance(dec1Local - clock.GetUtcNow());

        Assert.Equal(0m, await ledger.GetMonthToDateAsync());

        var dec1 = await restartedClient.CompleteAsync(new LlmRequest(LlmJob.Nudge, LlmEffort.Low, "Sys", "Dec 1"));
        var dec2 = await restartedClient.CompleteAsync(new LlmRequest(LlmJob.Nudge, LlmEffort.Low, "Sys", "Dec 2"));
        Assert.False(dec1.IsFallback);
        Assert.False(dec2.IsFallback);
        Assert.Equal(4, inner.Calls);

        // Third call in December hits cap -> notifies once for December with "January 1".
        var dec3 = await restartedClient.CompleteAsync(new LlmRequest(LlmJob.Nudge, LlmEffort.Low, "Sys", "Dec 3"));
        var dec4 = await restartedClient.CompleteAsync(new LlmRequest(LlmJob.Nudge, LlmEffort.Low, "Sys", "Dec 4"));
        Assert.True(dec3.IsFallback);
        Assert.True(dec4.IsFallback);
        Assert.Equal(4, inner.Calls);

        Assert.Equal(2, eventBus.Published.Count);
        Assert.Equal("2026-12", eventBus.Published[1].Payload.Get("month"));

        Assert.Equal(2, notifications.InfoNotices.Count);
        Assert.Equal("Claude budget reached — Zoe will use offline messages until January 1.", notifications.InfoNotices[1].Message);
    }

    [Fact]
    public async Task AddZoeAi_WiresUsageLedgerAndSqliteBudgetPersistenceEndToEnd()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"zoe-usage-{Guid.NewGuid():N}.db");
        try
        {
            var clock = new FakeTimeProvider(LocalDay.At(new DateOnly(2026, 11, 20), new TimeOnly(10, 0), CustomZone));
            clock.SetLocalTimeZone(CustomZone);

            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:ZoeDatabase"] = $"Data Source={dbPath}",
                    ["Claude:Pricing:claude-opus-5-5:InputPerMTok"] = "4.00",
                    ["Claude:Pricing:claude-opus-5-5:OutputPerMTok"] = "20.00",
                    ["Claude:Pricing:claude-opus-5-5:CacheReadPerMTok"] = "0.20",
                    ["Claude:Pricing:claude-opus-5-5:CacheWritePerMTok"] = "5.00"
                })
                .Build();

            var notifications = new RecordingNotificationService();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<IConfiguration>(configuration);
            services.AddSingleton<TimeProvider>(clock);
            services.AddZoeInfrastructure(configuration);
            services.AddZoeAi();
            services.AddSingleton<INotificationService>(notifications);

            await using var provider = services.BuildServiceProvider();
            await provider.MigrateZoeDatabaseAsync();

            var settingsRepo = provider.GetRequiredService<ISettingsRepository>();
            await settingsRepo.SaveAsync(new UserSettings { MonthlyBudgetUsd = 5.00m });

            var logRepo = provider.GetRequiredService<IOutboundLogRepository>();
            await logRepo.AddAsync(LogEntry(clock.GetUtcNow().AddHours(-1), nameof(LlmJob.DailyReflection), 5.00m));

            var ledger = provider.GetRequiredService<IUsageLedger>();
            Assert.Equal(5.00m, await ledger.GetMonthToDateAsync());

            var llmClient = provider.GetRequiredService<ILlmClient>();
            var response = await llmClient.CompleteAsync(new LlmRequest(LlmJob.Nudge, LlmEffort.Low, "Sys", "Hello"));
            Assert.True(response.IsFallback);

            var notice = Assert.Single(notifications.InfoNotices);
            Assert.Equal("Claude budget reached — Zoe will use offline messages until December 1.", notice.Message);

            using var scope = provider.CreateScope();
            var eventStore = scope.ServiceProvider.GetRequiredService<IEventStore>();
            var budgetEvents = await eventStore.GetByTypeAsync(EventType.BudgetReached);
            var storedEvent = Assert.Single(budgetEvents);
            Assert.Equal("2026-11", storedEvent.Payload.Get("month"));
        }
        finally
        {
            TestDatabase.Delete(dbPath);
        }
    }

    private static OutboundLogEntry LogEntry(DateTimeOffset at, string job, decimal? costUsd) => new()
    {
        At = at,
        Job = job,
        StablePrefix = "System",
        Prompt = "Prompt",
        ResponseText = "Response",
        CostUsd = costUsd,
        IsFallback = costUsd is null
    };

    private sealed class CountingLlmClient(Func<LlmRequest, LlmResponse> responder) : ILlmClient
    {
        public int Calls { get; private set; }

        public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct = default)
        {
            Calls++;
            return Task.FromResult(responder(request));
        }
    }

    private sealed class InMemoryOutboundLogRepository : IOutboundLogRepository
    {
        public List<OutboundLogEntry> Entries { get; } = [];

        public Task AddAsync(OutboundLogEntry entry, CancellationToken cancellationToken = default)
        {
            Entries.Add(entry);
            return Task.CompletedTask;
        }

        public Task UpdateAsync(OutboundLogEntry entry, CancellationToken cancellationToken = default)
        {
            var index = Entries.FindIndex(e => e.Id == entry.Id);
            if (index >= 0)
            {
                Entries[index] = entry;
            }

            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<OutboundLogEntry>> GetRecentAsync(int limit = 200, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<OutboundLogEntry>>(Entries.OrderByDescending(e => e.At).Take(limit).ToList());

        public Task<IReadOnlyList<OutboundLogEntry>> GetByTimeRangeAsync(
            DateTimeOffset from,
            DateTimeOffset to,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<OutboundLogEntry>>(
                Entries.Where(e => e.At >= from && e.At < to).OrderBy(e => e.At).ToList());

        public Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default) =>
            Task.FromResult(Entries.RemoveAll(e => e.At < cutoff));

        public Task ClearAsync(CancellationToken cancellationToken = default)
        {
            Entries.Clear();
            return Task.CompletedTask;
        }
    }

    private sealed class InMemorySettingsRepository(UserSettings? initial) : ISettingsRepository
    {
        public UserSettings? Current { get; private set; } = initial;

        public Task<UserSettings?> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Current);

        public Task SaveAsync(UserSettings settings, CancellationToken cancellationToken = default)
        {
            Current = settings;
            return Task.CompletedTask;
        }
    }

    private sealed class InMemoryEventStore : IEventStore
    {
        public List<ActivityEvent> Events { get; } = [];

        public Task AppendAsync(ActivityEvent activityEvent, CancellationToken cancellationToken = default)
        {
            Events.Add(activityEvent);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ActivityEvent>> GetByTimeRangeAsync(
            DateTimeOffset from,
            DateTimeOffset to,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ActivityEvent>>(
                Events.Where(e => e.Timestamp >= from && e.Timestamp < to).ToList());

        public Task<IReadOnlyList<ActivityEvent>> GetByTypeAsync(
            EventType type,
            DateTimeOffset? from = null,
            DateTimeOffset? to = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ActivityEvent>>(
                Events.Where(e =>
                    e.Type == type &&
                    (!from.HasValue || e.Timestamp >= from.Value) &&
                    (!to.HasValue || e.Timestamp < to.Value)).ToList());
    }

    private sealed class RecordingEventBus(InMemoryEventStore store) : IEventBus
    {
        public List<ActivityEvent> Published { get; } = [];

        public async Task PublishAsync(ActivityEvent activityEvent, CancellationToken cancellationToken = default)
        {
            Published.Add(activityEvent);
            await store.AppendAsync(activityEvent, cancellationToken);
        }

        public IDisposable Subscribe<THandler>() where THandler : IEventHandler => NullScope.Instance;
    }

    private sealed class RecordingNotificationService : INotificationService
    {
        public List<(string Title, string Message)> InfoNotices { get; } = [];

        public Task ShowInterventionAsync(Intervention intervention, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task ShowInfoAsync(string title, string message, CancellationToken cancellationToken = default)
        {
            InfoNotices.Add((title, message));
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add((logLevel, formatter(state, exception)));
        }
    }

    private sealed class NullScope : IDisposable
    {
        public static readonly NullScope Instance = new();

        public void Dispose()
        {
        }
    }
}
