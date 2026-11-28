using Microsoft.Extensions.Configuration;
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

namespace Zoe.Tests;

public class GoalProgressTests
{
    private readonly TimeZoneInfo _zone = LocalDayTests.CreateDstZone();

    [Fact]
    public async Task GetDayAsync_SumsHoursPerActiveGoalAndCategoriesAndExcludesIdleAndArchived()
    {
        var day = new DateOnly(2026, 6, 17); // Wednesday
        var goalA = new Goal { Name = "Ship API", WeeklyHoursTarget = 10, Priority = 1, IsActive = true };
        var goalB = new Goal { Name = "Read papers", WeeklyHoursTarget = 4, Priority = 2, IsActive = true };
        var archivedGoal = new Goal { Name = "Old project", WeeklyHoursTarget = 5, Priority = 3, IsActive = false };
        var completedGoal = new Goal
        {
            Name = "Finished project",
            WeeklyHoursTarget = 3,
            Priority = 4,
            IsActive = false,
            CompletedAt = At(day.AddDays(-2), 18, 0)
        };

        var spans = new[]
        {
            ActiveSpan(day, 9, 0, 10, 30, "devenv", "Api.cs", "Work", goalA.Id),
            ActiveSpan(day, 10, 30, 11, 0, "devenv", "Tests.cs", "Work", goalA.Id),
            // Idle span with a category and goalId set defensively to verify it is still excluded.
            new ActivitySpan
            {
                LocalDate = day,
                Start = At(day, 11, 0),
                End = At(day, 11, 25),
                Kind = SpanKind.Idle,
                Category = "Work",
                GoalId = goalA.Id
            },
            // Span linked to an archived goal still counts toward Active and its category, but not Goals.
            ActiveSpan(day, 11, 25, 12, 25, "Code", "Legacy.cs", "Learning", archivedGoal.Id),
            // Span linked to a completed goal is also excluded from Goals.
            ActiveSpan(day, 13, 0, 13, 30, "Code", "Done.cs", "Admin", completedGoal.Id),
            // Unclassified / unknown category falls back to ActivityCategory.Unclassified.
            ActiveSpan(day, 14, 0, 14, 15, "notepad", "Scratch.txt", null, null),
            ActiveSpan(day, 14, 15, 14, 30, "mystery", "Unknown", "NotARealCategory", null)
        };

        var service = new GoalProgressService(
            new InMemorySpanService(spans),
            new InMemoryGoalRepository(goalA, goalB, archivedGoal, completedGoal));

        var progress = await service.GetDayAsync(day);

        Assert.Equal(day, progress.Date);
        Assert.Equal(TimeSpan.FromHours(4), progress.Active);
        Assert.Equal(TimeSpan.FromMinutes(25), progress.Idle);

        // Only active goals appear, including goalB with zero tracked time.
        Assert.Equal(2, progress.Goals.Count);
        Assert.Equal(new GoalProgress(goalA.Id, "Ship API", TimeSpan.FromHours(2), 10), progress.Goals[0]);
        Assert.Equal(new GoalProgress(goalB.Id, "Read papers", TimeSpan.Zero, 4), progress.Goals[1]);
        Assert.DoesNotContain(progress.Goals, g => g.GoalId == archivedGoal.Id || g.GoalId == completedGoal.Id);

        // Categories are summed from active spans only, ordered descending by duration.
        Assert.Equal(
            [
                new CategoryTotal(ActivityCategory.Work, TimeSpan.FromHours(2)),
                new CategoryTotal(ActivityCategory.Learning, TimeSpan.FromHours(1)),
                new CategoryTotal(ActivityCategory.Admin, TimeSpan.FromMinutes(30)),
                new CategoryTotal(ActivityCategory.Unclassified, TimeSpan.FromMinutes(30))
            ],
            progress.Categories);
    }

