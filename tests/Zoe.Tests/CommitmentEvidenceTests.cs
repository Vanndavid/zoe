using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Zoe.Application.Interfaces;
using Zoe.Application.Services;
using Zoe.Application.Services.CheckIns;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Infrastructure.DependencyInjection;

namespace Zoe.Tests;

public class CommitmentEvidenceTests
{
    private static readonly TimeZoneInfo Zone = LocalDayTests.CreateDstZone();
    private static readonly DateOnly Monday = new(2026, 6, 15);
    private static readonly DateOnly Tuesday = new(2026, 6, 16);
    private static readonly DateOnly Wednesday = new(2026, 6, 17);

    private readonly FakeTimeProvider _clock = new();
    private readonly InMemoryCommitmentRepository _commitments = new();
    private readonly InMemoryGoalRepository _goals = new();
    private readonly FakeSpanService _spanService = new();
    private readonly RecordingPromptService _prompts = new();
    private readonly RecordingTodayViewNavigator _navigator = new();
    private readonly CommitmentService _commitmentService;
    private readonly CommitmentEvidenceService _evidenceService;

    private readonly UserSettings _settings = new()
    {
        CheckInDays = CheckInDays.Weekdays,
        MorningCheckInTime = new TimeOnly(8, 30),
        EveningCheckInTime = new TimeOnly(18, 0)
    };

    public CommitmentEvidenceTests()
    {
        _clock.SetLocalTimeZone(Zone);
        SetNow(Tuesday, new TimeOnly(8, 30));
        _commitmentService = new CommitmentService(_commitments, new CapturingEventBus(), _clock);
        _evidenceService = new CommitmentEvidenceService(_spanService, _clock);
    }

    // ---- CommitmentEvidenceService ------------------------------------------------------------

    [Fact]
    public async Task GetAsync_WhenCommitmentHasNoGoal_ReturnsNull()
    {
        var goal = await AddGoalAsync("Deep Work");
        _spanService.Add(ActiveSpan(Tuesday, new TimeOnly(9, 0), new TimeOnly(11, 0), goal.Id));

        var commitment = await _commitmentService.CreateAsync(
            "Go to the gym",
            Tuesday,
            DueAt(Tuesday, new TimeOnly(18, 0)),
            CommitmentSource.MorningCheckIn);

        var evidence = await _evidenceService.GetAsync(commitment);

        Assert.Null(evidence);
        Assert.Empty(_spanService.RequestedDates);
    }

    [Fact]
    public async Task GetAsync_CountsOnlyMatchingGoalActiveSpans()
    {
        SetNow(Tuesday, new TimeOnly(18, 0));
        var targetGoal = await AddGoalAsync("Writing");
        var otherGoal = await AddGoalAsync("Admin");

        _spanService.Add(ActiveSpan(Tuesday, new TimeOnly(9, 0), new TimeOnly(10, 0), targetGoal.Id));
        _spanService.Add(ActiveSpan(Tuesday, new TimeOnly(10, 0), new TimeOnly(11, 0), otherGoal.Id));
        _spanService.Add(ActiveSpan(Tuesday, new TimeOnly(11, 0), new TimeOnly(12, 0), goalId: null));
        _spanService.Add(IdleSpan(Tuesday, new TimeOnly(12, 0), new TimeOnly(13, 0), targetGoal.Id));
        _spanService.Add(ActiveSpan(Tuesday, new TimeOnly(14, 0), new TimeOnly(14, 50), targetGoal.Id));

        var commitment = await _commitmentService.CreateAsync(
            "Draft chapter",
            Tuesday,
            DueAt(Tuesday, new TimeOnly(18, 0)),
            CommitmentSource.MorningCheckIn,
            goalId: targetGoal.Id,
            targetMinutes: 120);

        var evidence = await _evidenceService.GetAsync(commitment);

        Assert.NotNull(evidence);
        Assert.Equal(TimeSpan.FromMinutes(110), evidence.Observed);
        Assert.Equal(120, evidence.TargetMinutes);
        Assert.Equal(2, evidence.Spans.Count);
        Assert.All(evidence.Spans, span =>
        {
            Assert.Equal(SpanKind.Active, span.Kind);
            Assert.Equal(targetGoal.Id, span.GoalId);
        });
    }

