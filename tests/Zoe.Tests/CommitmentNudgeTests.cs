using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Zoe.AI.DependencyInjection;
using Zoe.AI.Interfaces;
using Zoe.AI.Prompts;
using Zoe.AI.Services;
using Zoe.Application.Interfaces;
using Zoe.Application.Services;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Domain.ValueObjects;
using Zoe.Infrastructure.DependencyInjection;

namespace Zoe.Tests;

public class CommitmentNudgeTests : IAsyncLifetime
{
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"zoe-nudge-{Guid.NewGuid():N}.db");
    private readonly TimeZoneInfo _zone = LocalDayTests.CreateDstZone();
    private readonly DateOnly _today = new(2026, 6, 15);
    private readonly FakeTimeProvider _clock = new();
    private ServiceProvider _provider = null!;

    public async Task InitializeAsync()
    {
        _clock.SetLocalTimeZone(_zone);
        _clock.SetUtcNow(LocalDay.At(_today, new TimeOnly(11, 0), _zone));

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
        services.AddZoeAi();

        _provider = services.BuildServiceProvider();
        await _provider.MigrateZoeDatabaseAsync();

        await _provider.GetRequiredService<ISettingsRepository>().SaveAsync(new UserSettings
        {
            WorkDayStart = new TimeOnly(9, 0),
            WorkDayEnd = new TimeOnly(17, 0),
            InterventionCooldownMinutes = 15
        });
    }

    public async Task DisposeAsync()
    {
        await _provider.DisposeAsync();
        TestDatabase.Delete(_databasePath);
    }

    // --- Context tests ---

    [Fact]
    public async Task ContextService_PopulatesTodayOpenCommitmentsCurrentSpanAndRecentAlignedShare()
    {
        var openToday = await CreateCommitmentAsync("Write parser tests", _today);
        var keptToday = await CreateCommitmentAsync("Review PR", _today);
        using (var resolveScope = _provider.CreateScope())
        {
            await resolveScope.ServiceProvider.GetRequiredService<ICommitmentService>()
                .RecordOutcomeAsync(keptToday.Id, CommitmentStatus.Kept);
        }

        await CreateCommitmentAsync("Yesterday task", _today.AddDays(-1));

        var now = _clock.GetUtcNow();
        await SeedWindowAsync("Code", "Parser.cs", now.AddMinutes(-15));
        await SeedWindowAsync("chrome", "YouTube - Music", now.AddMinutes(-10));

        using var scope = _provider.CreateScope();
        var context = await scope.ServiceProvider.GetRequiredService<IContextService>().GetCurrentContextAsync();

        var onlyOpen = Assert.Single(context.TodayOpenCommitments);
        Assert.Equal(openToday.Id, onlyOpen.Id);

        Assert.NotNull(context.CurrentSpan);
        Assert.Equal("chrome", context.CurrentSpan.Application);
        Assert.Equal("YouTube - Music", context.CurrentSpan.WindowTitle);
        Assert.Equal(SpanKind.Active, context.CurrentSpan.Kind);

        // 5m Work + 10m Distraction over last 15 active minutes -> aligned share = 5/15 = 1/3.
        Assert.Equal(5.0 / 15.0, context.RecentAlignedShare, precision: 5);
    }

    [Fact]
    public async Task ContextService_RecentAlignedShare_SkipsIdleSpansWhenMeasuringLast15ActiveMinutes()
    {
        await CreateCommitmentAsync("Draft spec", _today);
        var now = _clock.GetUtcNow();

        // 10m distraction, 20m idle, then 5m aligned work -> last 15 active minutes are 5m Work + 10m Distraction.
        await SeedWindowAsync("chrome", "Reddit - news", now.AddMinutes(-35));
        await SeedIdleAsync(now.AddMinutes(-25), now.AddMinutes(-5));
        await SeedWindowAsync("Code", "Spec.md", now.AddMinutes(-5));

        using var scope = _provider.CreateScope();
        var context = await scope.ServiceProvider.GetRequiredService<IContextService>().GetCurrentContextAsync();

        Assert.Equal(5.0 / 15.0, context.RecentAlignedShare, precision: 5);
    }

    [Fact]
    public async Task ContextService_RecentAlignedShare_TreatsCommitmentGoalSpanAsAlignedEvenInNonAlignedCategory()
    {
        var goal = new Goal { Name = "Customer outreach", Priority = 1 };
        await _provider.GetRequiredService<IGoalRepository>().AddAsync(goal);

        var ruleService = _provider.GetRequiredService<IActivityRuleService>();
        await ruleService.AddAsync("Slack", null, ActivityCategory.Communication, goal.Id);
        await ruleService.WhenRelabelledAsync();

        await CreateCommitmentAsync("Follow up with pilot users", _today, goal.Id);

        var now = _clock.GetUtcNow();
        await SeedWindowAsync("Slack", "pilot-feedback", now.AddMinutes(-15));

        using var scope = _provider.CreateScope();
        var context = await scope.ServiceProvider.GetRequiredService<IContextService>().GetCurrentContextAsync();

        Assert.Equal(1.0, context.RecentAlignedShare, precision: 5);
    }

    [Fact]
    public async Task ContextService_RecentAlignedShare_DoesNotOvercountShortActiveHistory()
    {
        await CreateCommitmentAsync("Ship milestone", _today);
        var now = _clock.GetUtcNow();

        // Only 5 minutes of unaligned activity so far today -> 5 of 15 minutes off track, not 10.
        await SeedWindowAsync("chrome", "Reddit - front page", now.AddMinutes(-5));

        using var scope = _provider.CreateScope();
        var context = await scope.ServiceProvider.GetRequiredService<IContextService>().GetCurrentContextAsync();
        var rules = scope.ServiceProvider.GetRequiredService<IRuleEngine>();
        var settings = (await _provider.GetRequiredService<ISettingsRepository>().GetAsync())!;

        Assert.Equal(10.0 / 15.0, context.RecentAlignedShare, precision: 5);
        var evaluation = rules.Evaluate(context, settings);
        Assert.Equal(0, evaluation.DistractionScore);
        Assert.DoesNotContain("DriftFromCommitment", evaluation.TriggeredRules);
    }

    // --- Rule tests ---

    [Fact]
    public async Task RuleEngine_NoOpenCommitment_ProducesNoNudge()
    {
        var now = _clock.GetUtcNow();
        await SeedWindowAsync("chrome", "Reddit - front page", now.AddMinutes(-15));

        using var scope = _provider.CreateScope();
        var context = await scope.ServiceProvider.GetRequiredService<IContextService>().GetCurrentContextAsync();
        var rules = scope.ServiceProvider.GetRequiredService<IRuleEngine>();
        var decisionEngine = scope.ServiceProvider.GetRequiredService<IDecisionEngine>();
        var settings = (await _provider.GetRequiredService<ISettingsRepository>().GetAsync())!;

        var result = rules.Evaluate(context, settings);
        var decision = await decisionEngine.DecideAsync(context, result, settings);

        Assert.Equal(0, result.DistractionScore);
        Assert.DoesNotContain("DriftFromCommitment", result.TriggeredRules);
        Assert.Null(decision);
    }

    [Fact]
    public async Task RuleEngine_TenOfLastFifteenActiveMinutesOffTrack_ProducesNudge()
    {
        var commitment = await CreateCommitmentAsync("Write unit tests", _today);
        var now = _clock.GetUtcNow();
        await SeedWindowAsync("Code", "App.cs", now.AddMinutes(-15));
        await SeedWindowAsync("Spotify", "Playlist", now.AddMinutes(-10));

        using var scope = _provider.CreateScope();
        var context = await scope.ServiceProvider.GetRequiredService<IContextService>().GetCurrentContextAsync();
        var rules = scope.ServiceProvider.GetRequiredService<IRuleEngine>();
        var decisionEngine = scope.ServiceProvider.GetRequiredService<IDecisionEngine>();
        var settings = (await _provider.GetRequiredService<ISettingsRepository>().GetAsync())!;

        var result = rules.Evaluate(context, settings);
        var decision = await decisionEngine.DecideAsync(context, result, settings);

        // Leisure is not Distraction -> score 50 -> Encourage.
        Assert.Equal(50, result.DistractionScore);
        Assert.False(result.ShouldSuppressIntervention);
        Assert.Contains("DriftFromCommitment", result.TriggeredRules);
        Assert.NotNull(decision);
        Assert.Equal(InterventionAction.Encourage, decision.Action);
        Assert.Equal(commitment.Id, decision.CommitmentId);
    }

    [Fact]
    public async Task RuleEngine_NineOfLastFifteenActiveMinutesOffTrack_DoesNotNudge()
    {
        await CreateCommitmentAsync("Write unit tests", _today);
        var now = _clock.GetUtcNow();
        await SeedWindowAsync("Code", "App.cs", now.AddMinutes(-15));
        await SeedWindowAsync("chrome", "Reddit - front page", now.AddMinutes(-9));

        using var scope = _provider.CreateScope();
        var context = await scope.ServiceProvider.GetRequiredService<IContextService>().GetCurrentContextAsync();
        var rules = scope.ServiceProvider.GetRequiredService<IRuleEngine>();
        var decisionEngine = scope.ServiceProvider.GetRequiredService<IDecisionEngine>();
        var settings = (await _provider.GetRequiredService<ISettingsRepository>().GetAsync())!;

        var result = rules.Evaluate(context, settings);
        var decision = await decisionEngine.DecideAsync(context, result, settings);

        Assert.Equal(0, result.DistractionScore);
        Assert.DoesNotContain("DriftFromCommitment", result.TriggeredRules);
        Assert.Null(decision);
    }

    [Fact]
    public async Task RuleEngine_WorkInAlignedCategoryForAnotherGoal_DoesNotNudge()
    {
        var goalA = new Goal { Name = "Goal A", Priority = 1 };
        var goalB = new Goal { Name = "Goal B", Priority = 2 };
        var goalRepo = _provider.GetRequiredService<IGoalRepository>();
        await goalRepo.AddAsync(goalA);
        await goalRepo.AddAsync(goalB);

        var ruleService = _provider.GetRequiredService<IActivityRuleService>();
        await ruleService.AddAsync("Code", null, ActivityCategory.Work, goalB.Id);
        await ruleService.WhenRelabelledAsync();

        await CreateCommitmentAsync("Finish Goal A doc", _today, goalA.Id);

        var now = _clock.GetUtcNow();
        await SeedWindowAsync("Code", "GoalBFeature.cs", now.AddMinutes(-15));

        using var scope = _provider.CreateScope();
        var context = await scope.ServiceProvider.GetRequiredService<IContextService>().GetCurrentContextAsync();
        var rules = scope.ServiceProvider.GetRequiredService<IRuleEngine>();
        var decisionEngine = scope.ServiceProvider.GetRequiredService<IDecisionEngine>();
        var settings = (await _provider.GetRequiredService<ISettingsRepository>().GetAsync())!;

        var result = rules.Evaluate(context, settings);
        var decision = await decisionEngine.DecideAsync(context, result, settings);

        Assert.Equal(1.0, context.RecentAlignedShare, precision: 5);
        Assert.Equal(0, result.DistractionScore);
        Assert.Null(decision);
    }

    [Fact]
    public void RuleEngine_IdleOutsideWorkHoursAndDeepWork_AllSuppressEvenWhenDrifting()
    {
        var engine = new RuleEngine(_clock);
        var settings = new UserSettings
        {
            WorkDayStart = new TimeOnly(9, 0),
            WorkDayEnd = new TimeOnly(17, 0),
            MonitoringEnabled = true
        };
        var commitment = new Commitment
        {
            Text = "Finish chapter 3",
            LocalDate = _today,
            DueAt = LocalDay.At(_today, new TimeOnly(17, 0), _zone),
            Status = CommitmentStatus.Open
        };
        var workHour = LocalDay.At(_today, new TimeOnly(11, 0), _zone);
        var afterHours = LocalDay.At(_today, new TimeOnly(20, 0), _zone);

        var idleResult = engine.Evaluate(new Context
        {
            GeneratedAt = workHour,
            TodayOpenCommitments = [commitment],
            RecentAlignedShare = 0.0,
            EstimatedState = "Idle",
            FocusLevel = "Low",
            RiskLevel = "High"
        }, settings);

        Assert.True(idleResult.ShouldSuppressIntervention);
        Assert.Contains("UserIdle", idleResult.TriggeredRules);

        var outsideWorkHoursResult = engine.Evaluate(new Context
        {
            GeneratedAt = afterHours,
            TodayOpenCommitments = [commitment],
            RecentAlignedShare = 0.0,
            CurrentSpan = new ActivitySpan
            {
                Kind = SpanKind.Active,
                Application = "Steam",
                Category = nameof(ActivityCategory.Distraction)
            },
            EstimatedState = "Active",
            FocusLevel = "Low",
            RiskLevel = "High"
        }, settings);

        Assert.True(outsideWorkHoursResult.ShouldSuppressIntervention);
        Assert.Equal(0, outsideWorkHoursResult.DistractionScore);
        Assert.Contains("OutsideWorkHours", outsideWorkHoursResult.TriggeredRules);
        Assert.DoesNotContain("DriftFromCommitment", outsideWorkHoursResult.TriggeredRules);

        var deepWorkResult = engine.Evaluate(new Context
        {
            GeneratedAt = workHour,
            TodayOpenCommitments = [commitment],
            RecentAlignedShare = 0.0,
            EstimatedState = "Deep Work",
            FocusLevel = "High",
            RiskLevel = "Low"
        }, settings);

        Assert.True(deepWorkResult.ShouldSuppressIntervention);
        Assert.Contains("DeepWorkProtection", deepWorkResult.TriggeredRules);
    }

    // --- Message & fallback tests ---

    [Fact]
    public void BuildNudgeRequest_IncludesCommitmentTextFilteredActivityMinutesDriftedAndIfThenPlan()
    {
        var commitment = new Commitment
        {
            Text = "Finish the migration script",
            LocalDate = _today,
            DueAt = LocalDay.At(_today, new TimeOnly(17, 0), _zone),
            Source = CommitmentSource.MorningCheckIn,
            IfThenPlan = "If I open Reddit, I'll close the tab and run the first test",
            Status = CommitmentStatus.Open
        };
        var currentSpan = new ActivitySpan
        {
            LocalDate = _today,
            Start = LocalDay.At(_today, new TimeOnly(10, 48), _zone),
            End = LocalDay.At(_today, new TimeOnly(11, 0), _zone),
            Kind = SpanKind.Active,
            Application = "chrome",
            WindowTitle = "Reddit - front page",
            Category = nameof(ActivityCategory.Distraction)
        };
        var context = new Context
        {
            GeneratedAt = LocalDay.At(_today, new TimeOnly(11, 0), _zone),
            CurrentActivity = "chrome",
            ActiveApplication = "chrome",
            ActiveWindowTitle = "Reddit - front page",
            ActiveCategory = ActivityCategory.Distraction,
            CurrentSpan = currentSpan,
            TodayOpenCommitments = [commitment],
            RecentAlignedShare = 3.0 / 15.0,
            FocusLevel = "Low",
            GoalAlignmentPercent = 30,
            RiskLevel = "High",
            EstimatedState = "Active"
        };
        var decision = new Intervention
        {
            Action = InterventionAction.Warn,
            CommitmentId = commitment.Id
        };

        var request = PromptBuilder.BuildNudgeRequest(
            new UserSettings { CoachTone = CoachTone.Straight },
            [],
            decision,
            context,
            currentSpan,
            privacyFilter: PrivacyFilter.CreateDefault());

        Assert.Equal(LlmJob.Nudge, request.Job);
        Assert.Equal(LlmEffort.Low, request.Effort);
        Assert.Contains("Finish the migration script", request.Prompt);
        Assert.Contains("chrome — Reddit - front page", request.Prompt);
        Assert.Contains("12 of the last 15 active minutes", request.Prompt);
        Assert.Contains("If I open Reddit, I'll close the tab and run the first test", request.Prompt);
    }

    [Fact]
    public void BuildNudgeFallback_UsesExactTemplateAndRespectsPrivacyFilter()
    {
        var commitment = new Commitment
        {
            Text = "Draft the project summary",
            LocalDate = _today,
            DueAt = LocalDay.At(_today, new TimeOnly(17, 0), _zone),
            Status = CommitmentStatus.Open
        };
        var regularSpan = new ActivitySpan
        {
            LocalDate = _today,
            Start = LocalDay.At(_today, new TimeOnly(10, 45), _zone),
            End = LocalDay.At(_today, new TimeOnly(11, 0), _zone),
            Kind = SpanKind.Active,
            Application = "chrome",
            WindowTitle = "YouTube - Trailers",
            Category = nameof(ActivityCategory.Distraction)
        };
        var privateSpan = new ActivitySpan
        {
            LocalDate = _today,
            Start = LocalDay.At(_today, new TimeOnly(10, 45), _zone),
            End = LocalDay.At(_today, new TimeOnly(11, 0), _zone),
            Kind = SpanKind.Active,
            Application = "1Password",
            WindowTitle = "Personal Vault",
            Category = nameof(ActivityCategory.Unclassified)
        };

        var regularFallback = PromptBuilder.BuildNudgeFallback(
            commitment,
            regularSpan,
            new Context { CurrentSpan = regularSpan },
            PrivacyFilter.CreateDefault());

        Assert.Equal(
            "You said: \u201CDraft the project summary\u201D. The last 15 minutes went to chrome — YouTube - Trailers. Back to it?",
            regularFallback);

        var privateFallback = PromptBuilder.BuildNudgeFallback(
            commitment,
            privateSpan,
            new Context { CurrentSpan = privateSpan },
            PrivacyFilter.CreateDefault());

        Assert.Equal(
            "You said: \u201CDraft the project summary\u201D. The last 15 minutes went to [private]. Back to it?",
            privateFallback);
        Assert.DoesNotContain("1Password", privateFallback, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Personal Vault", privateFallback, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CoachService_UsesFallbackTemplateWhenLlmFallsBack_AndUsesLlmTextWhenLive()
    {
        var commitment = await CreateCommitmentAsync(
            "Finish chapter 3",
            _today,
            ifThenPlan: "If I drift to video sites, I'll write 50 words first");
        var now = _clock.GetUtcNow();
        await SeedWindowAsync("chrome", "YouTube - Clips", now.AddMinutes(-12));

        using var scope = _provider.CreateScope();
        var sp = scope.ServiceProvider;

        var fallbackClient = new CapturingLlmClient(new LlmResponse("generic offline text", Usage: null, IsFallback: true));
        var fallbackCoach = new CoachService(
            sp.GetRequiredService<IContextService>(),
            sp.GetRequiredService<IRuleEngine>(),
            sp.GetRequiredService<IDecisionEngine>(),
            sp.GetRequiredService<IGoalRepository>(),
            sp.GetRequiredService<ICoachingContextBuilder>(),
            sp.GetRequiredService<ISpanService>(),
            sp.GetRequiredService<IMemoryService>(),
            sp.GetRequiredService<ISettingsRepository>(),
            fallbackClient,
            NullLogger<CoachService>.Instance,
            sp.GetRequiredService<IPrivacyFilter>(),
            _clock);

        var fallbackIntervention = await fallbackCoach.EvaluateInterventionAsync();

        Assert.NotNull(fallbackIntervention);
        Assert.Equal(commitment.Id, fallbackIntervention.CommitmentId);
        Assert.Equal(
            "You said: \u201CFinish chapter 3\u201D. The last 15 minutes went to chrome — YouTube - Clips. Back to it?",
            fallbackIntervention.Message);
        Assert.NotNull(fallbackClient.LastRequest);
        Assert.Equal(LlmJob.Nudge, fallbackClient.LastRequest.Job);
        Assert.Equal(LlmEffort.Low, fallbackClient.LastRequest.Effort);
        Assert.Contains("Finish chapter 3", fallbackClient.LastRequest.Prompt);
        Assert.Contains("If I drift to video sites, I'll write 50 words first", fallbackClient.LastRequest.Prompt);
        Assert.Contains("12 of the last 15 active minutes", fallbackClient.LastRequest.Prompt);

        var liveClient = new CapturingLlmClient(new LlmResponse(
            "You committed to \"Finish chapter 3\". Ready to close YouTube and write 50 words?",
            Usage: new LlmUsage("claude-sonnet-4-6", 100, 25, 0, 0),
            IsFallback: false));
        var liveCoach = new CoachService(
            sp.GetRequiredService<IContextService>(),
            sp.GetRequiredService<IRuleEngine>(),
            sp.GetRequiredService<IDecisionEngine>(),
            sp.GetRequiredService<IGoalRepository>(),
            sp.GetRequiredService<ICoachingContextBuilder>(),
            sp.GetRequiredService<ISpanService>(),
            sp.GetRequiredService<IMemoryService>(),
            sp.GetRequiredService<ISettingsRepository>(),
            liveClient,
            NullLogger<CoachService>.Instance,
            sp.GetRequiredService<IPrivacyFilter>(),
            _clock);

        var liveIntervention = await liveCoach.EvaluateInterventionAsync();

        Assert.NotNull(liveIntervention);
        Assert.Equal(commitment.Id, liveIntervention.CommitmentId);
        Assert.Equal(
            "You committed to \"Finish chapter 3\". Ready to close YouTube and write 50 words?",
            liveIntervention.Message);
    }

    private async Task<Commitment> CreateCommitmentAsync(
        string text,
        DateOnly date,
        Guid? goalId = null,
        string? ifThenPlan = null)
    {
        using var scope = _provider.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<ICommitmentService>();
        return await service.CreateAsync(
            text,
            date,
            LocalDay.At(date, new TimeOnly(17, 0), _zone),
            CommitmentSource.MorningCheckIn,
            goalId,
            ifThenPlan: ifThenPlan);
    }

    private async Task SeedWindowAsync(string app, string title, DateTimeOffset at)
    {
        using var scope = _provider.CreateScope();
        var eventStore = scope.ServiceProvider.GetRequiredService<IEventStore>();
        await eventStore.AppendAsync(ActivityEvent.Create(
            EventType.WindowChanged,
            "WindowMonitor",
            EventPayload.FromDictionary(new Dictionary<string, string>
            {
                ["application"] = app,
                ["windowTitle"] = title
            }),
            timestamp: at));
    }

    private async Task SeedIdleAsync(DateTimeOffset idleStart, DateTimeOffset idleEnd)
    {
        using var scope = _provider.CreateScope();
        var eventStore = scope.ServiceProvider.GetRequiredService<IEventStore>();
        await eventStore.AppendAsync(ActivityEvent.Create(
            EventType.IdleStarted,
            "IdleMonitor",
            EventPayload.FromDictionary(new Dictionary<string, string>
            {
                ["idleSince"] = idleStart.ToString("O")
            }),
            timestamp: idleStart.AddMinutes(2)));
        await eventStore.AppendAsync(ActivityEvent.Create(
            EventType.IdleEnded,
            "IdleMonitor",
            timestamp: idleEnd));
    }

    private sealed class CapturingLlmClient : ILlmClient
    {
        private readonly LlmResponse _response;

        public CapturingLlmClient(LlmResponse response) => _response = response;

        public LlmRequest? LastRequest { get; private set; }

        public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct = default)
        {
            LastRequest = request;
            return Task.FromResult(_response);
        }
    }
}
