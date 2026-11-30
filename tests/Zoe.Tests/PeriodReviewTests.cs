using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Zoe.AI.DependencyInjection;
using Zoe.AI.Interfaces;
using Zoe.Application.Interfaces;
using Zoe.Application.Services.Reflections;
using Zoe.Application.Services.Reviews;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Infrastructure.DependencyInjection;
using Zoe.Infrastructure.Services;

namespace Zoe.Tests;

public class PeriodReviewTests : IAsyncLifetime
{
    private static readonly TimeZoneInfo DstZone = LocalDayTests.CreateDstZone();

    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"zoe-period-{Guid.NewGuid():N}.db");

    public async Task InitializeAsync()
    {
        var clock = CreateClock(new DateOnly(2026, 3, 1), new TimeOnly(9, 0));
        await using var provider = BuildProvider(clock);
        await provider.MigrateZoeDatabaseAsync();
    }

    public Task DisposeAsync()
    {
        TestDatabase.Delete(_databasePath);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task BuildFactsAsync_CoversMonthAndQuarterBoundariesLifeAreasChangesAndMemories()
    {
        var clock = CreateClock(new DateOnly(2026, 3, 1), new TimeOnly(9, 0));
        await using var provider = BuildProvider(clock);

        await using (var seedScope = provider.CreateAsyncScope())
        {
            var goalService = seedScope.ServiceProvider.GetRequiredService<IGoalService>();
            clock.SetUtcNow(At(new DateOnly(2026, 3, 2), 9, 0));
            var workGoal = await goalService.CreateAsync(new Goal
            {
                Name = "Ship Zoe",
                LifeArea = LifeArea.Work,
                WeeklyHoursTarget = 10,
                IsActive = true
            });

            clock.SetUtcNow(At(new DateOnly(2026, 3, 3), 9, 0));
            var healthGoal = await goalService.CreateAsync(new Goal
            {
                Name = "Run 5k",
                LifeArea = LifeArea.Health,
                WeeklyHoursTarget = 3,
                IsActive = true
            });

            clock.SetUtcNow(At(new DateOnly(2026, 3, 20), 10, 0));
            await goalService.ArchiveAsync(healthGoal.Id);

            // Seed spans across Jan (Q1), Feb 28 (outside March), March (inside March & Q1), and Apr 1 (outside both).
            var spanRepo = provider.GetRequiredService<ISpanRepository>();
            await spanRepo.ReplaceDayAsync(new DateOnly(2026, 1, 15),
            [
                MakeSpan(new DateOnly(2026, 1, 15), 9, 0, 12, 0, workGoal.Id) // 3h in Q1, outside March
            ]);
            await spanRepo.ReplaceDayAsync(new DateOnly(2026, 2, 28),
            [
                MakeSpan(new DateOnly(2026, 2, 28), 9, 0, 11, 0, workGoal.Id) // 2h in Q1, outside March
            ]);
            await spanRepo.ReplaceDayAsync(new DateOnly(2026, 3, 5),
            [
                MakeSpan(new DateOnly(2026, 3, 5), 9, 0, 13, 0, workGoal.Id),   // 4h Work
                MakeSpan(new DateOnly(2026, 3, 5), 17, 0, 18, 30, healthGoal.Id) // 1.5h Health
            ]);
            await spanRepo.ReplaceDayAsync(new DateOnly(2026, 3, 18),
            [
                MakeSpan(new DateOnly(2026, 3, 18), 9, 0, 11, 0, workGoal.Id) // 2h Work
            ]);
            await spanRepo.ReplaceDayAsync(new DateOnly(2026, 4, 1),
            [
                MakeSpan(new DateOnly(2026, 4, 1), 9, 0, 14, 0, workGoal.Id) // Excluded from March & Q1
            ]);

            // Seed commitments (kept trend + weekly review one change).
            var commitmentRepo = provider.GetRequiredService<ICommitmentRepository>();
            await commitmentRepo.AddAsync(MakeCommitment(new DateOnly(2026, 3, 3), CommitmentStatus.Kept, CommitmentSource.MorningCheckIn));
            await commitmentRepo.AddAsync(MakeCommitment(new DateOnly(2026, 3, 4), CommitmentStatus.Missed, CommitmentSource.MorningCheckIn));
            await commitmentRepo.AddAsync(MakeCommitment(new DateOnly(2026, 3, 9), CommitmentStatus.Kept, CommitmentSource.Review, "Block 9-11am for deep work", "Worked well"));

            // Seed 12 memories to verify top-10 cap.
            var memoryRepo = provider.GetRequiredService<IMemoryRepository>();
            for (var i = 1; i <= 12; i++)
            {
                await memoryRepo.AddAsync(new Memory
                {
                    Category = "pattern",
                    Statement = $"Memory statement {i}",
                    Confidence = 0.5 + (i * 0.03),
                    CreatedAt = At(new DateOnly(2026, 3, 10), 10, i),
                    LastConfirmedAt = At(new DateOnly(2026, 3, 10), 10, i)
                });
            }
        }

        clock.SetUtcNow(At(new DateOnly(2026, 4, 1), 9, 30));
        await using var scope = provider.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<IPeriodReviewService>();

        // Monthly review for March 2026 (2026-03-01..2026-03-31).
        var marchFacts = await service.BuildFactsAsync(PeriodKind.Monthly, new DateOnly(2026, 3, 15));
        Assert.Equal(new DateOnly(2026, 3, 1), marchFacts.PeriodStart);
        Assert.Equal(new DateOnly(2026, 3, 31), marchFacts.PeriodEnd);
        Assert.Equal(TimeSpan.FromHours(6), Assert.Single(marchFacts.LifeAreas, a => a.LifeArea == LifeArea.Work).Time);
        Assert.Equal(TimeSpan.FromHours(1.5), Assert.Single(marchFacts.LifeAreas, a => a.LifeArea == LifeArea.Health).Time);
        Assert.Contains(marchFacts.GoalChanges, c => c.GoalName == "Ship Zoe" && c.ChangeKind == "created");
        Assert.Contains(marchFacts.GoalChanges, c => c.GoalName == "Run 5k" && c.ChangeKind == "archived");
        var weeklyChange = Assert.Single(marchFacts.WeeklyChanges);
        Assert.Equal("Block 9-11am for deep work", weeklyChange.ChangeText);
        Assert.Equal(CommitmentStatus.Kept, weeklyChange.OutcomeStatus);
        Assert.Equal(10, marchFacts.TopMemories.Count);

        // Quarterly review for Q1 2026 (2026-01-01..2026-03-31): includes Jan 3h + Feb 2h + Mar 6h = 11h Work.
        var q1Facts = await service.BuildFactsAsync(PeriodKind.Quarterly, new DateOnly(2026, 2, 10));
        Assert.Equal(new DateOnly(2026, 1, 1), q1Facts.PeriodStart);
        Assert.Equal(new DateOnly(2026, 3, 31), q1Facts.PeriodEnd);
        Assert.Equal(TimeSpan.FromHours(11), Assert.Single(q1Facts.LifeAreas, a => a.LifeArea == LifeArea.Work).Time);
        Assert.Equal(TimeSpan.FromHours(1.5), Assert.Single(q1Facts.LifeAreas, a => a.LifeArea == LifeArea.Health).Time);
    }

    [Fact]
    public async Task Scheduler_FiresOnFirstOfMonthAndQuarter_CatchesUpForThreeDays_AndRespectsToggles()
    {
        var promptService = new RecordingPromptService();

        // 1) On April 1 at 09:05, both Monthly (for March) and Quarterly (for Q1) fire once.
        var clock = CreateClock(new DateOnly(2026, 4, 1), new TimeOnly(9, 5));
        await using (var provider = BuildProvider(clock, promptService: promptService))
        {
            var scheduler = CreateScheduler(provider, clock);
            await scheduler.RunOnceAsync();
            await scheduler.RunOnceAsync(); // Second tick must not repeat.

            Assert.Contains(promptService.Requests, r => r.Kind == PeriodReviewPrompts.ReadyKind && r.ReferenceId == "monthly:2026-03-01");
            Assert.Contains(promptService.Requests, r => r.Kind == PeriodReviewPrompts.ReadyKind && r.ReferenceId == "quarterly:2026-01-01");
            Assert.Equal(2, promptService.Requests.Count(r => r.Kind == PeriodReviewPrompts.ReadyKind));
        }

        // 2) Catch-up on May 4 (3 days after May 1) still fires Monthly for April; May 5 (4 days after) does not.
        var catchUpDb = Path.Combine(Path.GetTempPath(), $"zoe-period-catchup-{Guid.NewGuid():N}.db");
        try
        {
            var catchUpPrompts = new RecordingPromptService();
            var catchUpClock = CreateClock(new DateOnly(2026, 5, 4), new TimeOnly(10, 0));
            await using (var provider = BuildProvider(catchUpClock, promptService: catchUpPrompts, databasePathOverride: catchUpDb))
            {
                await provider.MigrateZoeDatabaseAsync();
                var scheduler = CreateScheduler(provider, catchUpClock);
                await scheduler.RunOnceAsync();

                var monthlyPrompt = Assert.Single(catchUpPrompts.Requests, r => r.Kind == PeriodReviewPrompts.ReadyKind);
                Assert.Equal("monthly:2026-04-01", monthlyPrompt.ReferenceId);
            }

            // June 5 (4 days after June 1) is past the 3-day catch-up window -> does not fire.
            catchUpPrompts.Requests.Clear();
            catchUpClock.SetUtcNow(At(new DateOnly(2026, 6, 5), 10, 0));
            await using (var provider = BuildProvider(catchUpClock, promptService: catchUpPrompts, databasePathOverride: catchUpDb))
            {
                var scheduler = CreateScheduler(provider, catchUpClock);
                await scheduler.RunOnceAsync();

                Assert.DoesNotContain(catchUpPrompts.Requests, r => r.Kind == PeriodReviewPrompts.ReadyKind);
            }

            // Toggles disabled -> July 1 fires neither Monthly nor Quarterly.
            catchUpPrompts.Requests.Clear();
            catchUpClock.SetUtcNow(At(new DateOnly(2026, 7, 1), 10, 0));
            await using (var provider = BuildProvider(catchUpClock, promptService: catchUpPrompts, databasePathOverride: catchUpDb))
            {
                var settingsRepo = provider.GetRequiredService<ISettingsRepository>();
                await settingsRepo.SaveAsync(new UserSettings
                {
                    MonthlyReviewEnabled = false,
                    QuarterlyReviewEnabled = false
                });

                var scheduler = CreateScheduler(provider, catchUpClock);
                await scheduler.RunOnceAsync();

                Assert.DoesNotContain(catchUpPrompts.Requests, r => r.Kind == PeriodReviewPrompts.ReadyKind);
            }
        }
        finally
        {
            TestDatabase.Delete(catchUpDb);
        }
    }

    [Fact]
    public async Task DraftAsync_FallsBackToUsableFactsReviewWhenOffline()
    {
        var clock = CreateClock(new DateOnly(2026, 4, 1), new TimeOnly(9, 30));
        var fallbackLlm = new FixedLlmClient(new LlmResponse("Offline", null, IsFallback: true));
        await using var provider = BuildProvider(clock, llmClient: fallbackLlm);

        var goalRepo = provider.GetRequiredService<IGoalRepository>();
        var goal = new Goal { Name = "Deep Work", LifeArea = LifeArea.Work, IsActive = true };
        await goalRepo.AddAsync(goal);

        var spanRepo = provider.GetRequiredService<ISpanRepository>();
        await spanRepo.ReplaceDayAsync(new DateOnly(2026, 3, 10),
        [
            MakeSpan(new DateOnly(2026, 3, 10), 9, 0, 12, 0, goal.Id)
        ]);

        await using var scope = provider.CreateAsyncScope();
        var draftService = scope.ServiceProvider.GetRequiredService<IPeriodReviewDraftService>();
        var draft = await draftService.DraftAsync(PeriodKind.Monthly, new DateOnly(2026, 3, 1));

        Assert.True(draft.IsFallback);
        Assert.Equal(PeriodKind.Monthly, draft.Kind);
        Assert.Contains("March 2026", draft.Review);
        Assert.Contains("Work: 3.0h", draft.Review);
        Assert.NotEmpty(draft.Questions);
    }

    [Fact]
    public async Task PromptResponseAndSave_SavesMonthlyAndQuarterlyAnswersWithFirstDayOfPeriod()
    {
        var clock = CreateClock(new DateOnly(2026, 4, 1), new TimeOnly(9, 30));
        var llm = new FixedLlmClient(new LlmResponse(
            """
            {
              "review": "Strong quarter for Work; Health faded after mid-March.",
              "trends": ["Kept rate rose from 50% to 80%"],
              "questions": ["What kept Health on the back burner?"],
              "oneChange": { "text": "Schedule two runs on Monday and Thursday", "why": "Health dropped to zero in week 3." }
            }
            """,
            new LlmUsage("claude-opus-5-5", 200, 100, 0, 0),
            IsFallback: false));

        var windowService = new RecordingWindowService();
        await using var provider = BuildProvider(clock, llmClient: llm, windowService: windowService);

        var dispatcher = provider.GetRequiredService<IPromptDispatcher>();
        await dispatcher.DispatchAsync(new PromptResponse(
            Kind: PeriodReviewPrompts.ReadyKind,
            ReferenceId: "quarterly:2026-01-01",
            ButtonId: PeriodReviewPrompts.OpenButton,
            Text: null,
            AnsweredAt: clock.GetUtcNow()));

        var session = Assert.Single(windowService.Sessions);
        Assert.Equal(ReflectionKind.Quarterly, session.Kind);
        Assert.Equal(new DateOnly(2026, 1, 1), session.LocalDate);
        Assert.False(session.Draft.IsFallback);
        Assert.Contains("Strong quarter for Work", session.Draft.Draft);

        await using var scope = provider.CreateAsyncScope();
        var workflow = scope.ServiceProvider.GetRequiredService<ReflectionSessionWorkflow>();
        var result = await workflow.SaveAnswersAsync(session, [(session.Draft.Questions[0], "Travel disrupted my routine.")]);

        var saved = Assert.Single(result.SavedReflections);
        Assert.Equal(ReflectionKind.Quarterly, saved.Kind);
        Assert.Equal(new DateOnly(2026, 1, 1), saved.LocalDate);
        Assert.Equal("Travel disrupted my routine.", saved.Text);
        Assert.Single(result.ProposedCommitments);

        // Monthly prompt saves with ReflectionKind.Monthly and 2026-03-01.
        await dispatcher.DispatchAsync(new PromptResponse(
            Kind: PeriodReviewPrompts.ReadyKind,
            ReferenceId: "monthly:2026-03-01",
            ButtonId: PeriodReviewPrompts.OpenButton,
            Text: null,
            AnsweredAt: clock.GetUtcNow()));

        Assert.Equal(2, windowService.Sessions.Count);
        var monthlySession = windowService.Sessions[1];
        Assert.Equal(ReflectionKind.Monthly, monthlySession.Kind);
        Assert.Equal(new DateOnly(2026, 3, 1), monthlySession.LocalDate);

        var monthlyResult = await workflow.SaveAnswersAsync(monthlySession, [(monthlySession.Draft.Questions[0], "Great momentum in week 2.")]);
        var monthlySaved = Assert.Single(monthlyResult.SavedReflections);
        Assert.Equal(ReflectionKind.Monthly, monthlySaved.Kind);
        Assert.Equal(new DateOnly(2026, 3, 1), monthlySaved.LocalDate);
    }

    private static DateTimeOffset At(DateOnly date, int hour, int minute) =>
        LocalDay.At(date, new TimeOnly(hour, minute), DstZone);

    private static FakeTimeProvider CreateClock(DateOnly date, TimeOnly time)
    {
        var clock = new FakeTimeProvider(LocalDay.At(date, time, DstZone));
        clock.SetLocalTimeZone(DstZone);
        return clock;
    }

    private static CheckInSchedulerService CreateScheduler(ServiceProvider provider, TimeProvider clock) =>
        new(
            provider.GetRequiredService<IServiceScopeFactory>(),
            clock,
            NullLogger<CheckInSchedulerService>.Instance);

    private ServiceProvider BuildProvider(
        TimeProvider clock,
        ILlmClient? llmClient = null,
        IPromptService? promptService = null,
        IReflectionWindowService? windowService = null,
        string? databasePathOverride = null)
    {
        var dbPath = databasePathOverride ?? _databasePath;
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:ZoeDatabase"] = $"Data Source={dbPath}"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(clock);
        services.AddZoeInfrastructure(config);
        services.AddZoeAi();

        if (llmClient is not null)
        {
            services.AddSingleton(llmClient);
        }

        if (promptService is not null)
        {
            services.AddSingleton(promptService);
        }

        if (windowService is not null)
        {
            services.AddSingleton(windowService);
        }

        return services.BuildServiceProvider();
    }

    private static ActivitySpan MakeSpan(DateOnly date, int startHour, int startMinute, int endHour, int endMinute, Guid goalId) =>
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

    private static Commitment MakeCommitment(
        DateOnly date,
        CommitmentStatus status,
        CommitmentSource source,
        string text = "Daily task",
        string? outcomeReason = null) =>
        new()
        {
            Text = text,
            LocalDate = date,
            DueAt = At(date, 18, 0),
            Source = source,
            Status = status,
            OutcomeReason = outcomeReason,
            CreatedAt = At(date, 9, 0)
        };

    private sealed class RecordingPromptService : IPromptService
    {
        public List<PromptRequest> Requests { get; } = [];

        public Task ShowAsync(PromptRequest request, CancellationToken ct = default)
        {
            Requests.Add(request);
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingWindowService : IReflectionWindowService
    {
        public List<ReflectionSession> Sessions { get; } = [];

        public Task ShowAsync(ReflectionSession session, CancellationToken ct = default)
        {
            Sessions.Add(session);
            return Task.CompletedTask;
        }
    }

    private sealed class FixedLlmClient(LlmResponse response) : ILlmClient
    {
        public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct = default) =>
            Task.FromResult(response);
    }
}
