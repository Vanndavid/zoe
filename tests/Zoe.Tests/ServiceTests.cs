using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Zoe.Application.Interfaces;
using Zoe.Application.Services;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Domain.ValueObjects;
using Zoe.Infrastructure.DependencyInjection;
using Zoe.Infrastructure.Persistence;

namespace Zoe.Tests;

public class ContextServiceTests : IAsyncLifetime
{
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"zoe-ctx-{Guid.NewGuid():N}.db");
    private ServiceProvider _serviceProvider = null!;

    public async Task InitializeAsync()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContextFactory<ZoeDbContext>(options => options.UseSqlite($"Data Source={_databasePath}"));
        services.AddScoped<IEventStore, EventStoreRepository>();
        services.AddSingleton<IGoalRepository, SqliteGoalRepository>();
        services.AddScoped<IContextService, ContextService>();

        _serviceProvider = services.BuildServiceProvider();
        await _serviceProvider.MigrateZoeDatabaseAsync();

        var goalRepo = _serviceProvider.GetRequiredService<IGoalRepository>();
        await goalRepo.AddAsync(new Goal { Name = "Finish Login System", Priority = 1 });
    }

    public async Task DisposeAsync()
    {
        await _serviceProvider.DisposeAsync();
        TestDatabase.Delete(_databasePath);
    }

    [Fact]
    public async Task GetCurrentContextAsync_DetectsProductiveActivity()
    {
        using var scope = _serviceProvider.CreateScope();
        var eventStore = scope.ServiceProvider.GetRequiredService<IEventStore>();
        var contextService = scope.ServiceProvider.GetRequiredService<IContextService>();

        await eventStore.AppendAsync(ActivityEvent.Create(
            EventType.WindowChanged,
            "WindowMonitor",
            EventPayload.FromDictionary(new Dictionary<string, string>
            {
                ["application"] = "devenv",
                ["windowTitle"] = "AuthenticationService.cs"
            })));

        var context = await contextService.GetCurrentContextAsync();

        Assert.Equal("devenv", context.ActiveApplication);
        Assert.Equal("High", context.FocusLevel);
        Assert.True(context.GoalAlignmentPercent >= 80);
        Assert.NotEmpty(context.Evidence);
    }

    [Fact]
    public async Task GetCurrentContextAsync_StaysIdleAfterInterventionEvent()
    {
        using var scope = _serviceProvider.CreateScope();
        var eventStore = scope.ServiceProvider.GetRequiredService<IEventStore>();
        var contextService = scope.ServiceProvider.GetRequiredService<IContextService>();
        var baseTime = DateTimeOffset.UtcNow.AddMinutes(-10);

        await eventStore.AppendAsync(ActivityEvent.Create(
            EventType.WindowChanged,
            "WindowMonitor",
            EventPayload.FromDictionary(new Dictionary<string, string>
            {
                ["application"] = "chrome",
                ["windowTitle"] = "Reddit"
            }),
            timestamp: baseTime));
        await eventStore.AppendAsync(ActivityEvent.Create(
            EventType.IdleStarted, "IdleMonitor", timestamp: baseTime.AddMinutes(2)));
        await eventStore.AppendAsync(ActivityEvent.Create(
            EventType.InterventionTriggered, "InterventionDelivery", timestamp: baseTime.AddMinutes(5)));

        var context = await contextService.GetCurrentContextAsync();

        Assert.Equal("Idle", context.EstimatedState);
    }
}

public class RuleEngineTests
{
    [Fact]
    public void Evaluate_IncreasesDistractionScoreForDistractionApp()
    {
        var engine = new RuleEngine();
        var context = new Context
        {
            ActiveApplication = "chrome",
            GoalAlignmentPercent = 30,
            FocusLevel = "Low",
            RiskLevel = "High",
            Evidence = ["Active application: chrome"]
        };

        var result = engine.Evaluate(context, new UserSettings());

        Assert.True(result.DistractionScore >= 40);
        Assert.Contains("DistractionAppDetected", result.TriggeredRules);
    }