    [Fact]
    public async Task GetAsync_CountsOnlyCommitmentsLocalDate()
    {
        SetNow(Tuesday, new TimeOnly(18, 0));
        var goal = await AddGoalAsync("Writing");
        _spanService.Add(ActiveSpan(Monday, new TimeOnly(10, 0), new TimeOnly(12, 0), goal.Id));
        _spanService.Add(ActiveSpan(Tuesday, new TimeOnly(10, 0), new TimeOnly(10, 45), goal.Id));
        _spanService.Add(ActiveSpan(Wednesday, new TimeOnly(10, 0), new TimeOnly(12, 0), goal.Id));

        // Even if an ISpanService returned extra spans from another date, CommitmentEvidenceService
        // still filters to commitment.LocalDate.
        _spanService.IncludeOtherDatesInResponse = true;

        var commitment = await _commitmentService.CreateAsync(
            "Draft chapter",
            Tuesday,
            DueAt(Tuesday, new TimeOnly(18, 0)),
            CommitmentSource.MorningCheckIn,
            goalId: goal.Id);

        var evidence = await _evidenceService.GetAsync(commitment);

        Assert.NotNull(evidence);
        Assert.Equal([Tuesday], _spanService.RequestedDates);
        Assert.Equal(TimeSpan.FromMinutes(45), evidence.Observed);
        var span = Assert.Single(evidence.Spans);
        Assert.Equal(Tuesday, span.LocalDate);
    }

    [Fact]
    public async Task GetAsync_StopsAtNowWhenNowIsBeforeDueAt_AndClipsStraddlingSpan()
    {
        var goal = await AddGoalAsync("Deep Work");
        SetNow(Tuesday, new TimeOnly(15, 0));

        _spanService.Add(ActiveSpan(Tuesday, new TimeOnly(10, 0), new TimeOnly(11, 0), goal.Id));
        _spanService.Add(ActiveSpan(Tuesday, new TimeOnly(14, 30), new TimeOnly(16, 0), goal.Id));
        _spanService.Add(ActiveSpan(Tuesday, new TimeOnly(15, 30), new TimeOnly(16, 30), goal.Id));

        var commitment = await _commitmentService.CreateAsync(
            "Ship feature",
            Tuesday,
            DueAt(Tuesday, new TimeOnly(18, 0)),
            CommitmentSource.MorningCheckIn,
            goalId: goal.Id,
            targetMinutes: 120);

        var evidence = await _evidenceService.GetAsync(commitment);

        Assert.NotNull(evidence);
        Assert.Equal(TimeSpan.FromMinutes(90), evidence.Observed);
        Assert.Equal(2, evidence.Spans.Count);
        Assert.Equal(At(Tuesday, new TimeOnly(15, 0)), evidence.Spans[1].End);
        Assert.Equal(evidence.Observed, evidence.Spans.Aggregate(TimeSpan.Zero, (sum, s) => sum + s.Duration));
    }

    [Fact]
    public async Task GetAsync_StopsAtDueAtWhenDueAtIsBeforeNow_AndClipsStraddlingSpan()
    {
        var goal = await AddGoalAsync("Deep Work");
        SetNow(Tuesday, new TimeOnly(20, 0));

        var dueAt = DueAt(Tuesday, new TimeOnly(18, 0));
        _spanService.Add(ActiveSpan(Tuesday, new TimeOnly(16, 0), new TimeOnly(17, 0), goal.Id));
        _spanService.Add(ActiveSpan(Tuesday, new TimeOnly(17, 10), new TimeOnly(18, 40), goal.Id));
        _spanService.Add(ActiveSpan(Tuesday, new TimeOnly(18, 30), new TimeOnly(19, 30), goal.Id));

        var commitment = await _commitmentService.CreateAsync(
            "Ship feature",
            Tuesday,
            dueAt,
            CommitmentSource.MorningCheckIn,
            goalId: goal.Id,
            targetMinutes: 120);

        var evidence = await _evidenceService.GetAsync(commitment);

        Assert.NotNull(evidence);
        Assert.Equal(TimeSpan.FromMinutes(110), evidence.Observed);
        Assert.Equal(2, evidence.Spans.Count);
        Assert.Equal(dueAt, evidence.Spans[1].End);
        Assert.Equal(evidence.Observed, evidence.Spans.Aggregate(TimeSpan.Zero, (sum, s) => sum + s.Duration));
    }

