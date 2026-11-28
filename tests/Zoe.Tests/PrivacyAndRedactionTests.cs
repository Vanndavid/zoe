using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Zoe.AI.DependencyInjection;
using Zoe.AI.Interfaces;
using Zoe.AI.Prompts;
using Zoe.AI.Services;
using Zoe.Application.Interfaces;
using Zoe.Application.Services;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Domain.ValueObjects;
using Zoe.Infrastructure.DependencyInjection;
using Zoe.Infrastructure.Persistence;

namespace Zoe.Tests;

public class OutboundRedactorTests
{
    private readonly OutboundRedactor _redactor = OutboundRedactor.CreateDefault();

    [Fact]
    public void RedactText_ReplacesEmailAddresses()
    {
        var input = "Contact alice.smith+work@example.co.uk or user12345678@company.org for details.";

        var redacted = _redactor.RedactText(input);

        Assert.Equal("Contact [email] or [email] for details.", redacted);
        Assert.DoesNotContain("@", redacted);
    }

    [Theory]
    [InlineData("Call 555-123-4567 soon", "Call [number] soon")]
    [InlineData("Phone 0412 345 678", "Phone [number]")]
    [InlineData("Card 4532-1234-5678-9012 charged", "Card [number] charged")]
    [InlineData("Card 4532 1234 5678 9012 charged", "Card [number] charged")]
    [InlineData("Account 1234567 active", "Account [number] active")]
    [InlineData("SSN 123-45-6789 on file", "SSN [number] on file")]
    public void RedactText_ReplacesRunsOfSevenOrMoreDigits(string input, string expected)
    {
        var redacted = _redactor.RedactText(input);

        Assert.Equal(expected, redacted);
    }

    [Fact]
    public void RedactText_PreservesTimesIsoDatesDurationsAndShortNumbers()
    {
        var input =
            "On 2026-11-27 from 09:30 to 11:20 (1h 50m), focus at 2026-11-27 09:30 and 2026-11-27T14:15:00Z. " +
            "Short ID 123456 and port 8080 stay.";

        var redacted = _redactor.RedactText(input);

        Assert.Equal(input, redacted);
    }

