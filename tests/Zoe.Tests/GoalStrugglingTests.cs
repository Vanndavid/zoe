using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Zoe.Application.Interfaces;
using Zoe.Application.Services.Reviews;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Domain.ValueObjects;
using Zoe.Infrastructure.DependencyInjection;
using ActivityEvent = Zoe.Domain.Entities.ActivityEvent;

namespace Zoe.Tests;

public class GoalStrugglingTests : IAsyncLifetime
{
    private static readonly TimeZoneInfo DstZone = LocalDayTests.CreateDstZone();

    // Mon 2026-06-15 through Sun 2026-06-21
    private static readonly DateOnly WeekMinus2Monday = new(2026, 6, 1);
    private static readonly DateOnly WeekMinus1Monday = new(2026, 6, 8);
    private static readonly DateOnly Monday = new(2026, 6, 15);
    private static readonly DateOnly Sunday = new(2026, 6, 21);

    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"zoe-struggle-{Guid.NewGuid():N}.db");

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
    public async Task DetectAsync_FlagsGoalWithThreeSlippedCommitmentsInLastFourteenDays()
    {
        var clock = CreateClock(Sunday, new TimeOnly(17, 0));
        await using var provider = BuildProvider(clock);

        var goalRepo = provider.GetRequiredService<IGoalRepository>();
        var flaggedGoal = new Goal { Name = "Write book", IsActive = true, Priority = 1 };
        var healthyGoal = new Goal { Name = "Exercise", IsActive = true, Priority = 2 };
        await goalRepo.AddAsync(flaggedGoal);
        await goalRepo.AddAsync(healthyGoal);

        var commitmentRepo = provider.GetRequiredService<ICommitmentRepository>();
        // 3 slipped commitments across Missed, Renegotiated, NoAnswer inside the 14-day window (June 8..June 21).
        await commitmentRepo.AddAsync(MakeCommitment(new DateOnly(2026, 6, 8), CommitmentStatus.Missed, flaggedGoal.Id));
        await commitmentRepo.AddAsync(MakeCommitment(new DateOnly(2026, 6, 12), CommitmentStatus.Renegotiated, flaggedGoal.Id));
        await commitmentRepo.AddAsync(MakeCommitment(new DateOnly(2026, 6, 19), CommitmentStatus.NoAnswer, flaggedGoal.Id));

        // Healthy goal has only 2 slipped inside window + 1 older outside 14-day window (June 7) + 2 Kept.
        await commitmentRepo.AddAsync(MakeCommitment(new DateOnly(2026, 6, 7), CommitmentStatus.Missed, healthyGoal.Id));
        await commitmentRepo.AddAsync(MakeCommitment(new DateOnly(2026, 6, 10), CommitmentStatus.Missed, healthyGoal.Id));
        await commitmentRepo.AddAsync(MakeCommitment(new DateOnly(2026, 6, 15), CommitmentStatus.Renegotiated, healthyGoal.Id));
        await commitmentRepo.AddAsync(MakeCommitment(new DateOnly(2026, 6, 16), CommitmentStatus.Kept, healthyGoal.Id));
        await commitmentRepo.AddAsync(MakeCommitment(new DateOnly(2026, 6, 17), CommitmentStatus.Partial, healthyGoal.Id));

        await using var scope = provider.CreateAsyncScope();
        var detector = scope.ServiceProvider.GetRequiredService<IGoalStrugglingDetector>();
        var struggles = await detector.DetectAsync(Monday);

        var struggle = Assert.Single(struggles);
        Assert.Equal(flaggedGoal.Id, struggle.GoalId);
        Assert.Contains("3 commitments", struggle.Reason);
    }

    [Fact]
    public async Task DetectAsync_FlagsGoalUnderHalfTargetForThreeConsecutiveWeeks()
    {
        var clock = CreateClock(Sunday, new TimeOnly(17, 0));
        await using var provider = BuildProvider(clock);

        var goalRepo = provider.GetRequiredService<IGoalRepository>();
        var strugglingGoal = new Goal { Name = "Deep study", WeeklyHoursTarget = 10, IsActive = true, Priority = 1 };
        var recoveringGoal = new Goal { Name = "Guitar", WeeklyHoursTarget = 4, IsActive = true, Priority = 2 };
        var noTargetGoal = new Goal { Name = "Journal", WeeklyHoursTarget = null, IsActive = true, Priority = 3 };
        await goalRepo.AddAsync(strugglingGoal);
        await goalRepo.AddAsync(recoveringGoal);
        await goalRepo.AddAsync(noTargetGoal);

        var spanRepo = provider.GetRequiredService<ISpanRepository>();
        // Struggling goal: 4h, 2h, 4.5h (all < 5h = 50% of 10h) -> flagged.
        // Recovering goal: 1h, 2h (exactly 50% of 4h!), 1h -> NOT flagged.
        await spanRepo.ReplaceDayAsync(WeekMinus2Monday,
        [
            MakeSpan(WeekMinus2Monday, 9, 0, 13, 0, strugglingGoal.Id), // 4h
            MakeSpan(WeekMinus2Monday, 14, 0, 15, 0, recoveringGoal.Id) // 1h
        ]);
        await spanRepo.ReplaceDayAsync(WeekMinus1Monday,
        [
            MakeSpan(WeekMinus1Monday, 9, 0, 11, 0, strugglingGoal.Id), // 2h
            MakeSpan(WeekMinus1Monday, 14, 0, 16, 0, recoveringGoal.Id) // 2h (50%)
        ]);
        await spanRepo.ReplaceDayAsync(Monday,
        [
            MakeSpan(Monday, 9, 0, 13, 30, strugglingGoal.Id), // 4.5h
            MakeSpan(Monday, 14, 0, 15, 0, recoveringGoal.Id)  // 1h
        ]);

        await using var scope = provider.CreateAsyncScope();
        var detector = scope.ServiceProvider.GetRequiredService<IGoalStrugglingDetector>();
        var struggles = await detector.DetectAsync(Monday);

        var struggle = Assert.Single(struggles);
        Assert.Equal(strugglingGoal.Id, struggle.GoalId);
        Assert.Contains("50%", struggle.Reason);
        Assert.Contains("3 weeks", struggle.Reason);
    }

    [Fact]
    public async Task DetectAsync_RespectsThreeWeekKeepCooldown()
    {
        var clock = CreateClock(Sunday, new TimeOnly(17, 0));
        await using var provider = BuildProvider(clock);

        var goalRepo = provider.GetRequiredService<IGoalRepository>();
        var recentlyKeptGoal = new Goal { Name = "Side project", WeeklyHoursTarget = 6, IsActive = true, Priority = 1 };
        var expiredCooldownGoal = new Goal { Name = "Language", WeeklyHoursTarget = 6, IsActive = true, Priority = 2 };
        await goalRepo.AddAsync(recentlyKeptGoal);
        await goalRepo.AddAsync(expiredCooldownGoal);

        var eventBus = provider.GetRequiredService<IEventBus>();
        // Dismissed 10 days ago (inside 3-week cooldown) -> skipped.
        await eventBus.PublishAsync(ActivityEvent.Create(
            EventType.GoalStruggleDismissed,
            "Test",
            EventPayload.Empty.With("goalId", recentlyKeptGoal.Id.ToString()),
            timestamp: At(Sunday.AddDays(-10), 17, 0)));

        // Dismissed 22 days ago (older than 3 weeks) -> flagged again.
        await eventBus.PublishAsync(ActivityEvent.Create(
            EventType.GoalStruggleDismissed,
            "Test",
            EventPayload.Empty.With("goalId", expiredCooldownGoal.Id.ToString()),
            timestamp: At(Sunday.AddDays(-22), 17, 0)));

        await using var scope = provider.CreateAsyncScope();
        var detector = scope.ServiceProvider.GetRequiredService<IGoalStrugglingDetector>();
        var struggles = await detector.DetectAsync(Monday);

        var struggle = Assert.Single(struggles);
        Assert.Equal(expiredCooldownGoal.Id, struggle.GoalId);
    }

    [Fact]
    public async Task DetectAsync_IgnoresArchivedAndCompletedGoals()
    {
        var clock = CreateClock(Sunday, new TimeOnly(17, 0));
        await using var provider = BuildProvider(clock);

        var goalRepo = provider.GetRequiredService<IGoalRepository>();
        var archivedGoal = new Goal { Name = "Archived", WeeklyHoursTarget = 8, IsActive = false };
        var completedGoal = new Goal { Name = "Completed", WeeklyHoursTarget = 8, IsActive = true, CompletedAt = At(Monday, 10, 0) };
        await goalRepo.AddAsync(archivedGoal);
        await goalRepo.AddAsync(completedGoal);

        var commitmentRepo = provider.GetRequiredService<ICommitmentRepository>();
        for (var i = 0; i < 4; i++)
        {
            await commitmentRepo.AddAsync(MakeCommitment(Monday.AddDays(i), CommitmentStatus.Missed, archivedGoal.Id));
            await commitmentRepo.AddAsync(MakeCommitment(Monday.AddDays(i), CommitmentStatus.Missed, completedGoal.Id));
        }

        await using var scope = provider.CreateAsyncScope();
        var detector = scope.ServiceProvider.GetRequiredService<IGoalStrugglingDetector>();
        var struggles = await detector.DetectAsync(Monday);

        Assert.Empty(struggles);
    }

    [Fact]
    public async Task WeeklyReviewSection_ListsFlaggedGoalsWithReasonsAndReturnsNullWhenEmpty()
    {
        var clock = CreateClock(Sunday, new TimeOnly(17, 0));
        await using var provider = BuildProvider(clock);

        await using (var emptyScope = provider.CreateAsyncScope())
        {
            var emptySection = emptyScope.ServiceProvider
                .GetServices<IWeeklyReviewSection>()
                .Single(s => s.Name == GoalStrugglingWeeklyReviewSection.SectionName);
            Assert.Null(await emptySection.BuildAsync(Monday));
        }

        var goalRepo = provider.GetRequiredService<IGoalRepository>();
        var goal = new Goal { Name = "Ship Zoe", WeeklyHoursTarget = 10, IsActive = true };
        await goalRepo.AddAsync(goal);

        await using var scope = provider.CreateAsyncScope();
        var section = scope.ServiceProvider
            .GetServices<IWeeklyReviewSection>()
            .Single(s => s.Name == GoalStrugglingWeeklyReviewSection.SectionName);

        var text = await section.BuildAsync(Monday);
        Assert.NotNull(text);
        Assert.Contains("Ship Zoe", text);
        Assert.Contains("50%", text);
    }

    [Fact]
    public async Task GoalStruggleActionService_AppliesKeepShrinkHorizonAndArchive()
    {
        var clock = CreateClock(Sunday, new TimeOnly(17, 0));
        await using var provider = BuildProvider(clock);

        var goalRepo = provider.GetRequiredService<IGoalRepository>();
        var goal = new Goal
        {
            Name = "Write tests",
            WeeklyHoursTarget = 10,
            Horizon = GoalHorizon.Week,
            IsActive = true
        };
        await goalRepo.AddAsync(goal);

        await using var scope = provider.CreateAsyncScope();
        var actions = scope.ServiceProvider.GetRequiredService<GoalStruggleActionService>();
        var detector = scope.ServiceProvider.GetRequiredService<IGoalStrugglingDetector>();

        // Initially flagged (0h across 3 weeks vs 10h target).
        Assert.Single(await detector.DetectAsync(Monday));

        // Shrink target -> updates via IGoalService.
        var shrunk = await actions.ShrinkTargetAsync(goal.Id, 4);
        Assert.Equal(4, shrunk.WeeklyHoursTarget);

        // Change horizon -> updates via IGoalService.
        var shifted = await actions.ChangeHorizonAsync(goal.Id, GoalHorizon.Year);
        Assert.Equal(GoalHorizon.Year, shifted.Horizon);

        // Keep -> publishes GoalStruggleDismissed event and suppresses detector for 3 weeks.
        await actions.DismissAsync(goal.Id);
        Assert.Empty(await detector.DetectAsync(Monday));

        var eventStore = scope.ServiceProvider.GetRequiredService<IEventStore>();
        var dismissed = await eventStore.GetByTypeAsync(EventType.GoalStruggleDismissed);
        Assert.Single(dismissed);
        Assert.Equal(goal.Id.ToString(), dismissed[0].Payload.Get("goalId"));

        // Archive -> marks goal inactive.
        await actions.ArchiveAsync(goal.Id);
        var reloaded = await goalRepo.GetByIdAsync(goal.Id);
        Assert.NotNull(reloaded);
        Assert.False(reloaded!.IsActive);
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

    private static ActivitySpan MakeSpan(
        DateOnly date,
        int startHour,
        int startMinute,
        int endHour,
        int endMinute,
        Guid goalId) =>
        new()
        {
            LocalDate = date,
            Start = At(date, startHour, startMinute),
            End = At(date, endHour, endMinute),
            Kind = SpanKind.Active,
            Application = "devenv",
            WindowTitle = "Zoe.sln",
            Category = nameof(ActivityCategory.Work),
            GoalId = goalId
        };

    private static Commitment MakeCommitment(DateOnly date, CommitmentStatus status, Guid goalId) =>
        new()
        {
            Text = $"Commitment on {date:yyyy-MM-dd}",
            LocalDate = date,
            DueAt = At(date, 18, 0),
            Source = CommitmentSource.MorningCheckIn,
            Status = status,
            GoalId = goalId,
            CreatedAt = At(date, 9, 0)
        };
}