    [Fact]
    public void Evaluate_SuppressesDuringDeepWork()
    {
        var engine = new RuleEngine();
        var context = new Context
        {
            FocusLevel = "High",
            RiskLevel = "Low",
            GoalAlignmentPercent = 90,
            Evidence = []
        };

        var result = engine.Evaluate(context, new UserSettings());

        Assert.True(result.ShouldSuppressIntervention);
        Assert.Contains("DeepWorkProtection", result.TriggeredRules);
    }

    [Fact]
    public void Evaluate_SuppressesWhenUserIsIdle()
    {
        var engine = new RuleEngine();
        var context = new Context
        {
            GeneratedAt = AtLocalTime(10, 0),
            ActiveApplication = "chrome",
            GoalAlignmentPercent = 30,
            FocusLevel = "Low",
            RiskLevel = "High",
            EstimatedState = "Idle",
            Evidence = []
        };

        var result = engine.Evaluate(context, new UserSettings());

        Assert.True(result.ShouldSuppressIntervention);
        Assert.Contains("UserIdle", result.TriggeredRules);
    }

    [Fact]
    public void Evaluate_SuppressesOutsideWorkHoursOnly()
    {
        var engine = new RuleEngine();
        var settings = new UserSettings { WorkDayStart = new TimeOnly(9, 0), WorkDayEnd = new TimeOnly(17, 0) };

        var evening = engine.Evaluate(DistractedAt(AtLocalTime(22, 0)), settings);
        var midMorning = engine.Evaluate(DistractedAt(AtLocalTime(10, 30)), settings);

        Assert.True(evening.ShouldSuppressIntervention);
        Assert.Contains("OutsideWorkHours", evening.TriggeredRules);
        Assert.False(midMorning.ShouldSuppressIntervention);
        Assert.DoesNotContain("OutsideWorkHours", midMorning.TriggeredRules);
    }

    [Theory]
    [InlineData(11, 59, false)]
    [InlineData(12, 0, true)]
    [InlineData(12, 30, true)]
    [InlineData(12, 59, true)]
    [InlineData(13, 0, false)]
    [InlineData(15, 0, false)]
    public void Evaluate_QuietHoursSameDayRange_SuppressesOnlyInsideRange(int hour, int minute, bool expectQuiet)
    {
        var zone = LocalDayTests.CreateDstZone();
        var clock = new FakeTimeProvider();
        clock.SetLocalTimeZone(zone);
        var engine = new RuleEngine(clock);
        var settings = new UserSettings
        {
            WorkDayStart = new TimeOnly(9, 0),
            WorkDayEnd = new TimeOnly(17, 0),
            QuietHoursStart = new TimeOnly(12, 0),
            QuietHoursEnd = new TimeOnly(13, 0)
        };
        var at = LocalDay.At(new DateOnly(2026, 6, 15), new TimeOnly(hour, minute), zone);

        var result = engine.Evaluate(DistractedAt(at), settings);

        Assert.Equal(expectQuiet, result.ShouldSuppressIntervention);
        if (expectQuiet)
        {
            Assert.Contains("QuietHours", result.TriggeredRules);
        }
        else
        {
            Assert.DoesNotContain("QuietHours", result.TriggeredRules);
        }
    }

    [Theory]
    [InlineData(21, 59, false)]
    [InlineData(22, 0, true)]
    [InlineData(23, 30, true)]
    [InlineData(0, 0, true)]
    [InlineData(3, 15, true)]
    [InlineData(6, 59, true)]
    [InlineData(7, 0, false)]
    [InlineData(14, 0, false)]
    public void Evaluate_QuietHoursCrossingMidnight_SuppressesBeforeAndAfterMidnightOnly(int hour, int minute, bool expectQuiet)
    {
        var zone = LocalDayTests.CreateDstZone();
        var clock = new FakeTimeProvider();
        clock.SetLocalTimeZone(zone);
        var engine = new RuleEngine(clock);
        var settings = new UserSettings
        {
            WorkDayStart = TimeOnly.MinValue,
            WorkDayEnd = TimeOnly.MaxValue,
            QuietHoursStart = new TimeOnly(22, 0),
            QuietHoursEnd = new TimeOnly(7, 0)
        };
        var at = LocalDay.At(new DateOnly(2026, 6, 15), new TimeOnly(hour, minute), zone);

        var result = engine.Evaluate(DistractedAt(at), settings);

        Assert.Equal(expectQuiet, result.ShouldSuppressIntervention);
        if (expectQuiet)
        {
            Assert.Contains("QuietHours", result.TriggeredRules);
        }
        else
        {
            Assert.DoesNotContain("QuietHours", result.TriggeredRules);
        }
    }