    [Fact]
    public async Task GetWeekAsync_UsesMondayToSundayBoundariesAndExcludesAdjacentWeeks()
    {
        // Week of Monday 2026-06-15 through Sunday 2026-06-21.
        var priorSunday = new DateOnly(2026, 6, 14);
        var monday = new DateOnly(2026, 6, 15);
        var wednesday = new DateOnly(2026, 6, 17);
        var sunday = new DateOnly(2026, 6, 21);
        var nextMonday = new DateOnly(2026, 6, 22);

        var goal = new Goal { Name = "Write book", WeeklyHoursTarget = 8, Priority = 1, IsActive = true };
        var archived = new Goal { Name = "Archived", WeeklyHoursTarget = 5, Priority = 2, IsActive = false };

        var spans = new[]
        {
            // Outside the week (prior Sunday) — must be excluded.
            ActiveSpan(priorSunday, 10, 0, 12, 0, "Code", "Chapter0.md", "Work", goal.Id),
            // Inside the week (Monday, Wednesday, Sunday).
            ActiveSpan(monday, 9, 0, 11, 0, "Code", "Chapter1.md", "Work", goal.Id),
            IdleSpan(monday, 11, 0, 11, 45),
            ActiveSpan(wednesday, 14, 0, 15, 30, "Code", "Chapter2.md", "Learning", goal.Id),
            ActiveSpan(wednesday, 16, 0, 17, 0, "Code", "Old.md", "Work", archived.Id),
            ActiveSpan(sunday, 19, 0, 20, 0, "Code", "Chapter3.md", "Work", goal.Id),
            // Outside the week (next Monday) — must be excluded.
            ActiveSpan(nextMonday, 9, 0, 12, 0, "Code", "Chapter4.md", "Work", goal.Id)
        };

        var spanService = new InMemorySpanService(spans);
        var service = new GoalProgressService(spanService, new InMemoryGoalRepository(goal, archived));

        var fromMonday = await service.GetWeekAsync(monday);
        var fromWednesday = await service.GetWeekAsync(wednesday);
        var fromSunday = await service.GetWeekAsync(sunday);

        foreach (var week in new[] { fromMonday, fromWednesday, fromSunday })
        {
            Assert.Equal(monday, week.WeekStart);
            var goalProgress = Assert.Single(week.Goals);
            Assert.Equal(goal.Id, goalProgress.GoalId);
            Assert.Equal("Write book", goalProgress.GoalName);
            // Monday 2h + Wednesday 1.5h + Sunday 1h = 4.5h (prior Sunday & next Monday excluded).
            Assert.Equal(TimeSpan.FromHours(4.5), goalProgress.Time);
            Assert.Equal(8, goalProgress.WeeklyHoursTarget);

            // Categories: Work = 2h (Mon) + 1h (Wed archived goal span) + 1h (Sun) = 4h; Learning = 1.5h. Idle excluded.
            Assert.Equal(
                [
                    new CategoryTotal(ActivityCategory.Work, TimeSpan.FromHours(4)),
                    new CategoryTotal(ActivityCategory.Learning, TimeSpan.FromHours(1.5))
                ],
                week.Categories);
        }

        Assert.Equal((monday, sunday), spanService.LastRangeRequest);
    }

    [Fact]
    public void DisplaySpanMerger_MergesConsecutiveSameAppAndCategoryAndPreservesBoundaries()
    {
        var day = new DateOnly(2026, 6, 17);
        var goalId = Guid.NewGuid();

        var input = new[]
        {
            // Intentionally pass out of order to verify chronological sorting.
            ActiveSpan(day, 9, 15, 9, 40, "code", "SpanService.cs", "Work", goalId),
            ActiveSpan(day, 9, 0, 9, 15, "Code", "Program.cs", "Work", goalId),
            // Same app, blank title — should preserve previous non-empty title ("SpanService.cs").
            ActiveSpan(day, 9, 40, 9, 50, "CODE", "   ", "Work", null),
            // Same app, different category — must stay separate.
            ActiveSpan(day, 9, 50, 10, 10, "Code", "Tutorial.md", "Learning", null),
            // Different app, same category — must stay separate.
            ActiveSpan(day, 10, 10, 10, 30, "chrome", "Docs", "Learning", null),
            // Idle separates two otherwise-identical active spans.
            IdleSpan(day, 10, 30, 10, 45),
            ActiveSpan(day, 10, 45, 11, 15, "chrome", "More Docs", "Learning", null)
        };

        var merged = DisplaySpanMerger.Merge(input);

        Assert.Equal(5, merged.Count);

        // First three Code/Work spans merged.
        Assert.Equal(SpanKind.Active, merged[0].Kind);
        Assert.Equal("Code", merged[0].Application);
        Assert.Equal(ActivityCategory.Work, merged[0].Category);
        Assert.Equal(At(day, 9, 0), merged[0].Start);
        Assert.Equal(At(day, 9, 50), merged[0].End);
        Assert.Equal(TimeSpan.FromMinutes(50), merged[0].Duration);
        Assert.Equal("SpanService.cs", merged[0].WindowTitle);
        Assert.Equal(goalId, merged[0].GoalId);
        Assert.Equal(3, merged[0].MergedCount);

        // Code/Learning kept separate.
        Assert.Equal("Code", merged[1].Application);
        Assert.Equal(ActivityCategory.Learning, merged[1].Category);
        Assert.Equal(TimeSpan.FromMinutes(20), merged[1].Duration);
        Assert.Equal(1, merged[1].MergedCount);

        // chrome/Learning before idle.
        Assert.Equal("chrome", merged[2].Application);
        Assert.Equal(ActivityCategory.Learning, merged[2].Category);
        Assert.Equal(TimeSpan.FromMinutes(20), merged[2].Duration);

        // Idle kept as idle.
        Assert.Equal(SpanKind.Idle, merged[3].Kind);
        Assert.Null(merged[3].Application);
        Assert.Equal(TimeSpan.FromMinutes(15), merged[3].Duration);

        // chrome/Learning after idle not merged across idle.
        Assert.Equal("chrome", merged[4].Application);
        Assert.Equal(At(day, 10, 45), merged[4].Start);
        Assert.Equal(TimeSpan.FromMinutes(30), merged[4].Duration);

        // Input spans were not mutated (display-only merge).
        Assert.Equal(7, input.Length);
        Assert.Equal(TimeSpan.FromMinutes(15), input[1].Duration);
    }

