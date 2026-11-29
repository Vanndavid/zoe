using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Zoe.Application.Interfaces;
using Zoe.Application.Services;
using Zoe.Application.Services.Spans;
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
    private readonly TimeZoneInfo _zone = LocalDayTests.CreateDstZone();
    private readonly FakeTimeProvider _clock = new();
    private ServiceProvider _serviceProvider = null!;

    public async Task InitializeAsync()
    {
        _clock.SetLocalTimeZone(_zone);
        _clock.SetUtcNow(LocalDay.At(new DateOnly(2026, 6, 15), new TimeOnly(11, 0), _zone));

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddDbContextFactory<ZoeDbContext>(options => options.UseSqlite($"Data Source={_databasePath}"));
        services.AddScoped<IEventStore, EventStoreRepository>();
        services.AddSingleton<ISpanRepository, SqliteSpanRepository>();
        services.AddActivityClassifierForTests();
        services.AddScoped<ISpanService, SpanService>();
        services.AddSingleton<IGoalRepository, SqliteGoalRepository>();
        services.AddSingleton<ICommitmentRepository, SqliteCommitmentRepository>();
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

        // 25 minutes on a productive app reaches High focus (>= 20 minutes).
        await eventStore.AppendAsync(ActivityEvent.Create(
            EventType.WindowChanged,
            "WindowMonitor",
            EventPayload.FromDictionary(new Dictionary<string, string>
            {
                ["application"] = "devenv",
                ["windowTitle"] = "AuthenticationService.cs"
            }),
            timestamp: _clock.GetUtcNow().AddMinutes(-25)));

        var context = await contextService.GetCurrentContextAsync();

        Assert.Equal("devenv", context.ActiveApplication);
        Assert.Equal("AuthenticationService.cs", context.ActiveWindowTitle);
        Assert.Equal("High", context.FocusLevel);
        Assert.Equal("Deep Work", context.EstimatedState);
        Assert.True(context.GoalAlignmentPercent >= 80);
        Assert.NotEmpty(context.Evidence);
    }

    [Fact]
    public async Task GetCurrentContextAsync_ShortProductiveSpan_ReportsMediumFocus()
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
            }),
            timestamp: _clock.GetUtcNow().AddMinutes(-10)));

        var context = await contextService.GetCurrentContextAsync();

        Assert.Equal("devenv", context.ActiveApplication);
        Assert.Equal("Medium", context.FocusLevel);
        Assert.Equal("Active", context.EstimatedState);
    }

    [Fact]
    public async Task GetCurrentContextAsync_UnknownBrowserPage_IsUnclassifiedNotADistraction()
    {
        using var scope = _serviceProvider.CreateScope();
        var eventStore = scope.ServiceProvider.GetRequiredService<IEventStore>();
        var contextService = scope.ServiceProvider.GetRequiredService<IContextService>();

        await eventStore.AppendAsync(BrowserEvent("chrome", "Research notes", _clock.GetUtcNow().AddMinutes(-10)));

        var context = await contextService.GetCurrentContextAsync();

        Assert.Equal(ActivityCategory.Unclassified, context.ActiveCategory);
        Assert.Equal("Medium", context.FocusLevel);
        Assert.Equal(60, context.GoalAlignmentPercent);
        Assert.Null(context.TimeSinceLastDistraction);
    }

    [Fact]
    public async Task GetCurrentContextAsync_BrowserOnAWorkSite_IsAligned()
    {
        using var scope = _serviceProvider.CreateScope();
        var eventStore = scope.ServiceProvider.GetRequiredService<IEventStore>();
        var contextService = scope.ServiceProvider.GetRequiredService<IContextService>();

        await eventStore.AppendAsync(BrowserEvent("msedge", "Pull requests · GitHub", _clock.GetUtcNow().AddMinutes(-25)));

        var context = await contextService.GetCurrentContextAsync();

        Assert.Equal(ActivityCategory.Work, context.ActiveCategory);
        Assert.Equal("High", context.FocusLevel);
        Assert.Equal(90, context.GoalAlignmentPercent);
    }

    [Fact]
    public async Task GetCurrentContextAsync_DistractionCategory_IsLowFocusAndARecentDistraction()
    {
        using var scope = _serviceProvider.CreateScope();
        var eventStore = scope.ServiceProvider.GetRequiredService<IEventStore>();
        var contextService = scope.ServiceProvider.GetRequiredService<IContextService>();

        await eventStore.AppendAsync(BrowserEvent("Discord", "general", _clock.GetUtcNow().AddMinutes(-30)));
        await eventStore.AppendAsync(BrowserEvent("Code", "main.cs", _clock.GetUtcNow().AddMinutes(-10)));

        var context = await contextService.GetCurrentContextAsync();

        Assert.Equal(ActivityCategory.Work, context.ActiveCategory);
        Assert.Equal(TimeSpan.FromMinutes(10), context.TimeSinceLastDistraction);

        await eventStore.AppendAsync(BrowserEvent("Steam", "Store", _clock.GetUtcNow().AddMinutes(-1)));
        var distracted = await contextService.GetCurrentContextAsync();

        Assert.Equal(ActivityCategory.Distraction, distracted.ActiveCategory);
        Assert.Equal("Low", distracted.FocusLevel);
        Assert.Equal(30, distracted.GoalAlignmentPercent);
        Assert.Equal(TimeSpan.Zero, distracted.TimeSinceLastDistraction);
    }

    private static ActivityEvent BrowserEvent(string application, string title, DateTimeOffset timestamp) =>
        ActivityEvent.Create(
            EventType.WindowChanged,
            "WindowMonitor",
            EventPayload.FromDictionary(new Dictionary<string, string>
            {
                ["application"] = application,
                ["windowTitle"] = title
            }),
            timestamp: timestamp);

    [Fact]
    public async Task GetCurrentContextAsync_StaysIdleAfterInterventionEvent()
    {
        using var scope = _serviceProvider.CreateScope();
        var eventStore = scope.ServiceProvider.GetRequiredService<IEventStore>();
        var contextService = scope.ServiceProvider.GetRequiredService<IContextService>();
        var baseTime = _clock.GetUtcNow().AddMinutes(-10);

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
    public void Evaluate_WithoutOpenCommitment_ScoreStaysZeroEvenOnDistraction()
    {
        var zone = LocalDayTests.CreateDstZone();
        var clock = new FakeTimeProvider();
        clock.SetLocalTimeZone(zone);
        var engine = new RuleEngine(clock);
        var context = new Context
        {
            GeneratedAt = LocalDay.At(new DateOnly(2026, 6, 15), new TimeOnly(10, 30), zone),
            CurrentActivity = "Steam",
            ActiveApplication = "Steam",
            ActiveCategory = ActivityCategory.Distraction,
            CurrentSpan = new ActivitySpan
            {
                Kind = SpanKind.Active,
                Application = "Steam",
                Category = nameof(ActivityCategory.Distraction)
            },
            GoalAlignmentPercent = 30,
            FocusLevel = "Low",
            RiskLevel = "High",
            TimeSinceLastDistraction = TimeSpan.Zero,
            RecentAlignedShare = 0.0,
            TodayOpenCommitments = [],
            Evidence = ["Active application: Steam"]
        };

        var result = engine.Evaluate(context, new UserSettings());

        Assert.Equal(0, result.DistractionScore);
        Assert.DoesNotContain("DriftFromCommitment", result.TriggeredRules);
        Assert.DoesNotContain("DistractionActivity", result.TriggeredRules);
        Assert.DoesNotContain("LowGoalAlignment", result.TriggeredRules);
    }

    [Fact]
    public void Evaluate_DriftFromCommitment_Scores50ForNonDistractionAnd70ForDistraction()
    {
        var zone = LocalDayTests.CreateDstZone();
        var clock = new FakeTimeProvider();
        clock.SetLocalTimeZone(zone);
        var engine = new RuleEngine(clock);
        var at = LocalDay.At(new DateOnly(2026, 6, 15), new TimeOnly(10, 30), zone);
        var commitment = SampleCommitment();

        var leisureDrift = engine.Evaluate(new Context
        {
            GeneratedAt = at,
            CurrentActivity = "Spotify",
            ActiveApplication = "Spotify",
            ActiveCategory = ActivityCategory.Leisure,
            CurrentSpan = new ActivitySpan
            {
                Kind = SpanKind.Active,
                Application = "Spotify",
                Category = nameof(ActivityCategory.Leisure)
            },
            TodayOpenCommitments = [commitment],
            RecentAlignedShare = 5.0 / 15.0,
            FocusLevel = "Low",
            RiskLevel = "High",
            EstimatedState = "Active"
        }, new UserSettings());

        Assert.Equal(50, leisureDrift.DistractionScore);
        Assert.False(leisureDrift.ShouldSuppressIntervention);
        Assert.Contains("DriftFromCommitment", leisureDrift.TriggeredRules);

        var distractionDrift = engine.Evaluate(new Context
        {
            GeneratedAt = at,
            CurrentActivity = "Steam",
            ActiveApplication = "Steam",
            ActiveCategory = ActivityCategory.Distraction,
            CurrentSpan = new ActivitySpan
            {
                Kind = SpanKind.Active,
                Application = "Steam",
                Category = nameof(ActivityCategory.Distraction)
            },
            TodayOpenCommitments = [commitment],
            RecentAlignedShare = 5.0 / 15.0,
            FocusLevel = "Low",
            RiskLevel = "High",
            EstimatedState = "Active"
        }, new UserSettings());

        Assert.Equal(70, distractionDrift.DistractionScore);
        Assert.False(distractionDrift.ShouldSuppressIntervention);
        Assert.Contains("DriftFromCommitment", distractionDrift.TriggeredRules);
        Assert.Contains("Distracting activity: Steam", distractionDrift.Evidence);
    }

    [Fact]
    public void Evaluate_DriftFromCommitment_UsesThePrivacyFilteredActivityInEvidence()
    {
        var zone = LocalDayTests.CreateDstZone();
        var clock = new FakeTimeProvider();
        clock.SetLocalTimeZone(zone);
        var engine = new RuleEngine(clock);
        var context = new Context
        {
            GeneratedAt = LocalDay.At(new DateOnly(2026, 6, 15), new TimeOnly(10, 30), zone),
            CurrentActivity = PrivacyFilter.PrivatePlaceholder,
            ActiveApplication = "SecretApp",
            ActiveCategory = ActivityCategory.Distraction,
            CurrentSpan = new ActivitySpan
            {
                Kind = SpanKind.Active,
                Application = "SecretApp",
                Category = nameof(ActivityCategory.Distraction)
            },
            TodayOpenCommitments = [SampleCommitment()],
            RecentAlignedShare = 0.0,
            Evidence = []
        };

        var result = engine.Evaluate(context, new UserSettings());

        Assert.Contains("DriftFromCommitment", result.TriggeredRules);
        Assert.DoesNotContain(result.Evidence, line => line.Contains("SecretApp", StringComparison.Ordinal));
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

    private static Commitment SampleCommitment() => new()
    {
        Text = "Finish the API integration",
        LocalDate = new DateOnly(2026, 6, 15),
        DueAt = new DateTimeOffset(2026, 6, 15, 17, 0, 0, TimeSpan.Zero),
        Source = CommitmentSource.MorningCheckIn,
        Status = CommitmentStatus.Open
    };

    private static DateTimeOffset AtLocalTime(int hour, int minute) =>
        new(DateTime.Today.AddHours(hour).AddMinutes(minute));

    private static Context DistractedAt(DateTimeOffset generatedAt) => new()
    {
        GeneratedAt = generatedAt,
        CurrentActivity = "chrome",
        ActiveApplication = "chrome",
        ActiveCategory = ActivityCategory.Distraction,
        CurrentSpan = new ActivitySpan
        {
            Kind = SpanKind.Active,
            Application = "chrome",
            WindowTitle = "Reddit",
            Category = nameof(ActivityCategory.Distraction)
        },
        TodayOpenCommitments = [SampleCommitment()],
        RecentAlignedShare = 0.0,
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

    [Fact]
    public async Task DecideAsync_CarriesOpenCommitmentIdOnIntervention()
    {
        var now = new DateTimeOffset(2026, 6, 15, 14, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(now);
        var commitment = new Commitment
        {
            Text = "Draft the architecture doc",
            LocalDate = new DateOnly(2026, 6, 15),
            DueAt = now.AddHours(4),
            Status = CommitmentStatus.Open
        };

        using var scope = _serviceProvider.CreateScope();
        var decisionEngine = new DecisionEngine(scope.ServiceProvider.GetRequiredService<IEventStore>(), clock);

        var decision = await decisionEngine.DecideAsync(
            new Context
            {
                ActiveApplication = "chrome",
                TodayOpenCommitments = [commitment],
                RecentAlignedShare = 0.0
            },
            new RuleEvaluationResult { DistractionScore = 70, TriggeredRules = ["DriftFromCommitment"] },
            new UserSettings { InterventionCooldownMinutes = 15 });

        Assert.NotNull(decision);
        Assert.Equal(commitment.Id, decision.CommitmentId);
        Assert.Equal(InterventionAction.Warn, decision.Action);
    }
}

public class MemoryServiceTests : IAsyncLifetime
{
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"zoe-mem-{Guid.NewGuid():N}.db");
    private readonly TimeZoneInfo _zone = LocalDayTests.CreateDstZone();
    private readonly FakeTimeProvider _clock = new();
    private ServiceProvider _serviceProvider = null!;

    public async Task InitializeAsync()
    {
        _clock.SetLocalTimeZone(_zone);
        _clock.SetUtcNow(LocalDay.At(new DateOnly(2026, 6, 15), new TimeOnly(18, 0), _zone));

        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddDbContextFactory<ZoeDbContext>(options => options.UseSqlite($"Data Source={_databasePath}"));
        services.AddScoped<IEventStore, EventStoreRepository>();
        services.AddSingleton<ISpanRepository, SqliteSpanRepository>();
        services.AddActivityClassifierForTests();
        services.AddScoped<ISpanService, SpanService>();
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
        var baseTime = _clock.GetUtcNow().AddMinutes(-20);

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

        // Reddit in a browser is a Distraction by a title rule, so the pattern names the site.
        var pattern = Assert.Single(memories, m => m.Category == "DistractionPattern");
        Assert.StartsWith("Frequent distraction: reddit", pattern.Summary);
        Assert.Contains(memories, m => m.Category == "RecurringExcuse" && m.Summary.Contains("reddit"));
    }

    [Fact]
    public async Task ExtractMemoriesFromHistoryAsync_NamesTheAppForAppRulesAndIgnoresUnclassifiedBrowsing()
    {
        using var scope = _serviceProvider.CreateScope();
        var eventStore = scope.ServiceProvider.GetRequiredService<IEventStore>();
        var memoryService = scope.ServiceProvider.GetRequiredService<IMemoryService>();
        var baseTime = _clock.GetUtcNow().AddMinutes(-60);

        for (var i = 0; i < 4; i++)
        {
            await eventStore.AppendAsync(ActivityEvent.Create(
                EventType.WindowChanged,
                "WindowMonitor",
                EventPayload.FromDictionary(new Dictionary<string, string>
                {
                    ["application"] = i % 2 == 0 ? "Steam" : "chrome",
                    ["windowTitle"] = i % 2 == 0 ? "Library" : "Weather forecast"
                }),
                timestamp: baseTime.AddMinutes(i * 10)));
        }

        await memoryService.ExtractMemoriesFromHistoryAsync();
        var memories = await memoryService.GetRelevantMemoriesAsync();

        var pattern = Assert.Single(memories, m => m.Category == "DistractionPattern");
        Assert.StartsWith("Frequent distraction: Steam", pattern.Summary);
        Assert.DoesNotContain(memories, m => m.Category == "RecurringExcuse");
    }

    [Fact]
    public async Task ExtractMemoriesFromHistoryAsync_ComputesProductiveHoursFromSpanMinutes()
    {
        using var scope = _serviceProvider.CreateScope();
        var eventStore = scope.ServiceProvider.GetRequiredService<IEventStore>();
        var memoryService = scope.ServiceProvider.GetRequiredService<IMemoryService>();
        var yesterday = new DateOnly(2026, 6, 14);
        var session = Guid.NewGuid();

        // Hour 10: 5 rapid 1-minute switches (5 minutes total, 5 events).
        for (var i = 0; i < 5; i++)
        {
            await eventStore.AppendAsync(ActivityEvent.Create(
                EventType.WindowChanged,
                "WindowMonitor",
                EventPayload.FromDictionary(new Dictionary<string, string>
                {
                    ["application"] = i % 2 == 0 ? "Code" : "WindowsTerminal",
                    ["windowTitle"] = $"Task {i}"
                }),
                sessionId: session,
                timestamp: LocalDay.At(yesterday, new TimeOnly(10, i), _zone)));
        }

        await eventStore.AppendAsync(ActivityEvent.Create(
            EventType.MonitoringStopped,
            "MonitoringService",
            EventPayload.FromDictionary(new Dictionary<string, string> { ["sessionId"] = session.ToString() }),
            sessionId: session,
            timestamp: LocalDay.At(yesterday, new TimeOnly(10, 5), _zone)));

        // Hour 14: 1 continuous 50-minute span (50 minutes total, 1 event).
        await eventStore.AppendAsync(ActivityEvent.Create(
            EventType.WindowChanged,
            "WindowMonitor",
            EventPayload.FromDictionary(new Dictionary<string, string>
            {
                ["application"] = "devenv",
                ["windowTitle"] = "Core.cs"
            }),
            sessionId: session,
            timestamp: LocalDay.At(yesterday, new TimeOnly(14, 5), _zone)));
        await eventStore.AppendAsync(ActivityEvent.Create(
            EventType.MonitoringStopped,
            "MonitoringService",
            EventPayload.FromDictionary(new Dictionary<string, string> { ["sessionId"] = session.ToString() }),
            sessionId: session,
            timestamp: LocalDay.At(yesterday, new TimeOnly(14, 55), _zone)));

        await memoryService.ExtractMemoriesFromHistoryAsync();
        var memories = await memoryService.GetRelevantMemoriesAsync();

        var productiveHours = Assert.Single(memories, m => m.Category == "ProductiveHours");
        Assert.Equal("Most active hours: 14:00, 10:00", productiveHours.Summary);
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
        services.AddSingleton<ISpanRepository, SqliteSpanRepository>();
        services.AddActivityClassifierForTests();
        services.AddScoped<ISpanService, SpanService>();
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
            IdleStartedEvent(LocalDay.At(day, new TimeOnly(12, 0), _zone), session),
            ActivityEvent.Create(EventType.IdleEnded, "IdleMonitor", sessionId: session,
                timestamp: LocalDay.At(day, new TimeOnly(12, 30), _zone)),
            MonitoringStoppedEvent(LocalDay.At(day, new TimeOnly(12, 30), _zone), session));

        var summary = await GetDailySummaryAsync(day);

        Assert.Equal(TimeSpan.FromHours(3), summary.TotalActiveTime);
        Assert.Equal(TimeSpan.FromHours(2), summary.FocusTime);
        Assert.Equal(TimeSpan.FromMinutes(30), summary.TotalIdleTime);
        Assert.Equal(66.7, summary.GoalAlignmentPercent);
    }

    [Fact]
    public async Task GetDailySummaryAsync_FocusComesFromCategories_SoOnlyWorkPagesInABrowserCount()
    {
        var day = new DateOnly(2026, 3, 10);
        _clock.SetUtcNow(LocalDay.At(day.AddDays(1), new TimeOnly(10, 0), _zone));
        var session = Guid.NewGuid();

        await SeedAsync(
            TitledWindowEvent("chrome", "Pull requests · GitHub", LocalDay.At(day, new TimeOnly(9, 0), _zone), session),
            TitledWindowEvent("chrome", "Online shopping", LocalDay.At(day, new TimeOnly(10, 0), _zone), session),
            TitledWindowEvent("chrome", "Videos - YouTube", LocalDay.At(day, new TimeOnly(11, 0), _zone), session),
            TitledWindowEvent("Spotify", "Playlist", LocalDay.At(day, new TimeOnly(11, 30), _zone), session),
            MonitoringStoppedEvent(LocalDay.At(day, new TimeOnly(12, 0), _zone), session));

        var summary = await GetDailySummaryAsync(day);

        Assert.Equal(TimeSpan.FromHours(3), summary.TotalActiveTime);
        Assert.Equal(TimeSpan.FromHours(1), summary.FocusTime);
    }

    private static ActivityEvent TitledWindowEvent(string application, string title, DateTimeOffset timestamp, Guid sessionId) =>
        ActivityEvent.Create(
            EventType.WindowChanged,
            "WindowMonitor",
            EventPayload.FromDictionary(new Dictionary<string, string>
            {
                ["application"] = application,
                ["windowTitle"] = title
            }),
            sessionId: sessionId,
            timestamp: timestamp);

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
            IdleStartedEvent(LocalDay.At(day1, new TimeOnly(22, 0), _zone), session),
            ActivityEvent.Create(EventType.IdleEnded, "IdleMonitor", sessionId: session,
                timestamp: LocalDay.At(day1, new TimeOnly(23, 30), _zone)),
            // Active window spans local midnight: 23:30 day1 -> 00:30 day2.
            WindowEvent("Code", LocalDay.At(day1, new TimeOnly(23, 30), _zone), session),
            WindowEvent("chrome", LocalDay.At(day2, new TimeOnly(0, 30), _zone), session),
            IdleStartedEvent(LocalDay.At(day2, new TimeOnly(1, 0), _zone), session),
            ActivityEvent.Create(EventType.IdleEnded, "IdleMonitor", sessionId: session,
                timestamp: LocalDay.At(day2, new TimeOnly(1, 15), _zone)),
            MonitoringStoppedEvent(LocalDay.At(day2, new TimeOnly(1, 15), _zone), session));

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
            IdleStartedEvent(LocalDay.At(springForward.AddDays(1), new TimeOnly(0, 0), _zone), session));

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
            IdleStartedEvent(LocalDay.At(fallBack.AddDays(1), new TimeOnly(0, 0), _zone), session));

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
            IdleStartedEvent(LocalDay.At(day1, new TimeOnly(23, 45), _zone), session),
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
    public async Task GetDailySummaryAsync_PastDayTrailingPeriod_CapsAtFourHours()
    {
        var pastDay = new DateOnly(2026, 6, 14);
        _clock.SetUtcNow(LocalDay.At(pastDay.AddDays(2), new TimeOnly(9, 0), _zone));
        var session = Guid.NewGuid();

        await SeedAsync(
            WindowEvent("Code", LocalDay.At(pastDay, new TimeOnly(9, 0), _zone), session),
            WindowEvent("chrome", LocalDay.At(pastDay, new TimeOnly(10, 0), _zone), session));

        var summary = await GetDailySummaryAsync(pastDay);

        Assert.Equal(TimeSpan.FromHours(5), summary.TotalActiveTime);
        Assert.Contains(summary.TopApplications, a => a.Application == "chrome" && a.Duration == TimeSpan.FromHours(4));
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
            IdleStartedEvent(LocalDay.At(day, new TimeOnly(9, 30), _zone), session1),
            // IdleEnded resumes the session's last window (Code) for 09:45-10:00 (15m).
            ActivityEvent.Create(EventType.IdleEnded, "IdleMonitor", sessionId: session1,
                timestamp: LocalDay.At(day, new TimeOnly(9, 45), _zone)),
            WindowEvent("chrome", LocalDay.At(day, new TimeOnly(10, 0), _zone), session1),
            // A different SessionId ends the prior window period even without a WindowChanged event.
            ActivityEvent.Create(EventType.ApplicationStarted, "Monitor", sessionId: session2,
                timestamp: LocalDay.At(day, new TimeOnly(10, 25), _zone)));

        var summary = await GetDailySummaryAsync(day);

        Assert.Equal(TimeSpan.FromMinutes(70), summary.TotalActiveTime);
        Assert.Equal(TimeSpan.FromMinutes(45), summary.FocusTime);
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
            IdleStartedEvent(LocalDay.At(weekStart, new TimeOnly(23, 0), _zone), session),
            ActivityEvent.Create(EventType.IdleEnded, "IdleMonitor", sessionId: session,
                timestamp: LocalDay.At(weekStart, new TimeOnly(23, 10), _zone)),
            MonitoringStoppedEvent(LocalDay.At(weekStart, new TimeOnly(23, 10), _zone), session),
            // Across DST gap on Sunday: 01:30 (-05:00) -> 03:30 (-04:00) = 1h.
            WindowEvent("devenv", LocalDay.At(weekStart.AddDays(6), new TimeOnly(1, 30), _zone), session),
            IdleStartedEvent(LocalDay.At(weekStart.AddDays(6), new TimeOnly(3, 30), _zone), session));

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

    private static ActivityEvent IdleStartedEvent(DateTimeOffset idleSince, Guid sessionId) =>
        ActivityEvent.Create(
            EventType.IdleStarted,
            "IdleMonitor",
            EventPayload.FromDictionary(new Dictionary<string, string>
            {
                ["idleSince"] = idleSince.ToString("O")
            }),
            sessionId: sessionId,
            timestamp: idleSince.AddMinutes(2));

    private static ActivityEvent MonitoringStoppedEvent(DateTimeOffset timestamp, Guid sessionId) =>
        ActivityEvent.Create(
            EventType.MonitoringStopped,
            "MonitoringService",
            EventPayload.FromDictionary(new Dictionary<string, string>
            {
                ["sessionId"] = sessionId.ToString()
            }),
            sessionId: sessionId,
            timestamp: timestamp);
}