    [Fact]
    public void RedactText_ReplacesExcludedTitlesAndAppsIncludingInsideEvidenceLines()
    {
        var input =
            "Evidence:\n" +
            "- Active application: 1Password\n" +
            "- Window title: Bank Portal - InPrivate\n" +
            "- Also opened Bitwarden.exe and KeePassXC and Firefox Private Browsing and Chrome incognito";

        var redacted = _redactor.RedactText(input);

        Assert.DoesNotContain("1Password", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("InPrivate", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Bitwarden", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("KeePassXC", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Private Browsing", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("incognito", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("[private]", redacted);
    }

    [Fact]
    public void RedactText_MatchesExcludedAppNamesAsWholeWordsOnly()
    {
        var redactor = new OutboundRedactor(
        [
            new PrivacyRule { Kind = PrivacyRuleKind.App, Pattern = "KeePass" }
        ]);

        var redacted = redactor.RedactText("Opened KeePass while reading MyKeePassGuide.");

        Assert.Equal("Opened [private] while reading MyKeePassGuide.", redacted);
    }

    [Fact]
    public void Redact_RedactsBothStablePrefixAndPromptWhilePreservingMetadata()
    {
        var request = new LlmRequest(
            Job: LlmJob.Chat,
            Effort: LlmEffort.High,
            StablePrefix: "Profile email: dev@example.com, app: 1Password",
            Prompt: "At 09:30 on 2026-11-27 spent 1h 50m calling 0412 345 678 in Incognito",
            JsonSchema: "{\"type\":\"object\"}",
            MaxTokens: 1024);

        var redacted = _redactor.Redact(request);

        Assert.Equal(LlmJob.Chat, redacted.Job);
        Assert.Equal(LlmEffort.High, redacted.Effort);
        Assert.Equal("{\"type\":\"object\"}", redacted.JsonSchema);
        Assert.Equal(1024, redacted.MaxTokens);
        Assert.Equal("Profile email: [email], app: [private]", redacted.StablePrefix);
        Assert.Equal("At 09:30 on 2026-11-27 spent 1h 50m calling [number] in [private]", redacted.Prompt);
    }
}

public class PrivacyFilterAndPromptTests : IAsyncLifetime
{
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"zoe-privacy-{Guid.NewGuid():N}.db");
    private ServiceProvider _serviceProvider = null!;

    public async Task InitializeAsync()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:ZoeDatabase"] = $"Data Source={_databasePath}"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddZoeInfrastructure(configuration);
        services.AddZoeAi();

        _serviceProvider = services.BuildServiceProvider();
        await _serviceProvider.MigrateZoeDatabaseAsync();
    }

    public async Task DisposeAsync()
    {
        await _serviceProvider.DisposeAsync();
        TestDatabase.Delete(_databasePath);
    }

    [Theory]
    [InlineData("1Password", "Personal Vault", true)]
    [InlineData("KeePass", "Passwords.kdbx", true)]
    [InlineData("KeePassXC", "Vault", true)]
    [InlineData("Bitwarden.exe", "Login", true)]
    [InlineData("msedge", "My Bank - InPrivate", true)]
    [InlineData("chrome", "Search - Incognito", true)]
    [InlineData("firefox", "Docs - Private Browsing", true)]
    [InlineData("Code", "Program.cs - zoe", false)]
    public void PrivacyFilter_UsesSeededDefaultRules(string app, string title, bool expectedExcluded)
    {
        var filter = _serviceProvider.GetRequiredService<IPrivacyFilter>();

        Assert.Equal(expectedExcluded, filter.IsExcluded(app, title));
        if (expectedExcluded)
        {
            Assert.Equal("[private]", filter.Describe(app, title));
        }
        else
        {
            Assert.Equal($"{app} — {title}", filter.Describe(app, title));
        }
    }

    [Fact]
    public async Task PromptBuiltWhileExcludedAppIsActive_ShowsPrivate()
    {
        using var scope = _serviceProvider.CreateScope();
        var eventStore = scope.ServiceProvider.GetRequiredService<IEventStore>();
        var contextService = scope.ServiceProvider.GetRequiredService<IContextService>();
        var filter = scope.ServiceProvider.GetRequiredService<IPrivacyFilter>();

        await eventStore.AppendAsync(ActivityEvent.Create(
            EventType.WindowChanged,
            "WindowMonitor",
            EventPayload.FromDictionary(new Dictionary<string, string>
            {
                ["application"] = "1Password",
                ["windowTitle"] = "Corporate Vault - Production Secrets"
            })));

        var context = await contextService.GetCurrentContextAsync();
        var currentSpan = new ActivitySpan
        {
            LocalDate = new DateOnly(2026, 11, 27),
            Start = new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.Zero),
            End = new DateTimeOffset(2026, 11, 27, 10, 15, 0, TimeSpan.Zero),
            Kind = SpanKind.Active,
            Application = "1Password",
            WindowTitle = "Corporate Vault - Production Secrets"
        };
        var request = PromptBuilder.BuildNudgeRequest(
            new UserSettings(),
            [],
            new Intervention { Action = InterventionAction.Warn, Evidence = context.Evidence },
            context,
            currentSpan,
            privacyFilter: filter);

        Assert.Contains("[private]", request.Prompt);
        Assert.DoesNotContain("1Password", request.Prompt, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Production Secrets", request.Prompt, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task PromptBuiltWhileExcludedTitleIsActive_ShowsPrivate()
    {
        using var scope = _serviceProvider.CreateScope();
        var eventStore = scope.ServiceProvider.GetRequiredService<IEventStore>();
        var contextService = scope.ServiceProvider.GetRequiredService<IContextService>();
        var filter = scope.ServiceProvider.GetRequiredService<IPrivacyFilter>();

        await eventStore.AppendAsync(ActivityEvent.Create(
            EventType.WindowChanged,
            "WindowMonitor",
            EventPayload.FromDictionary(new Dictionary<string, string>
            {
                ["application"] = "msedge",
                ["windowTitle"] = "Online Banking - InPrivate"
            })));

        var context = await contextService.GetCurrentContextAsync();
        var currentSpan = new ActivitySpan
        {
            LocalDate = new DateOnly(2026, 11, 27),
            Start = new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.Zero),
            End = new DateTimeOffset(2026, 11, 27, 10, 15, 0, TimeSpan.Zero),
            Kind = SpanKind.Active,
            Application = "msedge",
            WindowTitle = "Online Banking - InPrivate"
        };
        var request = PromptBuilder.BuildNudgeRequest(
            new UserSettings(),
            [],
            new Intervention { Action = InterventionAction.Warn, Evidence = context.Evidence },
            context,
            currentSpan,
            privacyFilter: filter);

        Assert.Contains("[private]", request.Prompt);
        Assert.DoesNotContain("Online Banking", request.Prompt, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("InPrivate", request.Prompt, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void BuildDailyReflectionRequest_MasksExcludedApps()
    {
        var filter = _serviceProvider.GetRequiredService<IPrivacyFilter>();
        var coachingContext = new CoachingContext(
            From: new DateOnly(2026, 11, 27),
            To: new DateOnly(2026, 11, 27),
            Goals: [],
            Categories: [new CategoryTotal(ActivityCategory.Work, TimeSpan.FromMinutes(90))],
            TopActivities:
            [
                (filter.Describe("Code", null), TimeSpan.FromMinutes(90)),
                (filter.Describe("Bitwarden", "Vault"), TimeSpan.FromMinutes(10))
            ],
            Commitments: [],
            LifeProfile: string.Empty);

        var request = PromptBuilder.BuildDailyReflectionRequest(new UserSettings(), [], coachingContext);

        Assert.Contains("Code: 90m", request.Prompt);
        Assert.Contains("[private]: 10m", request.Prompt);
        Assert.DoesNotContain("Bitwarden", request.Prompt, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CustomPrivacyRules_CanBeAddedAndRemovedAndTakeEffectImmediately()
    {
        var repository = _serviceProvider.GetRequiredService<IPrivacyRuleRepository>();
        var filter = _serviceProvider.GetRequiredService<IPrivacyFilter>();
        var redactor = _serviceProvider.GetRequiredService<IOutboundRedactor>();
        var clock = _serviceProvider.GetRequiredService<TimeProvider>();

        var customRule = new PrivacyRule
        {
            Kind = PrivacyRuleKind.App,
            Pattern = "SecretNotes",
            CreatedAt = clock.GetUtcNow()
        };

        await repository.AddAsync(customRule);

        Assert.True(filter.IsExcluded("SecretNotes", "Journal"));
        Assert.Equal("[private]", filter.Describe("SecretNotes", "Journal"));
        Assert.Equal("Opened [private] today", redactor.RedactText("Opened SecretNotes today"));

        await repository.DeleteAsync(customRule.Id);

        Assert.False(filter.IsExcluded("SecretNotes", "Journal"));
        Assert.Equal("Opened SecretNotes today", redactor.RedactText("Opened SecretNotes today"));
    }
}

public class RedactingLlmClientTests
{
    [Fact]
    public async Task CompleteAsync_LogsBeforeInnerCallPassesRedactedRequestAndUpdatesAfter()
    {
        var now = new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(now);
        var logRepo = new InMemoryOutboundLogRepository();
        var redactor = OutboundRedactor.CreateDefault();

        LlmRequest? seenByInner = null;
        OutboundLogEntry? logSnapshotDuringInnerCall = null;

        var inner = new CallbackLlmClient(request =>
        {
            seenByInner = request;
            logSnapshotDuringInnerCall = Assert.Single(logRepo.Entries);
            return Task.FromResult(new LlmResponse(
                Text: "Back to work.",
                Usage: new LlmUsage("claude-sonnet-4-5", 120, 35, 80, 20),
                IsFallback: false));
        });

        var decorator = new RedactingLlmClient(inner, redactor, logRepo, clock);

        var response = await decorator.CompleteAsync(new LlmRequest(
            Job: LlmJob.Nudge,
            Effort: LlmEffort.Low,
            StablePrefix: "User email alice@example.com",
            Prompt: "Opened 1Password and called 555-123-4567 at 09:30 on 2026-11-27"));

        Assert.NotNull(seenByInner);
        Assert.Equal("User email [email]", seenByInner.StablePrefix);
        Assert.Equal("Opened [private] and called [number] at 09:30 on 2026-11-27", seenByInner.Prompt);

        // Log entry existed BEFORE inner client completed, with redacted text and no response yet.
        Assert.NotNull(logSnapshotDuringInnerCall);
        Assert.Equal("Nudge", logSnapshotDuringInnerCall.Job);
        Assert.Equal(now, logSnapshotDuringInnerCall.At);
        Assert.Equal(seenByInner.StablePrefix, logSnapshotDuringInnerCall.StablePrefix);
        Assert.Equal(seenByInner.Prompt, logSnapshotDuringInnerCall.Prompt);
        Assert.Null(logSnapshotDuringInnerCall.ResponseText);
        Assert.Null(logSnapshotDuringInnerCall.Model);

        // Log entry was updated AFTER inner client returned.
        var finalEntry = Assert.Single(logRepo.Entries);
        Assert.Equal(logSnapshotDuringInnerCall.Id, finalEntry.Id);
        Assert.Equal("Back to work.", finalEntry.ResponseText);
        Assert.Equal("claude-sonnet-4-5", finalEntry.Model);
        Assert.Equal(120, finalEntry.InputTokens);
        Assert.Equal(35, finalEntry.OutputTokens);
        Assert.Equal(80, finalEntry.CacheReadTokens);
        Assert.Equal(20, finalEntry.CacheWriteTokens);
        Assert.False(finalEntry.IsFallback);
        Assert.Equal("Back to work.", response.Text);
    }

    [Fact]
    public async Task CompleteAsync_WhenInnerThrows_PreCallLogEntryRemainsRecorded()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.Zero));
        var logRepo = new InMemoryOutboundLogRepository();
        var inner = new CallbackLlmClient(_ => throw new InvalidOperationException("Network error"));
        var decorator = new RedactingLlmClient(inner, OutboundRedactor.CreateDefault(), logRepo, clock);

        await Assert.ThrowsAsync<InvalidOperationException>(() => decorator.CompleteAsync(
            new LlmRequest(LlmJob.DailyReflection, LlmEffort.Medium, "Prefix", "Email user@example.com")));

        var entry = Assert.Single(logRepo.Entries);
        Assert.Equal("Email [email]", entry.Prompt);
        Assert.Null(entry.ResponseText);
    }

    [Fact]
    public async Task RuleBasedLlmClient_SelectsTextByJobAndMarksFallback()
    {
        var client = new RuleBasedLlmClient();

        var nudge = await client.CompleteAsync(new LlmRequest(LlmJob.Nudge, LlmEffort.Low, "", ""));
        var daily = await client.CompleteAsync(new LlmRequest(LlmJob.DailyReflection, LlmEffort.Medium, "", ""));
        var weekly = await client.CompleteAsync(new LlmRequest(LlmJob.WeeklyReview, LlmEffort.High, "", ""));

        Assert.True(nudge.IsFallback);
        Assert.True(daily.IsFallback);
        Assert.True(weekly.IsFallback);
        Assert.Null(nudge.Usage);
        Assert.NotEqual(nudge.Text, daily.Text);
        Assert.NotEqual(daily.Text, weekly.Text);
    }

    [Fact]
    public async Task AddZoeAi_WrapsResolvedLlmClientInRedactingDecoratorAndLogsToSqlite()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"zoe-ai-di-{Guid.NewGuid():N}.db");
        try
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:ZoeDatabase"] = $"Data Source={dbPath}"
                })
                .Build();

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddZoeInfrastructure(configuration);
            services.AddZoeAi();