    [Fact]
    public async Task GetAsync_WhenGoalHasNoObservedTime_ReturnsZeroEvidence()
    {
        var goal = await AddGoalAsync("Writing");
        var commitment = await _commitmentService.CreateAsync(
            "Draft chapter",
            Tuesday,
            DueAt(Tuesday, new TimeOnly(18, 0)),
            CommitmentSource.MorningCheckIn,
            goalId: goal.Id,
            targetMinutes: 60);

        var evidence = await _evidenceService.GetAsync(commitment);

        Assert.NotNull(evidence);
        Assert.Equal(TimeSpan.Zero, evidence.Observed);
        Assert.Equal(60, evidence.TargetMinutes);
        Assert.Empty(evidence.Spans);
    }

    [Theory]
    [InlineData(0, "0m")]
    [InlineData(30, "<1m")]
    [InlineData(45 * 60, "45m")]
    [InlineData(60 * 60, "1h")]
    [InlineData(110 * 60, "1h 50m")]
    [InlineData(120 * 60, "2h")]
    public void FormatDuration_FormatsCleanly(int seconds, string expected)
    {
        Assert.Equal(expected, CommitmentEvidenceService.FormatDuration(TimeSpan.FromSeconds(seconds)));
    }

    // ---- EveningCheckInHandler ----------------------------------------------------------------

    [Fact]
    public async Task Evening_GoalLinkedCommitmentWithTarget_IncludesEvidenceLineAndWrongButton()
    {
        SetNow(Tuesday, new TimeOnly(18, 0));
        var goal = await AddGoalAsync("Writing");
        _spanService.Add(ActiveSpan(Tuesday, new TimeOnly(9, 0), new TimeOnly(10, 50), goal.Id));

        await _commitmentService.CreateAsync(
            "Write section 3",
            Tuesday,
            DueAt(Tuesday, new TimeOnly(18, 0)),
            CommitmentSource.MorningCheckIn,
            goalId: goal.Id,
            targetMinutes: 120);

        await EveningHandler().RunAsync(Tuesday);

        var prompt = Assert.Single(_prompts.Shown);
        Assert.Equal("checkin.evening", prompt.Kind);
        Assert.Equal(
            [
                "Write section 3",
                "Zoe saw 1h 50m on Writing today (target 2h).",
                "Did you do it?"
            ],
            prompt.BodyLines);
        Assert.Equal(
            [
                new PromptButton("kept", "Yes"),
                new PromptButton("partial", "Partly"),
                new PromptButton("missed", "No"),
                new PromptButton("moved", "Move it"),
                new PromptButton("wrong", "That's wrong")
            ],
            prompt.Buttons);
    }

    [Fact]
    public async Task Evening_GoalLinkedCommitmentWithoutTarget_OmitsTargetAndIncludesWrongButton()
    {
        SetNow(Tuesday, new TimeOnly(18, 0));
        var goal = await AddGoalAsync("Study");
        _spanService.Add(ActiveSpan(Tuesday, new TimeOnly(13, 0), new TimeOnly(13, 45), goal.Id));

        await _commitmentService.CreateAsync(
            "Review notes",
            Tuesday,
            DueAt(Tuesday, new TimeOnly(18, 0)),
            CommitmentSource.MorningCheckIn,
            goalId: goal.Id);

        await EveningHandler().RunAsync(Tuesday);

        var prompt = Assert.Single(_prompts.Shown);
        Assert.Equal(
            [
                "Review notes",
                "Zoe saw 45m on Study today.",
                "Did you do it?"
            ],
            prompt.BodyLines);
        Assert.Equal(5, prompt.Buttons.Count);
        Assert.Equal(new PromptButton("wrong", "That's wrong"), prompt.Buttons[^1]);
    }

    [Fact]
    public async Task Evening_CommitmentWithoutGoal_HasPlainQuestionAndFourButtons()
    {
        await _commitmentService.CreateAsync(
            "Walk 30 minutes",
            Tuesday,
            DueAt(Tuesday, new TimeOnly(18, 0)),
            CommitmentSource.MorningCheckIn);

        await EveningHandler().RunAsync(Tuesday);

        var prompt = Assert.Single(_prompts.Shown);
        Assert.Equal(["Walk 30 minutes", "Did you do it?"], prompt.BodyLines);
        Assert.Equal(
            [
                new PromptButton("kept", "Yes"),
                new PromptButton("partial", "Partly"),
                new PromptButton("missed", "No"),
                new PromptButton("moved", "Move it")
            ],
            prompt.Buttons);
    }

    // ---- EveningCheckInResponseHandler --------------------------------------------------------

