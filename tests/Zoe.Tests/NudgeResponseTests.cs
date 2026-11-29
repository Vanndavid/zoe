using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Zoe.AI.DependencyInjection;
using Zoe.Application.Interfaces;
using Zoe.Application.Services;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Domain.ValueObjects;
using Zoe.Infrastructure.DependencyInjection;

namespace Zoe.Tests;

public class NudgeResponseTests : IAsyncLifetime
{
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"zoe-nudge-resp-{Guid.NewGuid():N}.db");
    private readonly TimeZoneInfo _zone = LocalDayTests.CreateDstZone();
    private readonly DateOnly _monday = new(2026, 6, 15);
    private readonly FakeTimeProvider _clock = new();
    private readonly FakePromptService _prompts = new();
    private ServiceProvider _provider = null!;

    public async Task InitializeAsync()
    {
        _clock.SetLocalTimeZone(_zone);
        _clock.SetUtcNow(LocalDay.At(_monday, new TimeOnly(11, 0), _zone));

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
        services.AddSingleton<IPromptService>(_prompts);

        _provider = services.BuildServiceProvider();
        await _provider.MigrateZoeDatabaseAsync();

        await _provider.GetRequiredService<ISettingsRepository>().SaveAsync(new UserSettings
        {
            WorkDayStart = new TimeOnly(9, 0),
            WorkDayEnd = new TimeOnly(17, 0),
            EveningCheckInTime = new TimeOnly(17, 30),
            CheckInDays = CheckInDays.Weekdays,
            InterventionCooldownMinutes = 15,
            MaxInterventionsPerHour = 6
        });
    }

    public async Task DisposeAsync()
    {
        await _provider.DisposeAsync();
        TestDatabase.Delete(_databasePath);
    }

    [Theory]
    [InlineData(NudgePrompts.BackButton)]
    [InlineData(NudgePrompts.ThisIsWorkButton)]
    [InlineData(NudgePrompts.MoveItButton)]
    [InlineData(NudgePrompts.SnoozeButton)]
    public async Task EveryButton_RecordsNudgeFeedbackEvent(string buttonId)
    {
        var commitment = await CreateCommitmentAsync("Write parser tests", _monday);
        await SeedWindowAsync("chrome", "Reddit - front page - Google Chrome", _clock.GetUtcNow().AddMinutes(-12));

        var intervention = await DeliverNudgeAsync();
        Assert.NotNull(intervention);
        Assert.Equal(commitment.Id, intervention.CommitmentId);

        var prompt = Assert.Single(_prompts.Shown);
        Assert.Equal(NudgePrompts.Kind, prompt.Kind);
        Assert.Equal(intervention.Id.ToString(), prompt.ReferenceId);

        await DispatchNudgeAnswerAsync(intervention.Id, buttonId);

        var feedback = await GetEventsAsync(EventType.NudgeFeedback);
        var recorded = Assert.Single(feedback);
        Assert.Equal(intervention.Id.ToString(), recorded.Payload.Get("interventionId"));
        Assert.Equal(buttonId, recorded.Payload.Get("buttonId"));
    }

    [Fact]
    public async Task BodyClickOrUnknownButton_IsIgnored()
    {
        var commitment = await CreateCommitmentAsync("Write parser tests", _monday);
        await SeedWindowAsync("chrome", "Reddit - front page - Google Chrome", _clock.GetUtcNow().AddMinutes(-12));

        var intervention = await DeliverNudgeAsync();
        Assert.NotNull(intervention);

        await DispatchNudgeAnswerAsync(intervention.Id, buttonId: null);
        await DispatchNudgeAnswerAsync(intervention.Id, buttonId: "not-a-button");

        Assert.Empty(await GetEventsAsync(EventType.NudgeFeedback));
        Assert.Empty(await GetEventsAsync(EventType.NudgeSnoozed));
        Assert.Empty(await GetEventsAsync(EventType.ClassificationCorrected));
        var reloaded = await _provider.GetRequiredService<ICommitmentRepository>().GetByIdAsync(commitment.Id);
        Assert.Equal(CommitmentStatus.Open, reloaded!.Status);
    }

    [Fact]
    public async Task BackButton_RecordsFeedbackWithoutChangingState()
    {
        var commitment = await CreateCommitmentAsync("Finish unit tests", _monday);
        await SeedWindowAsync("Steam", "Store", _clock.GetUtcNow().AddMinutes(-12));

        var intervention = await DeliverNudgeAsync();
        Assert.NotNull(intervention);

        await DispatchNudgeAnswerAsync(intervention.Id, NudgePrompts.BackButton);

        var feedback = Assert.Single(await GetEventsAsync(EventType.NudgeFeedback));
        Assert.Equal(NudgePrompts.BackButton, feedback.Payload.Get("buttonId"));
        Assert.Empty(await GetEventsAsync(EventType.ClassificationCorrected));
        Assert.Empty(await GetEventsAsync(EventType.NudgeSnoozed));
        var reloaded = await _provider.GetRequiredService<ICommitmentRepository>().GetByIdAsync(commitment.Id);
        Assert.Equal(CommitmentStatus.Open, reloaded!.Status);
    }

    [Fact]
    public async Task ThisIsWork_OnBrowserSpan_CorrectsCoveringSpanAtNudgeTimeWithTitleContainsAndGoal()
    {
        var goal = new Goal { Name = "System design", Priority = 1 };
        await _provider.GetRequiredService<IGoalRepository>().AddAsync(goal);
        var commitment = await CreateCommitmentAsync("Draft architecture doc", _monday, goal.Id);

        // Browser tab is unclassified/unaligned for 12 minutes when the nudge fires at 11:00.
        var nudgeTime = _clock.GetUtcNow();
        await SeedWindowAsync("chrome", "Architecture Design Notes - Google Chrome", nudgeTime.AddMinutes(-12));

        var intervention = await DeliverNudgeAsync();
        Assert.NotNull(intervention);
        Assert.Equal(commitment.Id, intervention.CommitmentId);

        // User switches to a different app after the nudge, then clicks "This is work" at 11:02.
        await SeedWindowAsync("Steam", "Library", nudgeTime.AddMinutes(1));
        _clock.Advance(TimeSpan.FromMinutes(2));

        await DispatchNudgeAnswerAsync(intervention.Id, NudgePrompts.ThisIsWorkButton);

        var correctedEvent = Assert.Single(await GetEventsAsync(EventType.ClassificationCorrected));
        Assert.Equal(CorrectionScope.TitleContains.ToString(), correctedEvent.Payload.Get("scope"));
        Assert.Equal(ActivityCategory.Work.ToString(), correctedEvent.Payload.Get("toCategory"));
        Assert.Equal(goal.Id.ToString(), correctedEvent.Payload.Get("goalId"));
        Assert.Equal("nudge", correctedEvent.Payload.Get("origin"));

        var rules = await _provider.GetRequiredService<IClassificationRuleRepository>().GetAllAsync();
        var topRule = rules[0];
        Assert.Equal("chrome", topRule.AppPattern);
        Assert.Equal("Architecture Design Notes", topRule.TitlePattern);
        Assert.Equal(ActivityCategory.Work, topRule.Category);
        Assert.Equal(goal.Id, topRule.GoalId);
        Assert.Equal(RuleSource.Correction, topRule.Source);

        var classifier = _provider.GetRequiredService<IActivityClassifier>();
        var matchingTab = classifier.Classify("chrome", "Architecture Design Notes - Google Chrome");
        var otherTab = classifier.Classify("chrome", "Reddit - front page - Google Chrome");
        Assert.Equal(ActivityCategory.Work, matchingTab.Category);
        Assert.Equal(goal.Id, matchingTab.GoalId);
        Assert.Equal(ActivityCategory.Distraction, otherTab.Category);
    }

    [Fact]
    public async Task ThisIsWork_OnBrowserWithEmptyTitle_FallsBackToAppScope()
    {
        await CreateCommitmentAsync("Write docs", _monday);
        await SeedWindowAsync("chrome", string.Empty, _clock.GetUtcNow().AddMinutes(-12));

        var intervention = await DeliverNudgeAsync();
        Assert.NotNull(intervention);

        await DispatchNudgeAnswerAsync(intervention.Id, NudgePrompts.ThisIsWorkButton);

        var correctedEvent = Assert.Single(await GetEventsAsync(EventType.ClassificationCorrected));
        Assert.Equal(CorrectionScope.App.ToString(), correctedEvent.Payload.Get("scope"));
        Assert.Equal("nudge", correctedEvent.Payload.Get("origin"));

        var rules = await _provider.GetRequiredService<IClassificationRuleRepository>().GetAllAsync();
        Assert.Equal("chrome", rules[0].AppPattern);
        Assert.Null(rules[0].TitlePattern);
        Assert.Equal(ActivityCategory.Work, rules[0].Category);
    }

    [Fact]
    public async Task ThisIsWork_OnNonBrowserSpan_UsesAppScopeWithCommitmentsGoal()
    {
        var goal = new Goal { Name = "Team collaboration", Priority = 1 };
        await _provider.GetRequiredService<IGoalRepository>().AddAsync(goal);
        await CreateCommitmentAsync("Coordinate release checklist", _monday, goal.Id);

        await SeedWindowAsync("Discord", "#release-coordination", _clock.GetUtcNow().AddMinutes(-12));

        var intervention = await DeliverNudgeAsync();
        Assert.NotNull(intervention);

        await DispatchNudgeAnswerAsync(intervention.Id, NudgePrompts.ThisIsWorkButton);

        var correctedEvent = Assert.Single(await GetEventsAsync(EventType.ClassificationCorrected));
        Assert.Equal(CorrectionScope.App.ToString(), correctedEvent.Payload.Get("scope"));
        Assert.Equal(ActivityCategory.Work.ToString(), correctedEvent.Payload.Get("toCategory"));
        Assert.Equal(goal.Id.ToString(), correctedEvent.Payload.Get("goalId"));
        Assert.Equal("nudge", correctedEvent.Payload.Get("origin"));

        var rules = await _provider.GetRequiredService<IClassificationRuleRepository>().GetAllAsync();
        var topRule = rules[0];
        Assert.Equal("Discord", topRule.AppPattern);
        Assert.Null(topRule.TitlePattern);
        Assert.Equal(ActivityCategory.Work, topRule.Category);
        Assert.Equal(goal.Id, topRule.GoalId);
        Assert.Equal(RuleSource.Correction, topRule.Source);
    }

    [Fact]
    public async Task MoveIt_OpenCommitment_RenegotiatesToNextCheckInDayAtEveningTime()
    {
        // Friday -> next weekday check-in day is Monday.
        var friday = new DateOnly(2026, 6, 19);
        var nextMonday = new DateOnly(2026, 6, 22);
        _clock.SetUtcNow(LocalDay.At(friday, new TimeOnly(11, 0), _zone));

        var commitment = await CreateCommitmentAsync("Finish schema cleanup", friday);
        await SeedWindowAsync("Steam", "Store", _clock.GetUtcNow().AddMinutes(-12));

        var intervention = await DeliverNudgeAsync();
        Assert.NotNull(intervention);

        await DispatchNudgeAnswerAsync(intervention.Id, NudgePrompts.MoveItButton);

        var repo = _provider.GetRequiredService<ICommitmentRepository>();
        var oldCommitment = await repo.GetByIdAsync(commitment.Id);
        Assert.NotNull(oldCommitment);
        Assert.Equal(CommitmentStatus.Renegotiated, oldCommitment.Status);
        Assert.NotNull(oldCommitment.RenegotiatedToId);

        var successor = await repo.GetByIdAsync(oldCommitment.RenegotiatedToId.Value);
        Assert.NotNull(successor);
        Assert.Equal(CommitmentStatus.Open, successor.Status);
        Assert.Equal(commitment.Text, successor.Text);
        Assert.Equal(nextMonday, successor.LocalDate);
        Assert.Equal(LocalDay.At(nextMonday, new TimeOnly(17, 30), _zone), successor.DueAt);
        Assert.Equal(commitment.Id, successor.RenegotiatedFromId);

        var feedback = Assert.Single(await GetEventsAsync(EventType.NudgeFeedback));
        Assert.Equal(NudgePrompts.MoveItButton, feedback.Payload.Get("buttonId"));
    }

    [Fact]
    public async Task MoveIt_StaleCommitment_IsIgnoredWhileRecordingFeedback()
    {
        var commitment = await CreateCommitmentAsync("Ship telemetry fix", _monday);
        await SeedWindowAsync("Steam", "Store", _clock.GetUtcNow().AddMinutes(-12));

        var intervention = await DeliverNudgeAsync();
        Assert.NotNull(intervention);

        using (var resolveScope = _provider.CreateScope())
        {
            await resolveScope.ServiceProvider.GetRequiredService<ICommitmentService>()
                .RecordOutcomeAsync(commitment.Id, CommitmentStatus.Kept);
        }

        await DispatchNudgeAnswerAsync(intervention.Id, NudgePrompts.MoveItButton);

        var repo = _provider.GetRequiredService<ICommitmentRepository>();
        var reloaded = await repo.GetByIdAsync(commitment.Id);
        Assert.Equal(CommitmentStatus.Kept, reloaded!.Status);
        Assert.Null(reloaded.RenegotiatedToId);
        Assert.Empty(await repo.GetForDateAsync(_monday.AddDays(1)));

        var feedback = Assert.Single(await GetEventsAsync(EventType.NudgeFeedback));
        Assert.Equal(NudgePrompts.MoveItButton, feedback.Payload.Get("buttonId"));
    }

    [Fact]
    public async Task Snooze_SuppressesNudgesForOneHourAndResumesAfter()
    {
        await CreateCommitmentAsync("Complete API refactor", _monday);
        await SeedWindowAsync("Steam", "Store", _clock.GetUtcNow().AddMinutes(-12));

        var firstNudge = await DeliverNudgeAsync();
        Assert.NotNull(firstNudge);
        Assert.Single(_prompts.Shown);

        var snoozedAt = _clock.GetUtcNow();
        await DispatchNudgeAnswerAsync(firstNudge.Id, NudgePrompts.SnoozeButton);

        var snoozeEvent = Assert.Single(await GetEventsAsync(EventType.NudgeSnoozed));
        var expectedUntil = snoozedAt.AddHours(1);
        Assert.Equal(expectedUntil.ToString("O"), snoozeEvent.Payload.Get("until"));
        Assert.True(DateTimeOffset.TryParse(
            snoozeEvent.Payload.Get("until"),
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out var parsedUntil));
        Assert.Equal(expectedUntil, parsedUntil);

        // 20 minutes later: past the 15-minute cooldown, but still inside the 1-hour snooze.
        _clock.Advance(TimeSpan.FromMinutes(20));
        var duringSnoozeRules = await EvaluateRulesAsync();
        Assert.True(duringSnoozeRules.ShouldSuppressIntervention);
        Assert.Contains("Snoozed", duringSnoozeRules.TriggeredRules);
        Assert.Null(await DeliverNudgeAsync());
        Assert.Single(_prompts.Shown);

        // 59 minutes after snooze: still suppressed.
        _clock.Advance(TimeSpan.FromMinutes(39));
        var almostExpiredRules = await EvaluateRulesAsync();
        Assert.True(almostExpiredRules.ShouldSuppressIntervention);
        Assert.Contains("Snoozed", almostExpiredRules.TriggeredRules);
        Assert.Null(await DeliverNudgeAsync());
        Assert.Single(_prompts.Shown);

        // Exactly 1 hour after snooze: snooze expires and nudges resume.
        _clock.Advance(TimeSpan.FromMinutes(1));
        var afterSnoozeRules = await EvaluateRulesAsync();
        Assert.False(afterSnoozeRules.ShouldSuppressIntervention);
        Assert.DoesNotContain("Snoozed", afterSnoozeRules.TriggeredRules);

        var resumedNudge = await DeliverNudgeAsync();
        Assert.NotNull(resumedNudge);
        Assert.True(resumedNudge.WasDelivered);
        Assert.Equal(2, _prompts.Shown.Count);
    }

    private async Task<Commitment> CreateCommitmentAsync(string text, DateOnly date, Guid? goalId = null)
    {
        using var scope = _provider.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<ICommitmentService>();
        return await service.CreateAsync(
            text,
            date,
            LocalDay.At(date, new TimeOnly(17, 30), _zone),
            CommitmentSource.MorningCheckIn,
            goalId);
    }

    private async Task SeedWindowAsync(string app, string title, DateTimeOffset at)
    {
        var eventBus = _provider.GetRequiredService<IEventBus>();
        await eventBus.PublishAsync(ActivityEvent.Create(
            EventType.WindowChanged,
            "WindowMonitor",
            EventPayload.FromDictionary(new Dictionary<string, string>
            {
                ["application"] = app,
                ["windowTitle"] = title
            }),
            timestamp: at));
    }

    private async Task<Intervention?> DeliverNudgeAsync()
    {
        using var scope = _provider.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IInterventionDeliveryService>()
            .EvaluateAndDeliverAsync();
    }

    private async Task DispatchNudgeAnswerAsync(Guid interventionId, string? buttonId)
    {
        var dispatcher = _provider.GetRequiredService<IPromptDispatcher>();
        await dispatcher.DispatchAsync(new PromptResponse(
            Kind: NudgePrompts.Kind,
            ReferenceId: interventionId.ToString(),
            ButtonId: buttonId,
            Text: null,
            AnsweredAt: _clock.GetUtcNow()));
    }

    private async Task<RuleEvaluationResult> EvaluateRulesAsync()
    {
        using var scope = _provider.CreateScope();
        var contextService = scope.ServiceProvider.GetRequiredService<IContextService>();
        var ruleEngine = scope.ServiceProvider.GetRequiredService<IRuleEngine>();
        var settings = (await _provider.GetRequiredService<ISettingsRepository>().GetAsync())!;
        var context = await contextService.GetCurrentContextAsync();
        return ruleEngine.Evaluate(context, settings);
    }

    private async Task<IReadOnlyList<ActivityEvent>> GetEventsAsync(EventType type)
    {
        using var scope = _provider.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IEventStore>().GetByTypeAsync(type);
    }
}