    [Fact]
    public void Evaluate_WhenQuietHoursNotConfigured_DoesNotSuppress()
    {
        var zone = LocalDayTests.CreateDstZone();
        var clock = new FakeTimeProvider();
        clock.SetLocalTimeZone(zone);
        var engine = new RuleEngine(clock);
        var settings = new UserSettings
        {
            WorkDayStart = new TimeOnly(9, 0),
            WorkDayEnd = new TimeOnly(17, 0),
            QuietHoursStart = null,
            QuietHoursEnd = null
        };
        var at = LocalDay.At(new DateOnly(2026, 6, 15), new TimeOnly(12, 30), zone);

        var result = engine.Evaluate(DistractedAt(at), settings);

        Assert.False(result.ShouldSuppressIntervention);
        Assert.DoesNotContain("QuietHours", result.TriggeredRules);
    }

    private static DateTimeOffset AtLocalTime(int hour, int minute) =>
        new(DateTime.Today.AddHours(hour).AddMinutes(minute));

    private static Context DistractedAt(DateTimeOffset generatedAt) => new()
    {
        GeneratedAt = generatedAt,
        ActiveApplication = "chrome",
        GoalAlignmentPercent = 30,
        FocusLevel = "Low",
        RiskLevel = "High",
        EstimatedState = "Active",
        Evidence = []
    };
}