    [Fact]
    public async Task EveningAnswer_WrongButton_LeavesCommitmentOpenAndOpensTodayViewForCommitmentDate()
    {
        var goal = await AddGoalAsync("Writing");
        var commitment = await _commitmentService.CreateAsync(
            "Write section 3",
            Tuesday,
            DueAt(Tuesday, new TimeOnly(18, 0)),
            CommitmentSource.MorningCheckIn,
            goalId: goal.Id,
            targetMinutes: 120);

        // Even when answered the next morning, it opens the commitment's LocalDate (Tuesday).
        SetNow(Wednesday, new TimeOnly(9, 0));

        await EveningResponder().HandleAsync(new PromptResponse(
            CheckInPrompts.EveningKind,
            commitment.Id.ToString(),
            CheckInPrompts.WrongButton,
            Text: "I was writing in another editor",
            AnsweredAt: _clock.GetUtcNow()));

        var stored = await _commitments.GetByIdAsync(commitment.Id);
        Assert.NotNull(stored);
        Assert.Equal(CommitmentStatus.Open, stored.Status);
        Assert.Null(stored.OutcomeAt);
        Assert.Null(stored.OutcomeReason);
        Assert.Null(stored.RenegotiatedToId);
        Assert.Single(await _commitments.GetRangeAsync(Monday, Wednesday));
        Assert.Equal([Tuesday], _navigator.OpenedDates);
    }

    [Fact]
    public async Task EveningAnswer_WrongButtonOnResolvedCommitment_IsIgnored()
    {
        var goal = await AddGoalAsync("Writing");
        var commitment = await _commitmentService.CreateAsync(
            "Write section 3",
            Tuesday,
            DueAt(Tuesday, new TimeOnly(18, 0)),
            CommitmentSource.MorningCheckIn,
            goalId: goal.Id);
        await _commitmentService.RecordOutcomeAsync(commitment.Id, CommitmentStatus.Kept);

        await EveningResponder().HandleAsync(new PromptResponse(
            CheckInPrompts.EveningKind,
            commitment.Id.ToString(),
            CheckInPrompts.WrongButton,
            Text: null,
            AnsweredAt: _clock.GetUtcNow()));

        var stored = await _commitments.GetByIdAsync(commitment.Id);
        Assert.Equal(CommitmentStatus.Kept, stored!.Status);
        Assert.Empty(_navigator.OpenedDates);
    }

    // ---- DI Wiring ----------------------------------------------------------------------------

