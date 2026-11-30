using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Zoe.Application.Interfaces;
using Zoe.Application.Services;
using Zoe.Application.Services.Reviews;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Domain.ValueObjects;
using Zoe.Infrastructure.DependencyInjection;
using ActivityEvent = Zoe.Domain.Entities.ActivityEvent;

namespace Zoe.Tests;

public class NudgeEffectivenessTests : IAsyncLifetime
{
    private static readonly TimeZoneInfo DstZone = LocalDayTests.CreateDstZone();

    // Mon 2026-06-15 through Sun 2026-06-21
    private static readonly DateOnly Monday = new(2026, 6, 15);
    private static readonly DateOnly Tuesday = new(2026, 6, 16);
    private static readonly DateOnly Wednesday = new(2026, 6, 17);
    private static readonly DateOnly Sunday = new(2026, 6, 21);

    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"zoe-nudge-eff-{Guid.NewGuid():N}.db");

    public async Task InitializeAsync()
    {
        var clock = CreateClock(Sunday, new TimeOnly(17, 0));
        await using var provider = BuildProvider(clock);
        await provider.MigrateZoeDatabaseAsync();
    }

    public Task DisposeAsync()
    {
        TestDatabase.Delete(_databasePath);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task GetWeekAsync_CountsReturnAtNineMinutesNotEleven_AndTracksButtonsAndCorrections()
    {
        var clock = CreateClock(Sunday, new TimeOnly(17, 0));
        await using var provider = BuildProvider(clock);

        var goalRepo = provider.GetRequiredService<IGoalRepository>();
        var customGoal = new Goal { Name = "Write", IsActive = true };
        await goalRepo.AddAsync(customGoal);

        var commitmentRepo = provider.GetRequiredService<ICommitmentRepository>();
        var commitment = new Commitment
        {
            Text = "Draft chapter",
            LocalDate = Tuesday,
            DueAt = At(Tuesday, 18, 0),
            Source = CommitmentSource.MorningCheckIn,
            Status = CommitmentStatus.Open,
            GoalId = customGoal.Id,
            CreatedAt = At(Tuesday, 9, 0)
        };
        await commitmentRepo.AddAsync(commitment);

        var eventBus = provider.GetRequiredService<IEventBus>();
        var nudge1Id = Guid.NewGuid();
        var nudge2Id = Guid.NewGuid();
        var nudge3Id = Guid.NewGuid();
        var nudge4Id = Guid.NewGuid();
        var undeliveredId = Guid.NewGuid();

        // Nudge 1 (Mon 10:00): aligned Work span starts at 10:09 (+9 min), lasts 5 min -> COUNTS.
        await eventBus.PublishAsync(MakeNudgeEvent(nudge1Id, At(Monday, 10, 0), delivered: true));
        // Nudge 2 (Mon 14:00): aligned Work span starts at 14:11 (+11 min), lasts 10 min -> DOES NOT COUNT.
        await eventBus.PublishAsync(MakeNudgeEvent(nudge2Id, At(Monday, 14, 0), delivered: true));
        // Nudge 3 (Tue 11:00): linked to commitment with customGoal; span at 11:04 (+4 min) has Unclassified category but matching GoalId, lasts 4 min -> COUNTS.
        await eventBus.PublishAsync(MakeNudgeEvent(nudge3Id, At(Tuesday, 11, 0), delivered: true, commitmentId: commitment.Id));
        // Nudge 4 (Wed 15:00): aligned span at 15:02 lasts only 2 minutes (< 3 min) -> DOES NOT COUNT.
        await eventBus.PublishAsync(MakeNudgeEvent(nudge4Id, At(Wednesday, 15, 0), delivered: true));
        // Undelivered nudge: ignored.
        await eventBus.PublishAsync(MakeNudgeEvent(undeliveredId, At(Wednesday, 16, 0), delivered: false));

        var spanRepo = provider.GetRequiredService<ISpanRepository>();
        await spanRepo.ReplaceDayAsync(Monday,
        [
            MakeSpan(Monday, 10, 9, 10, 14, nameof(ActivityCategory.Work), goalId: null),
            MakeSpan(Monday, 14, 11, 14, 21, nameof(ActivityCategory.Work), goalId: null)
        ]);
        await spanRepo.ReplaceDayAsync(Tuesday,
        [
            MakeSpan(Tuesday, 11, 4, 11, 8, nameof(ActivityCategory.Unclassified), goalId: customGoal.Id)
        ]);
        await spanRepo.ReplaceDayAsync(Wednesday,
        [
            MakeSpan(Wednesday, 15, 2, 15, 4, nameof(ActivityCategory.Work), goalId: null)
        ]);

        // Button presses.
        await eventBus.PublishAsync(MakeFeedbackEvent(nudge1Id, NudgePrompts.BackButton, At(Monday, 10, 1)));
        await eventBus.PublishAsync(MakeFeedbackEvent(nudge2Id, NudgePrompts.SnoozeButton, At(Monday, 14, 1)));
        await eventBus.PublishAsync(MakeFeedbackEvent(nudge3Id, NudgePrompts.BackButton, At(Tuesday, 11, 1)));

        // ClassificationCorrected: 2 with origin="nudge", 1 with origin="today" (ignored).
        await eventBus.PublishAsync(MakeCorrectionEvent(At(Monday, 10, 2), "nudge"));
        await eventBus.PublishAsync(MakeCorrectionEvent(At(Tuesday, 11, 2), "nudge"));
        await eventBus.PublishAsync(MakeCorrectionEvent(At(Wednesday, 12, 0), "today"));

        await using var scope = provider.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<INudgeEffectivenessService>();
        var week = await service.GetWeekAsync(Monday);

        Assert.Equal(Monday, week.WeekStart);
        Assert.Equal(4, week.Nudges);
        Assert.Equal(2, week.Returned);
        Assert.Equal(0.5, week.Rate, precision: 5);
        Assert.Equal(2, week.ButtonPresses[NudgePrompts.BackButton]);
        Assert.Equal(1, week.ButtonPresses[NudgePrompts.SnoozeButton]);
        Assert.Equal(2, week.ThisIsWorkCorrections);
    }

    [Fact]
    public async Task EnsureBaselineAsync_SetsBaselineOnceOnFirstWeekWithFiveOrMoreNudges()
    {
        var clock = CreateClock(Sunday, new TimeOnly(17, 0));
        await using var provider = BuildProvider(clock);

        var settingsRepo = provider.GetRequiredService<ISettingsRepository>();
        await using var scope = provider.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<NudgeEffectivenessService>();

        // Week with < 5 nudges does not set baseline.
        var smallWeek = new NudgeWeek(Monday.AddDays(-7), 4, 2, 0.5, new Dictionary<string, int>(), 0);
        var afterSmall = await service.EnsureBaselineAsync(smallWeek);
        Assert.Null(afterSmall.NudgeBaselineRate);
        Assert.Null(afterSmall.NudgeBaselineWeek);

        // First week with >= 5 nudges sets baseline.
        var baselineWeek = new NudgeWeek(Monday, 5, 2, 0.4, new Dictionary<string, int>(), 1);
        var afterBaseline = await service.EnsureBaselineAsync(baselineWeek);
        Assert.Equal(0.4, afterBaseline.NudgeBaselineRate);
        Assert.Equal(Monday, afterBaseline.NudgeBaselineWeek);

        // Subsequent week with >= 5 nudges does NOT overwrite baseline.
        var laterWeek = new NudgeWeek(Monday.AddDays(7), 8, 7, 0.875, new Dictionary<string, int>(), 0);
        var afterLater = await service.EnsureBaselineAsync(laterWeek);
        Assert.Equal(0.4, afterLater.NudgeBaselineRate);
        Assert.Equal(Monday, afterLater.NudgeBaselineWeek);

        var persisted = await settingsRepo.GetAsync();
        Assert.NotNull(persisted);
        Assert.Equal(0.4, persisted!.NudgeBaselineRate);
        Assert.Equal(Monday, persisted.NudgeBaselineWeek);
    }

    [Fact]
    public async Task ThresholdOffset_StaysWithinBounds_AndDecisionEngineAppliesIt()
    {
        // Low rate (< 0.3) adds 10 up to 30.
        Assert.Equal(10, NudgeEffectivenessService.ComputeNextOffset(0, 0.2));
        Assert.Equal(20, NudgeEffectivenessService.ComputeNextOffset(10, 0.0));
        Assert.Equal(30, NudgeEffectivenessService.ComputeNextOffset(20, 0.29));
        Assert.Equal(30, NudgeEffectivenessService.ComputeNextOffset(30, 0.1));

        // Middle band [0.3, 0.6] stays unchanged.
        Assert.Equal(20, NudgeEffectivenessService.ComputeNextOffset(20, 0.3));
        Assert.Equal(20, NudgeEffectivenessService.ComputeNextOffset(20, 0.6));

        // High rate (> 0.6) subtracts 5 down to 0.
        Assert.Equal(25, NudgeEffectivenessService.ComputeNextOffset(30, 0.61));
        Assert.Equal(0, NudgeEffectivenessService.ComputeNextOffset(5, 0.8));
        Assert.Equal(0, NudgeEffectivenessService.ComputeNextOffset(0, 0.9));

        // DecisionEngine applies NudgeThresholdOffset to 40, 60, and 80 cut-offs.
        var clock = CreateClock(Monday, new TimeOnly(11, 0));
        await using var provider = BuildProvider(clock);
        await using var scope = provider.CreateAsyncScope();
        var decisionEngine = scope.ServiceProvider.GetRequiredService<IDecisionEngine>();

        var context = new Context { ActiveApplication = "reddit", RiskLevel = "Low", FocusLevel = "Low" };
        var settingsWithOffset = new UserSettings { NudgeThresholdOffset = 15, MaxInterventionsPerHour = 10 };

        // Cut-offs are now 55 (Encourage), 75 (Warn), 95 (Escalate).
        Assert.Null(await decisionEngine.DecideAsync(context, new RuleEvaluationResult { DistractionScore = 54 }, settingsWithOffset));

        var encourage = await decisionEngine.DecideAsync(context, new RuleEvaluationResult { DistractionScore = 55 }, settingsWithOffset);
        Assert.NotNull(encourage);
        Assert.Equal(InterventionAction.Encourage, encourage!.Action);

        var warn = await decisionEngine.DecideAsync(context, new RuleEvaluationResult { DistractionScore = 75 }, settingsWithOffset);
        Assert.NotNull(warn);
        Assert.Equal(InterventionAction.Warn, warn!.Action);

        var escalate = await decisionEngine.DecideAsync(context, new RuleEvaluationResult { DistractionScore = 95 }, settingsWithOffset);
        Assert.NotNull(escalate);
        Assert.Equal(InterventionAction.Escalate, escalate!.Action);
    }

    [Fact]
    public async Task WeeklyReviewSection_FormatsNudgesBaselineAndCorrections()
    {
        var clock = CreateClock(Sunday, new TimeOnly(17, 0));
        await using var provider = BuildProvider(clock);

        var settingsRepo = provider.GetRequiredService<ISettingsRepository>();
        await settingsRepo.SaveAsync(new UserSettings
        {
            NudgeBaselineRate = 0.4,
            NudgeBaselineWeek = Monday.AddDays(-7)
        });

        var eventBus = provider.GetRequiredService<IEventBus>();
        var spanRepo = provider.GetRequiredService<ISpanRepository>();

        // 5 delivered nudges, 3 returned (60%), 2 "This is work" corrections.
        for (var i = 0; i < 5; i++)
        {
            await eventBus.PublishAsync(MakeNudgeEvent(Guid.NewGuid(), At(Monday, 10 + i, 0), delivered: true));
        }

        await spanRepo.ReplaceDayAsync(Monday,
        [
            MakeSpan(Monday, 10, 5, 10, 15, nameof(ActivityCategory.Work), null),
            MakeSpan(Monday, 11, 5, 11, 15, nameof(ActivityCategory.Work), null),
            MakeSpan(Monday, 12, 5, 12, 15, nameof(ActivityCategory.Learning), null)
        ]);

        await eventBus.PublishAsync(MakeCorrectionEvent(At(Monday, 13, 1), "nudge"));
        await eventBus.PublishAsync(MakeCorrectionEvent(At(Monday, 14, 1), "nudge"));

        await using var scope = provider.CreateAsyncScope();
        var section = scope.ServiceProvider
            .GetServices<IWeeklyReviewSection>()
            .Single(s => s.Name == NudgeEffectivenessWeeklyReviewSection.SectionName);

        var text = await section.BuildAsync(Monday);
        Assert.Equal("5 nudges · back on track 60% (baseline 40%) · 'This is work' pressed 2 times", text);
    }

    [Fact]
    public async Task ApplyWeeklyAdaptationAsync_PersistsBaselineAndAdjustedOffset()
    {
        var clock = CreateClock(Sunday, new TimeOnly(17, 0));
        await using var provider = BuildProvider(clock);

        var eventBus = provider.GetRequiredService<IEventBus>();
        // 5 delivered nudges, 1 returned (20% < 30%) -> sets baseline 0.2 and increases offset 0 -> 10.
        for (var i = 0; i < 5; i++)
        {
            await eventBus.PublishAsync(MakeNudgeEvent(Guid.NewGuid(), At(Monday, 10 + i, 0), delivered: true));
        }

        var spanRepo = provider.GetRequiredService<ISpanRepository>();
        await spanRepo.ReplaceDayAsync(Monday,
        [
            MakeSpan(Monday, 10, 2, 10, 10, nameof(ActivityCategory.Work), null)
        ]);

        await using var scope = provider.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<NudgeEffectivenessService>();
        var updated = await service.ApplyWeeklyAdaptationAsync(Monday);

        Assert.Equal(0.2, updated.NudgeBaselineRate);
        Assert.Equal(Monday, updated.NudgeBaselineWeek);
        Assert.Equal(10, updated.NudgeThresholdOffset);
    }

    private static DateTimeOffset At(DateOnly date, int hour, int minute) =>
        LocalDay.At(date, new TimeOnly(hour, minute), DstZone);

    private static FakeTimeProvider CreateClock(DateOnly date, TimeOnly time)
    {
        var clock = new FakeTimeProvider(LocalDay.At(date, time, DstZone));
        clock.SetLocalTimeZone(DstZone);
        return clock;
    }

    private ServiceProvider BuildProvider(TimeProvider clock)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:ZoeDatabase"] = $"Data Source={_databasePath}"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(clock);
        services.AddZoeInfrastructure(config);
        return services.BuildServiceProvider();
    }

    private static ActivityEvent MakeNudgeEvent(
        Guid interventionId,
        DateTimeOffset timestamp,
        bool delivered,
        Guid? commitmentId = null) =>
        ActivityEvent.Create(
            EventType.InterventionTriggered,
            "Test",
            EventPayload.FromDictionary(new Dictionary<string, string>
            {
                ["action"] = InterventionAction.Warn.ToString(),
                ["message"] = "Refocus",
                ["delivered"] = delivered ? "true" : "false",
                ["interventionId"] = interventionId.ToString(),
                ["commitmentId"] = commitmentId?.ToString() ?? string.Empty
            }),
            timestamp: timestamp);

    private static ActivityEvent MakeFeedbackEvent(Guid interventionId, string buttonId, DateTimeOffset timestamp) =>
        ActivityEvent.Create(
            EventType.NudgeFeedback,
            "Test",
            EventPayload.FromDictionary(new Dictionary<string, string>
            {
                ["interventionId"] = interventionId.ToString(),
                ["buttonId"] = buttonId
            }),
            timestamp: timestamp);

    private static ActivityEvent MakeCorrectionEvent(DateTimeOffset timestamp, string origin) =>
        ActivityEvent.Create(
            EventType.ClassificationCorrected,
            "Test",
            EventPayload.FromDictionary(new Dictionary<string, string>
            {
                ["scope"] = "App",
                ["fromCategory"] = "Distraction",
                ["toCategory"] = "Work",
                ["goalId"] = string.Empty,
                ["origin"] = origin
            }),
            timestamp: timestamp);

    private static ActivitySpan MakeSpan(
        DateOnly date,
        int startHour,
        int startMinute,
        int endHour,
        int endMinute,
        string category,
        Guid? goalId) =>
        new()
        {
            LocalDate = date,
            Start = At(date, startHour, startMinute),
            End = At(date, endHour, endMinute),
            Kind = SpanKind.Active,
            Application = "devenv",
            WindowTitle = "Zoe.sln",
            Category = category,
            GoalId = goalId
        };
}