public class DecisionEngineTests : IAsyncLifetime
{
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"zoe-dec-{Guid.NewGuid():N}.db");
    private ServiceProvider _serviceProvider = null!;

    public async Task InitializeAsync()
    {
        var services = new ServiceCollection();
        services.AddDbContextFactory<ZoeDbContext>(options => options.UseSqlite($"Data Source={_databasePath}"));
        services.AddScoped<IEventStore, EventStoreRepository>();
        services.AddScoped<IDecisionEngine, DecisionEngine>();

        _serviceProvider = services.BuildServiceProvider();
        await _serviceProvider.MigrateZoeDatabaseAsync();
    }

    public async Task DisposeAsync()
    {
        await _serviceProvider.DisposeAsync();
        TestDatabase.Delete(_databasePath);
    }

    [Theory]
    [InlineData(5, false)]
    [InlineData(20, true)]
    public async Task DecideAsync_AppliesCooldownFromStoredInterventions(int minutesSinceLast, bool expectIntervention)
    {
        using (var seedScope = _serviceProvider.CreateScope())
        {
            await seedScope.ServiceProvider.GetRequiredService<IEventStore>().AppendAsync(ActivityEvent.Create(
                EventType.InterventionTriggered,
                "InterventionDelivery",
                timestamp: DateTimeOffset.UtcNow.AddMinutes(-minutesSinceLast)));
        }

        // A fresh scope gets a fresh DecisionEngine, as each background check does.
        using var scope = _serviceProvider.CreateScope();
        var decisionEngine = scope.ServiceProvider.GetRequiredService<IDecisionEngine>();

        var decision = await decisionEngine.DecideAsync(
            new Context { ActiveApplication = "chrome", GoalAlignmentPercent = 30, FocusLevel = "Low" },
            new RuleEvaluationResult { DistractionScore = 90 },
            new UserSettings { InterventionCooldownMinutes = 15 });

        Assert.Equal(expectIntervention, decision is not null);
    }

    [Fact]
    public async Task DecideAsync_CapsInterventionsPerHour()
    {
        using (var seedScope = _serviceProvider.CreateScope())
        {
            var eventStore = seedScope.ServiceProvider.GetRequiredService<IEventStore>();
            foreach (var minutesAgo in new[] { 50, 35, 20 })
            {
                await eventStore.AppendAsync(ActivityEvent.Create(
                    EventType.InterventionTriggered,
                    "InterventionDelivery",
                    timestamp: DateTimeOffset.UtcNow.AddMinutes(-minutesAgo)));
            }
        }

        using var scope = _serviceProvider.CreateScope();
        var decisionEngine = scope.ServiceProvider.GetRequiredService<IDecisionEngine>();

        var decision = await decisionEngine.DecideAsync(
            new Context { ActiveApplication = "chrome", GoalAlignmentPercent = 30, FocusLevel = "Low" },
            new RuleEvaluationResult { DistractionScore = 90 },
            new UserSettings { InterventionCooldownMinutes = 15 });

        Assert.Null(decision);
    }

    [Theory]
    [InlineData(1, 1, false)]
    [InlineData(2, 2, false)]
    [InlineData(2, 3, true)]
    [InlineData(4, 4, false)]
    [InlineData(4, 5, true)]
    public async Task DecideAsync_UsesMaxInterventionsPerHourFromSettings(
        int recentCount,
        int maxPerHour,
        bool expectIntervention)
    {
        var now = new DateTimeOffset(2026, 6, 15, 14, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(now);

        using (var seedScope = _serviceProvider.CreateScope())
        {
            var eventStore = seedScope.ServiceProvider.GetRequiredService<IEventStore>();
            for (var i = 0; i < recentCount; i++)
            {
                await eventStore.AppendAsync(ActivityEvent.Create(
                    EventType.InterventionTriggered,
                    "InterventionDelivery",
                    timestamp: now.AddMinutes(-(55 - i * 10))));
            }
        }

        using var scope = _serviceProvider.CreateScope();
        var eventStoreForEngine = scope.ServiceProvider.GetRequiredService<IEventStore>();
        var decisionEngine = new DecisionEngine(eventStoreForEngine, clock);

        var decision = await decisionEngine.DecideAsync(
            new Context { ActiveApplication = "chrome", GoalAlignmentPercent = 30, FocusLevel = "Low" },
            new RuleEvaluationResult { DistractionScore = 90 },
            new UserSettings
            {
                InterventionCooldownMinutes = 5,
                MaxInterventionsPerHour = maxPerHour
            });

        Assert.Equal(expectIntervention, decision is not null);
    }
}

public class MemoryServiceTests : IAsyncLifetime
{
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"zoe-mem-{Guid.NewGuid():N}.db");
    private ServiceProvider _serviceProvider = null!;

    public async Task InitializeAsync()
    {
        var services = new ServiceCollection();
        services.AddDbContextFactory<ZoeDbContext>(options => options.UseSqlite($"Data Source={_databasePath}"));
        services.AddScoped<IEventStore, EventStoreRepository>();
        services.AddSingleton<IMemoryRepository, SqliteMemoryRepository>();
        services.AddScoped<IMemoryService, MemoryService>();

        _serviceProvider = services.BuildServiceProvider();
        await _serviceProvider.MigrateZoeDatabaseAsync();
    }

    public async Task DisposeAsync()
    {
        await _serviceProvider.DisposeAsync();
        TestDatabase.Delete(_databasePath);
    }

    [Fact]
    public async Task ExtractMemoriesFromHistoryAsync_DetectsDistractionPattern()
    {
        using var scope = _serviceProvider.CreateScope();
        var eventStore = scope.ServiceProvider.GetRequiredService<IEventStore>();
        var memoryService = scope.ServiceProvider.GetRequiredService<IMemoryService>();
        var baseTime = DateTimeOffset.UtcNow;

        for (var i = 0; i < 5; i++)
        {
            await eventStore.AppendAsync(ActivityEvent.Create(
                EventType.WindowChanged,
                "WindowMonitor",
                EventPayload.FromDictionary(new Dictionary<string, string>
                {
                    ["application"] = "chrome",
                    ["windowTitle"] = "Reddit"
                }),
                timestamp: baseTime.AddMinutes(i)));
        }

        await memoryService.ExtractMemoriesFromHistoryAsync();
        var memories = await memoryService.GetRelevantMemoriesAsync();

        Assert.Contains(memories, m => m.Category == "DistractionPattern");
    }
}