    [Fact]
    public async Task AddZoeInfrastructure_WiresEvidenceServiceAndTodayViewNavigator()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"zoe-evidence-wiring-{Guid.NewGuid():N}.db");
        try
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:ZoeDatabase"] = $"Data Source={databasePath}"
                })
                .Build();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<TimeProvider>(_clock);
            services.AddZoeInfrastructure(configuration);
            services.AddSingleton<IPromptService>(_prompts);
            services.AddSingleton<ITodayViewNavigator>(_navigator);
            await using var provider = services.BuildServiceProvider();
            await provider.MigrateZoeDatabaseAsync();

            var goal = new Goal { Name = "Writing", IsActive = true, CreatedAt = _clock.GetUtcNow() };
            await provider.GetRequiredService<IGoalRepository>().AddAsync(goal);

            Guid commitmentId;
            using (var scope = provider.CreateScope())
            {
                Assert.NotNull(scope.ServiceProvider.GetRequiredService<ICommitmentEvidenceService>());
                Assert.Same(_navigator, scope.ServiceProvider.GetRequiredService<ITodayViewNavigator>());

                var commitmentService = scope.ServiceProvider.GetRequiredService<ICommitmentService>();
                var commitment = await commitmentService.CreateAsync(
                    "Draft chapter",
                    Tuesday,
                    DueAt(Tuesday, new TimeOnly(18, 0)),
                    CommitmentSource.MorningCheckIn,
                    goalId: goal.Id,
                    targetMinutes: 60);
                commitmentId = commitment.Id;

                var eveningHandler = scope.ServiceProvider
                    .GetServices<ICheckInHandler>()
                    .Single(h => h.Kind == CheckInKind.Evening);
                await eveningHandler.RunAsync(Tuesday);
            }

            var prompt = Assert.Single(_prompts.Shown);
            Assert.Equal("Zoe saw 0m on Writing today (target 1h).", prompt.BodyLines[1]);
            Assert.Contains(prompt.Buttons, b => b.Id == CheckInPrompts.WrongButton);

            var dispatcher = provider.GetRequiredService<IPromptDispatcher>();
            await dispatcher.DispatchAsync(new PromptResponse(
                CheckInPrompts.EveningKind,
                commitmentId.ToString(),
                CheckInPrompts.WrongButton,
                null,
                _clock.GetUtcNow()));

            var stored = await provider.GetRequiredService<ICommitmentRepository>().GetByIdAsync(commitmentId);
            Assert.Equal(CommitmentStatus.Open, stored!.Status);
            Assert.Equal([Tuesday], _navigator.OpenedDates);
        }
        finally
        {
            TestDatabase.Delete(databasePath);
        }
    }

    // ---- Helpers ------------------------------------------------------------------------------

    private void SetNow(DateOnly date, TimeOnly time) => _clock.SetUtcNow(At(date, time));

    private static DateTimeOffset At(DateOnly date, TimeOnly time) => LocalDay.At(date, time, Zone);

    private static DateTimeOffset DueAt(DateOnly date, TimeOnly time) => LocalDay.At(date, time, Zone);

    private async Task<Goal> AddGoalAsync(string name)
    {
        var goal = new Goal { Name = name, IsActive = true, CreatedAt = _clock.GetUtcNow() };
        await _goals.AddAsync(goal);
        return goal;
    }

    private static ActivitySpan ActiveSpan(DateOnly date, TimeOnly start, TimeOnly end, Guid? goalId) =>
        new()
        {
            LocalDate = date,
            Start = At(date, start),
            End = At(date, end),
            Kind = SpanKind.Active,
            Application = "code",
            Category = "Work",
            GoalId = goalId
        };

    private static ActivitySpan IdleSpan(DateOnly date, TimeOnly start, TimeOnly end, Guid? goalId) =>
        new()
        {
            LocalDate = date,
            Start = At(date, start),
            End = At(date, end),
            Kind = SpanKind.Idle,
            GoalId = goalId
        };

    private EveningCheckInHandler EveningHandler() =>
        new(_commitments, _prompts, _evidenceService, _goals);

    private EveningCheckInResponseHandler EveningResponder() =>
        new(
            _commitmentService,
            _commitments,
            new FixedSettingsRepository(_settings),
            _clock,
            NullLogger<EveningCheckInResponseHandler>.Instance,
            _navigator);

    private sealed class FakeSpanService : ISpanService
    {
        private readonly List<ActivitySpan> _spans = [];

        public bool IncludeOtherDatesInResponse { get; set; }

        public List<DateOnly> RequestedDates { get; } = [];

        public void Add(ActivitySpan span) => _spans.Add(span);

        public Task<IReadOnlyList<ActivitySpan>> GetSpansAsync(DateOnly localDate, CancellationToken ct = default)
        {
            RequestedDates.Add(localDate);
            IReadOnlyList<ActivitySpan> result = IncludeOtherDatesInResponse
                ? _spans.ToList()
                : _spans.Where(span => span.LocalDate == localDate).ToList();
            return Task.FromResult(result);
        }

        public Task<IReadOnlyList<ActivitySpan>> GetSpansAsync(DateOnly from, DateOnly to, CancellationToken ct = default)
        {
            IReadOnlyList<ActivitySpan> result = _spans
                .Where(span => span.LocalDate >= from && span.LocalDate <= to)
                .ToList();
            return Task.FromResult(result);
        }

        public Task RebuildAsync(DateOnly from, DateOnly to, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class InMemoryGoalRepository : IGoalRepository
    {
        private readonly List<Goal> _goals = [];

        public Task<IReadOnlyList<Goal>> GetAllAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Goal>>(_goals.ToList());

        public Task<Goal?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(_goals.FirstOrDefault(goal => goal.Id == id));

        public Task AddAsync(Goal goal, CancellationToken cancellationToken = default)
        {
            _goals.Add(goal);
            return Task.CompletedTask;
        }

        public Task UpdateAsync(Goal goal, CancellationToken cancellationToken = default)
        {
            var index = _goals.FindIndex(existing => existing.Id == goal.Id);
            if (index >= 0)
            {
                _goals[index] = goal;
            }

            return Task.CompletedTask;
        }

        public Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
        {
            _goals.RemoveAll(goal => goal.Id == id);
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingTodayViewNavigator : ITodayViewNavigator
    {
        public List<DateOnly> OpenedDates { get; } = [];

        public void OpenTodayView(DateOnly localDate) => OpenedDates.Add(localDate);
    }
}