            await using var provider = services.BuildServiceProvider();
            await provider.MigrateZoeDatabaseAsync();

            var llmClient = provider.GetRequiredService<ILlmClient>();
            Assert.IsType<RedactingLlmClient>(llmClient);

            var response = await llmClient.CompleteAsync(new LlmRequest(
                LlmJob.ConnectionTest,
                LlmEffort.Low,
                "System",
                "Testing bob@example.com with Bitwarden"));

            Assert.True(response.IsFallback);

            var logRepo = provider.GetRequiredService<IOutboundLogRepository>();
            var entries = await logRepo.GetRecentAsync();
            var entry = Assert.Single(entries);
            Assert.Equal("ConnectionTest", entry.Job);
            Assert.Equal("Testing [email] with [private]", entry.Prompt);
            Assert.Equal(response.Text, entry.ResponseText);
            Assert.True(entry.IsFallback);
        }
        finally
        {
            TestDatabase.Delete(dbPath);
        }
    }

    private sealed class CallbackLlmClient(Func<LlmRequest, Task<LlmResponse>> handler) : ILlmClient
    {
        public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct = default) => handler(request);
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
}

public class OutboundLogPersistenceTests : IAsyncLifetime
{
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"zoe-outlog-{Guid.NewGuid():N}.db");
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 11, 27, 12, 0, 0, TimeSpan.Zero));
    private ServiceProvider _serviceProvider = null!;

    public async Task InitializeAsync()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:ZoeDatabase"] = $"Data Source={_databasePath}"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddZoeInfrastructure(configuration);

        _serviceProvider = services.BuildServiceProvider();
        await _serviceProvider.MigrateZoeDatabaseAsync();
    }

    public async Task DisposeAsync()
    {
        await _serviceProvider.DisposeAsync();
        TestDatabase.Delete(_databasePath);
    }

    [Fact]
    public async Task OutboundLog_ReturnsNewestFirstAndCanClear()
    {
        var repo = _serviceProvider.GetRequiredService<IOutboundLogRepository>();
        var t1 = new DateTimeOffset(2026, 11, 27, 9, 0, 0, TimeSpan.Zero);
        var t2 = new DateTimeOffset(2026, 11, 27, 10, 0, 0, TimeSpan.Zero);

        await repo.AddAsync(new OutboundLogEntry { At = t1, Job = "Nudge", StablePrefix = "S1", Prompt = "P1" });
        await repo.AddAsync(new OutboundLogEntry { At = t2, Job = "DailyReflection", StablePrefix = "S2", Prompt = "P2" });

        var recent = await repo.GetRecentAsync();
        Assert.Equal(2, recent.Count);
        Assert.Equal("DailyReflection", recent[0].Job);
        Assert.Equal("Nudge", recent[1].Job);

        await repo.ClearAsync();
        Assert.Empty(await repo.GetRecentAsync());
    }

    [Fact]
    public async Task MigrateZoeDatabaseAsync_TrimsOutboundLogEntriesOlderThan90Days()
    {
        var repo = _serviceProvider.GetRequiredService<IOutboundLogRepository>();
        var now = _clock.GetUtcNow();

        await repo.AddAsync(new OutboundLogEntry
        {
            At = now.AddDays(-91),
            Job = "Nudge",
            StablePrefix = "Old",
            Prompt = "Should be trimmed"
        });
        await repo.AddAsync(new OutboundLogEntry
        {
            At = now.AddDays(-89),
            Job = "DailyReflection",
            StablePrefix = "Recent",
            Prompt = "Should stay"
        });

        await _serviceProvider.MigrateZoeDatabaseAsync();

        var remaining = await repo.GetRecentAsync();
        var kept = Assert.Single(remaining);
        Assert.Equal("Should stay", kept.Prompt);
    }
}