    private DateTimeOffset At(DateOnly date, int hour, int minute) =>
        LocalDay.At(date, new TimeOnly(hour, minute), _zone);

    private ActivitySpan ActiveSpan(
        DateOnly date,
        int startHour,
        int startMinute,
        int endHour,
        int endMinute,
        string app,
        string? title,
        string? category,
        Guid? goalId) =>
        new()
        {
            LocalDate = date,
            Start = At(date, startHour, startMinute),
            End = At(date, endHour, endMinute),
            Kind = SpanKind.Active,
            Application = app,
            WindowTitle = title,
            Category = category,
            GoalId = goalId
        };

    private ActivitySpan IdleSpan(DateOnly date, int startHour, int startMinute, int endHour, int endMinute) =>
        new()
        {
            LocalDate = date,
            Start = At(date, startHour, startMinute),
            End = At(date, endHour, endMinute),
            Kind = SpanKind.Idle
        };

    private sealed class InMemorySpanService : ISpanService
    {
        private readonly IReadOnlyList<ActivitySpan> _spans;

        public InMemorySpanService(IReadOnlyList<ActivitySpan> spans) => _spans = spans;

        public (DateOnly From, DateOnly To)? LastRangeRequest { get; private set; }

        public Task<IReadOnlyList<ActivitySpan>> GetSpansAsync(DateOnly localDate, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ActivitySpan>>(
                _spans.Where(s => s.LocalDate == localDate).OrderBy(s => s.Start).ToList());

        public Task<IReadOnlyList<ActivitySpan>> GetSpansAsync(DateOnly from, DateOnly to, CancellationToken ct = default)
        {
            LastRangeRequest = (from, to);
            return Task.FromResult<IReadOnlyList<ActivitySpan>>(
                _spans.Where(s => s.LocalDate >= from && s.LocalDate <= to).OrderBy(s => s.Start).ToList());
        }

        public Task RebuildAsync(DateOnly from, DateOnly to, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class InMemoryGoalRepository : IGoalRepository
    {
        private readonly IReadOnlyList<Goal> _goals;

        public InMemoryGoalRepository(params Goal[] goals) => _goals = goals;

        public Task<IReadOnlyList<Goal>> GetAllAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(_goals);

        public Task<Goal?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(_goals.FirstOrDefault(g => g.Id == id));

        public Task AddAsync(Goal goal, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task UpdateAsync(Goal goal, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task DeleteAsync(Guid id, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}

public class GoalProgressIntegrationTests : IAsyncLifetime
{
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"zoe-goal-progress-{Guid.NewGuid():N}.db");
    private readonly TimeZoneInfo _zone = LocalDayTests.CreateDstZone();
    private readonly FakeTimeProvider _clock = new();
    private ServiceProvider _serviceProvider = null!;

    public async Task InitializeAsync()
    {
        _clock.SetLocalTimeZone(_zone);
        // Wednesday 2026-06-17 12:00 local time.
        _clock.SetUtcNow(LocalDay.At(new DateOnly(2026, 6, 17), new TimeOnly(12, 0), _zone));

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
        var ruleService = _serviceProvider.GetRequiredService<IActivityRuleService>();
        await ruleService.WhenRelabelledAsync();
        await _serviceProvider.DisposeAsync();
        TestDatabase.Delete(_databasePath);
    }

    [Fact]
    public async Task AddZoeInfrastructure_ResolvesGoalProgressServiceAndAggregatesStoredAndLiveSpans()
    {
        var monday = new DateOnly(2026, 6, 15);
        var wednesday = new DateOnly(2026, 6, 17);
        var session1 = Guid.NewGuid();
        var session2 = Guid.NewGuid();

        Goal activeGoal;
        using (var setupScope = _serviceProvider.CreateScope())
        {
            var goalService = setupScope.ServiceProvider.GetRequiredService<IGoalService>();
            activeGoal = await goalService.CreateAsync(new Goal
            {
                Name = "Build Zoe",
                WeeklyHoursTarget = 10,
                Priority = 1
            });

            var ruleService = setupScope.ServiceProvider.GetRequiredService<IActivityRuleService>();
            await ruleService.AddAsync("devenv", null, ActivityCategory.Work, activeGoal.Id);
            await ruleService.WhenRelabelledAsync();

            var eventStore = setupScope.ServiceProvider.GetRequiredService<IEventStore>();
            // Monday: 1h work on devenv.
            await eventStore.AppendAsync(WindowEvent("devenv", "Zoe.sln", LocalDay.At(monday, new TimeOnly(9, 0), _zone), session1));
            await eventStore.AppendAsync(MonitoringStoppedEvent(LocalDay.At(monday, new TimeOnly(10, 0), _zone), session1));
            // Wednesday (today, live until 12:00): 2h work on devenv + 30m idle (11:00–11:30).
            await eventStore.AppendAsync(WindowEvent("devenv", "GoalProgressService.cs", LocalDay.At(wednesday, new TimeOnly(9, 30), _zone), session2));
            await eventStore.AppendAsync(IdleStartedEvent(LocalDay.At(wednesday, new TimeOnly(11, 0), _zone), LocalDay.At(wednesday, new TimeOnly(11, 2), _zone), session2));
            await eventStore.AppendAsync(ActivityEvent.Create(EventType.IdleEnded, "IdleMonitor", sessionId: session2, timestamp: LocalDay.At(wednesday, new TimeOnly(11, 30), _zone)));
        }

        using var scope = _serviceProvider.CreateScope();
        var progressService = scope.ServiceProvider.GetRequiredService<IGoalProgressService>();

        var todayProgress = await progressService.GetDayAsync(wednesday);
        Assert.Equal(wednesday, todayProgress.Date);
        Assert.Equal(TimeSpan.FromHours(2), todayProgress.Active);
        Assert.Equal(TimeSpan.FromMinutes(30), todayProgress.Idle);
        Assert.Equal(TimeSpan.FromHours(2), Assert.Single(todayProgress.Goals).Time);

        var weekProgress = await progressService.GetWeekAsync(wednesday);
        Assert.Equal(monday, weekProgress.WeekStart);
        var weeklyGoal = Assert.Single(weekProgress.Goals);
        Assert.Equal(activeGoal.Id, weeklyGoal.GoalId);
        Assert.Equal(TimeSpan.FromHours(3), weeklyGoal.Time);
        Assert.Equal(10, weeklyGoal.WeeklyHoursTarget);
    }

    private static ActivityEvent WindowEvent(string app, string title, DateTimeOffset timestamp, Guid sessionId) =>
        ActivityEvent.Create(
            EventType.WindowChanged,
            "WindowMonitor",
            EventPayload.FromDictionary(new Dictionary<string, string>
            {
                ["application"] = app,
                ["windowTitle"] = title
            }),
            sessionId: sessionId,
            timestamp: timestamp);

    private static ActivityEvent MonitoringStoppedEvent(DateTimeOffset timestamp, Guid sessionId) =>
        ActivityEvent.Create(
            EventType.MonitoringStopped,
            "MonitoringService",
            EventPayload.FromDictionary(new Dictionary<string, string> { ["sessionId"] = sessionId.ToString() }),
            sessionId: sessionId,
            timestamp: timestamp);

    private static ActivityEvent IdleStartedEvent(DateTimeOffset idleSince, DateTimeOffset timestamp, Guid sessionId) =>
        ActivityEvent.Create(
            EventType.IdleStarted,
            "IdleMonitor",
            EventPayload.FromDictionary(new Dictionary<string, string> { ["idleSince"] = idleSince.ToString("O") }),
            sessionId: sessionId,
            timestamp: timestamp);
}