public class StatisticsServiceTests : IAsyncLifetime
{
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"zoe-stats-{Guid.NewGuid():N}.db");
    private readonly TimeZoneInfo _zone = LocalDayTests.CreateDstZone();
    private readonly FakeTimeProvider _clock = new();
    private ServiceProvider _serviceProvider = null!;

    public async Task InitializeAsync()
    {
        _clock.SetLocalTimeZone(_zone);

        var services = new ServiceCollection();
        services.AddDbContextFactory<ZoeDbContext>(options => options.UseSqlite($"Data Source={_databasePath}"));
        services.AddSingleton<TimeProvider>(_clock);
        services.AddScoped<IEventStore, EventStoreRepository>();
        services.AddScoped<IStatisticsService, StatisticsService>();

        _serviceProvider = services.BuildServiceProvider();
        await _serviceProvider.MigrateZoeDatabaseAsync();
    }

    public async Task DisposeAsync()
    {
        await _serviceProvider.DisposeAsync();
        TestDatabase.Delete(_databasePath);
    }

    [Fact]
    public async Task GetDailySummaryAsync_ThreeHoursRecordedActivity_ReportsThreeHoursActiveTime()
    {
        var day = new DateOnly(2026, 6, 15);
        _clock.SetUtcNow(LocalDay.At(day.AddDays(1), new TimeOnly(9, 0), _zone));
        var session = Guid.NewGuid();

        await SeedAsync(
            WindowEvent("devenv", LocalDay.At(day, new TimeOnly(9, 0), _zone), session),
            WindowEvent("chrome", LocalDay.At(day, new TimeOnly(11, 0), _zone), session),
            ActivityEvent.Create(EventType.IdleStarted, "IdleMonitor", sessionId: session,
                timestamp: LocalDay.At(day, new TimeOnly(12, 0), _zone)),
            ActivityEvent.Create(EventType.IdleEnded, "IdleMonitor", sessionId: session,
                timestamp: LocalDay.At(day, new TimeOnly(12, 30), _zone)));

        var summary = await GetDailySummaryAsync(day);

        Assert.Equal(TimeSpan.FromHours(3), summary.TotalActiveTime);
        Assert.Equal(TimeSpan.FromHours(2), summary.FocusTime);
        Assert.Equal(TimeSpan.FromMinutes(30), summary.TotalIdleTime);
        Assert.Equal(66.7, summary.GoalAlignmentPercent);
    }

    [Fact]
    public async Task GetDailySummaryAsync_DayCrossingLocalMidnight_UsesLocalDayAndClipsCarryover()
    {
        var day1 = new DateOnly(2026, 1, 15);
        var day2 = new DateOnly(2026, 1, 16);
        _clock.SetUtcNow(LocalDay.At(day2.AddDays(1), new TimeOnly(10, 0), _zone));
        var session = Guid.NewGuid();

        await SeedAsync(
            // 21:00-22:00 local on day1 is 02:00-03:00 UTC on day2 — must NOT appear in day2.
            WindowEvent("chrome", LocalDay.At(day1, new TimeOnly(21, 0), _zone), session),
            ActivityEvent.Create(EventType.IdleStarted, "IdleMonitor", sessionId: session,
                timestamp: LocalDay.At(day1, new TimeOnly(22, 0), _zone)),
            ActivityEvent.Create(EventType.IdleEnded, "IdleMonitor", sessionId: session,
                timestamp: LocalDay.At(day1, new TimeOnly(23, 30), _zone)),
            // Active window spans local midnight: 23:30 day1 -> 00:30 day2.
            WindowEvent("Code", LocalDay.At(day1, new TimeOnly(23, 30), _zone), session),
            WindowEvent("chrome", LocalDay.At(day2, new TimeOnly(0, 30), _zone), session),
            ActivityEvent.Create(EventType.IdleStarted, "IdleMonitor", sessionId: session,
                timestamp: LocalDay.At(day2, new TimeOnly(1, 0), _zone)),
            ActivityEvent.Create(EventType.IdleEnded, "IdleMonitor", sessionId: session,
                timestamp: LocalDay.At(day2, new TimeOnly(1, 15), _zone)));

        var summary = await GetDailySummaryAsync(day2);

        Assert.Equal(TimeSpan.FromHours(1), summary.TotalActiveTime);
        Assert.Equal(TimeSpan.FromMinutes(30), summary.FocusTime);
        Assert.Equal(TimeSpan.FromMinutes(15), summary.TotalIdleTime);
        Assert.Equal(2, summary.TopApplications.Count);
        Assert.Contains(summary.TopApplications, a => a.Application == "Code" && a.Duration == TimeSpan.FromMinutes(30));
        Assert.Contains(summary.TopApplications, a => a.Application == "chrome" && a.Duration == TimeSpan.FromMinutes(30));
    }

    [Fact]
    public async Task GetDailySummaryAsync_SpringForward23HourDay_MeasuresExactElapsedTime()
    {
        // 2026-03-08: 02:00 -> 03:00 (23-hour day).
        var springForward = new DateOnly(2026, 3, 8);
        _clock.SetUtcNow(LocalDay.At(springForward.AddDays(2), new TimeOnly(9, 0), _zone));
        var session = Guid.NewGuid();

        await SeedAsync(
            // 00:00 (-05:00) -> 03:30 (-04:00) is 2h30m elapsed, not 3h30m.
            WindowEvent("Code", LocalDay.At(springForward, new TimeOnly(0, 0), _zone), session),
            // 03:30 (-04:00) -> next midnight (-04:00) is 20h30m elapsed.
            WindowEvent("chrome", LocalDay.At(springForward, new TimeOnly(3, 30), _zone), session),
            ActivityEvent.Create(EventType.IdleStarted, "IdleMonitor", sessionId: session,
                timestamp: LocalDay.At(springForward.AddDays(1), new TimeOnly(0, 0), _zone)));

        var summary = await GetDailySummaryAsync(springForward);

        Assert.Equal(TimeSpan.FromHours(23), summary.TotalActiveTime);
        Assert.Equal(TimeSpan.FromHours(2.5), summary.FocusTime);
    }

    [Fact]
    public async Task GetDailySummaryAsync_FallBack25HourDay_MeasuresExactElapsedTime()
    {
        // 2026-11-01: 02:00 -> 01:00 (25-hour day).
        var fallBack = new DateOnly(2026, 11, 1);
        _clock.SetUtcNow(LocalDay.At(fallBack.AddDays(2), new TimeOnly(9, 0), _zone));
        var session = Guid.NewGuid();

        await SeedAsync(
            // 00:00 (-04:00) -> 02:30 (-05:00) is 3h30m elapsed, not 2h30m.
            WindowEvent("Code", LocalDay.At(fallBack, new TimeOnly(0, 0), _zone), session),
            // 02:30 (-05:00) -> next midnight (-05:00) is 21h30m elapsed.
            WindowEvent("chrome", LocalDay.At(fallBack, new TimeOnly(2, 30), _zone), session),
            ActivityEvent.Create(EventType.IdleStarted, "IdleMonitor", sessionId: session,
                timestamp: LocalDay.At(fallBack.AddDays(1), new TimeOnly(0, 0), _zone)));

        var summary = await GetDailySummaryAsync(fallBack);

        Assert.Equal(TimeSpan.FromHours(25), summary.TotalActiveTime);
        Assert.Equal(TimeSpan.FromHours(3.5), summary.FocusTime);
    }

    [Fact]
    public async Task GetDailySummaryAsync_IdleSpanningMidnight_ClipsToEachLocalDay()
    {
        var day1 = new DateOnly(2026, 6, 15);
        var day2 = new DateOnly(2026, 6, 16);
        _clock.SetUtcNow(LocalDay.At(day2.AddDays(1), new TimeOnly(9, 0), _zone));
        var session = Guid.NewGuid();

        await SeedAsync(
            ActivityEvent.Create(EventType.IdleStarted, "IdleMonitor", sessionId: session,
                timestamp: LocalDay.At(day1, new TimeOnly(23, 45), _zone)),
            ActivityEvent.Create(EventType.IdleEnded, "IdleMonitor", sessionId: session,
                timestamp: LocalDay.At(day2, new TimeOnly(0, 30), _zone)));

        var day1Summary = await GetDailySummaryAsync(day1);
        var day2Summary = await GetDailySummaryAsync(day2);

        Assert.Equal(TimeSpan.FromMinutes(15), day1Summary.TotalIdleTime);
        Assert.Equal(TimeSpan.FromMinutes(30), day2Summary.TotalIdleTime);
    }

    [Fact]
    public async Task GetDailySummaryAsync_Today_StopsAtNow()
    {
        var today = new DateOnly(2026, 6, 15);
        _clock.SetUtcNow(LocalDay.At(today, new TimeOnly(10, 30), _zone));
        var session = Guid.NewGuid();

        await SeedAsync(
            WindowEvent("Code", LocalDay.At(today, new TimeOnly(9, 0), _zone), session),
            WindowEvent("chrome", LocalDay.At(today, new TimeOnly(10, 0), _zone), session));

        var summary = await GetDailySummaryAsync(today);

        Assert.Equal(TimeSpan.FromMinutes(90), summary.TotalActiveTime);
        Assert.Equal(TimeSpan.FromHours(1), summary.FocusTime);
        Assert.Contains(summary.TopApplications, a => a.Application == "chrome" && a.Duration == TimeSpan.FromMinutes(30));
    }

    [Fact]
    public async Task GetDailySummaryAsync_PastDayTrailingPeriod_CapsAtFiveMinutes()
    {
        var pastDay = new DateOnly(2026, 6, 14);
        _clock.SetUtcNow(LocalDay.At(pastDay.AddDays(2), new TimeOnly(9, 0), _zone));
        var session = Guid.NewGuid();

        await SeedAsync(
            WindowEvent("Code", LocalDay.At(pastDay, new TimeOnly(9, 0), _zone), session),
            WindowEvent("chrome", LocalDay.At(pastDay, new TimeOnly(10, 0), _zone), session));

        var summary = await GetDailySummaryAsync(pastDay);

        Assert.Equal(TimeSpan.FromMinutes(65), summary.TotalActiveTime);
        Assert.Contains(summary.TopApplications, a => a.Application == "chrome" && a.Duration == TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task GetDailySummaryAsync_WindowEndsAtIdleAndSessionChange_IgnoresInterventions()
    {
        var day = new DateOnly(2026, 6, 14);
        _clock.SetUtcNow(LocalDay.At(day.AddDays(2), new TimeOnly(9, 0), _zone));
        var session1 = Guid.NewGuid();
        var session2 = Guid.NewGuid();

        await SeedAsync(
            WindowEvent("Code", LocalDay.At(day, new TimeOnly(9, 0), _zone), session1),
            // Interventions have no SessionId and must not terminate the active window period.
            ActivityEvent.Create(EventType.InterventionTriggered, "InterventionDelivery",
                timestamp: LocalDay.At(day, new TimeOnly(9, 15), _zone)),
            ActivityEvent.Create(EventType.IdleStarted, "IdleMonitor", sessionId: session1,
                timestamp: LocalDay.At(day, new TimeOnly(9, 30), _zone)),
            ActivityEvent.Create(EventType.IdleEnded, "IdleMonitor", sessionId: session1,
                timestamp: LocalDay.At(day, new TimeOnly(9, 45), _zone)),
            WindowEvent("chrome", LocalDay.At(day, new TimeOnly(10, 0), _zone), session1),
            // A different SessionId ends the prior window period even without a WindowChanged event.
            ActivityEvent.Create(EventType.ApplicationStarted, "Monitor", sessionId: session2,
                timestamp: LocalDay.At(day, new TimeOnly(10, 25), _zone)));

        var summary = await GetDailySummaryAsync(day);

        Assert.Equal(TimeSpan.FromMinutes(55), summary.TotalActiveTime);
        Assert.Equal(TimeSpan.FromMinutes(30), summary.FocusTime);
        Assert.Equal(TimeSpan.FromMinutes(15), summary.TotalIdleTime);
    }

    [Fact]
    public async Task GetDailySummaryAsync_NoEvents_ReturnsZeroStats()
    {
        var day = new DateOnly(2026, 6, 14);
        _clock.SetUtcNow(LocalDay.At(day.AddDays(1), new TimeOnly(9, 0), _zone));

        var summary = await GetDailySummaryAsync(day);

        Assert.Equal(TimeSpan.Zero, summary.TotalActiveTime);
        Assert.Equal(TimeSpan.Zero, summary.TotalIdleTime);
        Assert.Equal(TimeSpan.Zero, summary.FocusTime);
        Assert.Equal(0, summary.GoalAlignmentPercent);
        Assert.Empty(summary.TopApplications);
    }

    [Fact]
    public async Task GetWeeklySummaryAsync_SumsSevenLocalDays()
    {
        // Monday 2026-03-02 through Sunday 2026-03-08 (includes spring-forward DST day).
        var weekStart = new DateOnly(2026, 3, 2);
        _clock.SetUtcNow(LocalDay.At(weekStart.AddDays(8), new TimeOnly(9, 0), _zone));
        var session = Guid.NewGuid();

        await SeedAsync(
            // Late evening local on Monday (already Tuesday in UTC).
            WindowEvent("Code", LocalDay.At(weekStart, new TimeOnly(22, 0), _zone), session),
            ActivityEvent.Create(EventType.IdleStarted, "IdleMonitor", sessionId: session,
                timestamp: LocalDay.At(weekStart, new TimeOnly(23, 0), _zone)),
            ActivityEvent.Create(EventType.IdleEnded, "IdleMonitor", sessionId: session,
                timestamp: LocalDay.At(weekStart, new TimeOnly(23, 10), _zone)),
            // Across DST gap on Sunday: 01:30 (-05:00) -> 03:30 (-04:00) = 1h.
            WindowEvent("devenv", LocalDay.At(weekStart.AddDays(6), new TimeOnly(1, 30), _zone), session),
            ActivityEvent.Create(EventType.IdleStarted, "IdleMonitor", sessionId: session,
                timestamp: LocalDay.At(weekStart.AddDays(6), new TimeOnly(3, 30), _zone)));

        using var scope = _serviceProvider.CreateScope();
        var stats = scope.ServiceProvider.GetRequiredService<IStatisticsService>();
        var weekly = await stats.GetWeeklySummaryAsync(weekStart);

        Assert.Equal(weekStart, weekly.WeekStart);
        Assert.Equal(weekStart.AddDays(6), weekly.WeekEnd);
        Assert.Equal(7, weekly.DailySummaries.Count);
        Assert.Equal(TimeSpan.FromHours(1), weekly.DailySummaries[0].FocusTime);
        Assert.Equal(TimeSpan.FromHours(1), weekly.DailySummaries[6].FocusTime);
        Assert.Equal(TimeSpan.FromHours(2), weekly.TotalFocusTime);
    }

    private async Task SeedAsync(params ActivityEvent[] events)
    {
        using var scope = _serviceProvider.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IEventStore>();
        foreach (var activityEvent in events)
        {
            await store.AppendAsync(activityEvent);
        }
    }

    private async Task<DailySummary> GetDailySummaryAsync(DateOnly date)
    {
        using var scope = _serviceProvider.CreateScope();
        var stats = scope.ServiceProvider.GetRequiredService<IStatisticsService>();
        return await stats.GetDailySummaryAsync(date);
    }

    private static ActivityEvent WindowEvent(string application, DateTimeOffset timestamp, Guid sessionId) =>
        ActivityEvent.Create(
            EventType.WindowChanged,
            "WindowMonitor",
            EventPayload.FromDictionary(new Dictionary<string, string>
            {
                ["application"] = application,
                ["windowTitle"] = $"{application} window"
            }),
            sessionId: sessionId,
            timestamp: timestamp);
}
