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
using Zoe.Application.Services.CheckIns;
using Zoe.Application.Services.Reflections;
using Zoe.Application.Services.Reviews;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Domain.ValueObjects;
using Zoe.Infrastructure.DependencyInjection;
using Zoe.Infrastructure.Services;
using ActivityEvent = Zoe.Domain.Entities.ActivityEvent;

namespace Zoe.Tests;

public class WeeklyReviewTests : IAsyncLifetime
{
    private static readonly TimeZoneInfo DstZone = LocalDayTests.CreateDstZone();

    // Mon 2026-06-15 through Sun 2026-06-21 (in DST, UTC-4).
    private static readonly DateOnly PreviousSunday = new(2026, 6, 14);
    private static readonly DateOnly Monday = new(2026, 6, 15);
    private static readonly DateOnly Tuesday = new(2026, 6, 16);
    private static readonly DateOnly Wednesday = new(2026, 6, 17);
    private static readonly DateOnly Thursday = new(2026, 6, 18);
    private static readonly DateOnly Friday = new(2026, 6, 19);
    private static readonly DateOnly Saturday = new(2026, 6, 20);
    private static readonly DateOnly Sunday = new(2026, 6, 21);
    private static readonly DateOnly NextMonday = new(2026, 6, 22);
    private static readonly DateOnly NextFriday = new(2026, 6, 26);
    private static readonly DateOnly NextSunday = new(2026, 6, 28);

    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"zoe-weekly-{Guid.NewGuid():N}.db");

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

    // ---- AC 1: Facts (counts, patterns, week boundaries, registered sections) ----------------

    [Fact]
    public async Task BuildFactsAsync_CollectsCountsPatternsWeekBoundariesBestDayReasonsAndSections()
    {
        var clock = CreateClock(Sunday, new TimeOnly(17, 0));
        var extraSections = new IWeeklyReviewSection[]
        {
            new FakeSection("Goal health", "Ship Zoe is below target for two weeks."),
            new FakeSection("Empty section", null),
            new FakeSection("Whitespace section", "   "),
            new ThrowingSection("Broken plugin"),
            new FakeSection("Nudges", "3 nudges sent; 2 acted on.")
        };

        await using var provider = BuildProvider(clock, sections: extraSections);

        var goalRepo = provider.GetRequiredService<IGoalRepository>();
        var shipGoal = new Goal
        {
            Name = "Ship Zoe",
            Why = "Build a calm daily companion",
            WeeklyHoursTarget = 10,
            IsActive = true,
            Priority = 1,
            CreatedAt = At(PreviousSunday, 8, 0)
        };
        var readGoal = new Goal
        {
            Name = "Read",
            Why = "Stay sharp",
            WeeklyHoursTarget = 3,
            IsActive = true,
            Priority = 2,
            CreatedAt = At(PreviousSunday, 8, 5)
        };
        await goalRepo.AddAsync(shipGoal);
        await goalRepo.AddAsync(readGoal);

        // Tracked spans inside the week plus out-of-week spans that must be excluded.
        var spanRepo = provider.GetRequiredService<ISpanRepository>();
        await spanRepo.ReplaceDayAsync(PreviousSunday,
        [
            MakeSpan(PreviousSunday, 10, 0, 14, 0, shipGoal.Id) // Excluded: previous week
        ]);
        await spanRepo.ReplaceDayAsync(Monday,
        [
            MakeSpan(Monday, 9, 0, 11, 0, shipGoal.Id) // 2h
        ]);
        await spanRepo.ReplaceDayAsync(Wednesday,
        [
            MakeSpan(Wednesday, 9, 0, 12, 30, shipGoal.Id), // 3.5h
            MakeSpan(Wednesday, 14, 0, 15, 0, readGoal.Id)   // 1h
        ]);
        await spanRepo.ReplaceDayAsync(NextMonday,
        [
            MakeSpan(NextMonday, 9, 0, 13, 0, shipGoal.Id) // Excluded: next week
        ]);

        // Commitments across boundaries and outcomes.
        var commitmentRepo = provider.GetRequiredService<ICommitmentRepository>();
        await commitmentRepo.AddAsync(MakeCommitment(PreviousSunday, 18, 0, CommitmentStatus.Missed, shipGoal.Id, "Previous week miss"));
        await commitmentRepo.AddAsync(MakeCommitment(NextMonday, 18, 0, CommitmentStatus.Missed, shipGoal.Id, "Next week miss"));

        // Monday: 1 Kept
        await commitmentRepo.AddAsync(MakeCommitment(Monday, 18, 0, CommitmentStatus.Kept, shipGoal.Id, "Finished cleanly"));
        // Tuesday: 2 Missed (one before 12:00 on shipGoal, one 12:00-17:00 on readGoal) + 1 Renegotiated
        await commitmentRepo.AddAsync(MakeCommitment(Tuesday, 10, 30, CommitmentStatus.Missed, shipGoal.Id, "Morning outage", createdMinute: 1));
        await commitmentRepo.AddAsync(MakeCommitment(Tuesday, 15, 0, CommitmentStatus.Missed, readGoal.Id, "Back-to-back calls", createdMinute: 2));
        await commitmentRepo.AddAsync(MakeCommitment(Tuesday, 18, 0, CommitmentStatus.Renegotiated, shipGoal.Id, "Moved to Wed", createdMinute: 3));
        // Wednesday: 2 Kept (best day: highest kept points + highest goal time)
        await commitmentRepo.AddAsync(MakeCommitment(Wednesday, 18, 0, CommitmentStatus.Kept, shipGoal.Id, "Deep focus block", createdMinute: 1));
        await commitmentRepo.AddAsync(MakeCommitment(Wednesday, 19, 0, CommitmentStatus.Kept, readGoal.Id, createdMinute: 2));
        // Thursday: 1 Partial + 1 Missed (after 17:00 on shipGoal)
        await commitmentRepo.AddAsync(MakeCommitment(Thursday, 18, 0, CommitmentStatus.Partial, shipGoal.Id, "Half done", createdMinute: 1));
        await commitmentRepo.AddAsync(MakeCommitment(Thursday, 19, 30, CommitmentStatus.Missed, shipGoal.Id, "Ran out of steam", createdMinute: 2));
        // Friday: 1 NoAnswer (must NOT count as a miss!)
        await commitmentRepo.AddAsync(MakeCommitment(Friday, 18, 0, CommitmentStatus.NoAnswer, shipGoal.Id));

        // Seed check-in events so Mon/Tue/Wed/Thu are Answered and Friday is Silent.
        var eventBus = provider.GetRequiredService<IEventBus>();
        foreach (var day in new[] { Monday, Tuesday, Wednesday, Thursday })
        {
            await eventBus.PublishAsync(PromptShownEvent(CheckInPrompts.MorningKind, day, At(day, 9, 0)));
            await eventBus.PublishAsync(PromptAnsweredEvent(CheckInPrompts.MorningKind, day, At(day, 9, 5)));
        }
        await eventBus.PublishAsync(PromptShownEvent(CheckInPrompts.MorningKind, Friday, At(Friday, 9, 0)));

        // Pass Sunday (non-Monday) to verify normalization to Monday.
        await using var scope = provider.CreateAsyncScope();
        var reviewService = scope.ServiceProvider.GetRequiredService<IWeeklyReviewService>();
        var facts = await reviewService.BuildFactsAsync(Sunday);

        Assert.Equal(Monday, facts.WeekStart);

        // Goal progress strictly within [Monday, Sunday].
        var shipProgress = Assert.Single(facts.Goals, g => g.GoalId == shipGoal.Id);
        Assert.Equal(TimeSpan.FromHours(5.5), shipProgress.Time);
        Assert.Equal(10, shipProgress.WeeklyHoursTarget);

        var readProgress = Assert.Single(facts.Goals, g => g.GoalId == readGoal.Id);
        Assert.Equal(TimeSpan.FromHours(1), readProgress.Time);
        Assert.Equal(3, readProgress.WeeklyHoursTarget);

        // Commitment outcome counts.
        Assert.Equal(3, facts.Outcomes[CommitmentStatus.Kept]);
        Assert.Equal(1, facts.Outcomes[CommitmentStatus.Partial]);
        Assert.Equal(3, facts.Outcomes[CommitmentStatus.Missed]);
        Assert.Equal(1, facts.Outcomes[CommitmentStatus.Renegotiated]);
        Assert.Equal(1, facts.Outcomes[CommitmentStatus.NoAnswer]);

        // Kept rate: (3 + 0.5 * 1) / (3 + 1 + 3) = 3.5 / 7 = 0.5
        Assert.Equal(7, facts.KeptRate.Resolved);
        Assert.Equal(3, facts.KeptRate.Kept);
        Assert.Equal(1, facts.KeptRate.Partial);
        Assert.Equal(0.5d, facts.KeptRate.Rate, precision: 5);

        // Streak & silent days: Mon-Thu answered (4 days), Fri silent -> 4 days, AtRisk = true, SilentDays = 1.
        Assert.Equal(4, facts.Streak.Days);
        Assert.True(facts.Streak.AtRisk);
        Assert.Equal(1, facts.SilentDays);

        // Best day is Wednesday.
        Assert.Equal(Wednesday, facts.BestDay);

        // Miss patterns (only CommitmentStatus.Missed; NoAnswer & Renegotiated excluded).
        Assert.Equal(2, facts.MissesByWeekday[DayOfWeek.Tuesday]);
        Assert.Equal(1, facts.MissesByWeekday[DayOfWeek.Thursday]);
        Assert.Equal(2, facts.MissesByWeekday.Count);

        Assert.Equal(1, facts.MissesByTimeOfDay[WeeklyReviewService.MorningBucket]);
        Assert.Equal(1, facts.MissesByTimeOfDay[WeeklyReviewService.AfternoonBucket]);
        Assert.Equal(1, facts.MissesByTimeOfDay[WeeklyReviewService.EveningBucket]);

        Assert.Equal(2, facts.MissesByGoal[shipGoal.Id]);
        Assert.Equal(1, facts.MissesByGoal[readGoal.Id]);

        // Reasons collected in chronological order (out-of-week reasons excluded).
        Assert.Equal(
            ["Finished cleanly", "Morning outage", "Back-to-back calls", "Moved to Wed", "Deep focus block", "Half done", "Ran out of steam"],
            facts.Reasons);

        // Registered sections (null/whitespace/throwing sections omitted).
        Assert.Equal(
            [
                ("Goal health", "Ship Zoe is below target for two weeks."),
                ("Nudges", "3 nudges sent; 2 acted on.")
            ],
            facts.Sections);
    }

    [Fact]
    public async Task BuildFactsAsync_CapsReasonsAtTenAndHandlesEmptyWeek()
    {
        var clock = CreateClock(Sunday, new TimeOnly(17, 0));
        await using var provider = BuildProvider(clock);

        // Empty week first.
        await using (var scope = provider.CreateAsyncScope())
        {
            var reviewService = scope.ServiceProvider.GetRequiredService<IWeeklyReviewService>();
            var emptyFacts = await reviewService.BuildFactsAsync(Monday);

            Assert.Equal(Monday, emptyFacts.WeekStart);
            Assert.Null(emptyFacts.BestDay);
            Assert.Empty(emptyFacts.MissesByWeekday);
            Assert.Empty(emptyFacts.MissesByTimeOfDay);
            Assert.Empty(emptyFacts.MissesByGoal);
            Assert.Empty(emptyFacts.Reasons);
            Assert.Empty(emptyFacts.Sections);
            Assert.Equal(0, emptyFacts.Outcomes[CommitmentStatus.Kept]);
            Assert.Equal(0, emptyFacts.Outcomes[CommitmentStatus.Missed]);
        }

        // Seed 12 commitments with reasons across Monday-Sunday in chronological order -> capped at 10.
        var commitmentRepo = provider.GetRequiredService<ICommitmentRepository>();
        for (var i = 1; i <= 12; i++)
        {
            var date = Monday.AddDays((i - 1) / 2); // 2 per day from Mon..Sat
            await commitmentRepo.AddAsync(new Commitment
            {
                Text = $"Task {i}",
                LocalDate = date,
                DueAt = At(date, 18, 0),
                Source = CommitmentSource.MorningCheckIn,
                Status = CommitmentStatus.Missed,
                CreatedAt = At(date, 8, i),
                OutcomeReason = $"Reason {i:D2}"
            });
        }

        await using var secondScope = provider.CreateAsyncScope();
        var secondService = secondScope.ServiceProvider.GetRequiredService<IWeeklyReviewService>();
        var facts = await secondService.BuildFactsAsync(Monday);

        Assert.Equal(WeeklyReviewService.MaxReasons, facts.Reasons.Count);
        Assert.DoesNotContain("Reason 11", facts.Reasons);
        Assert.DoesNotContain("Reason 12", facts.Reasons);
    }

    // ---- AC 3: Claude prompt, JSON parsing & offline fallback -------------------------------

    [Fact]
    public async Task DraftAsync_WithFallbackLlm_ReturnsPlainTextFactsAndNoProposedChange()
    {
        var clock = CreateClock(Sunday, new TimeOnly(17, 0));
        var fakeLlm = new FakeLlmClient(_ => new LlmResponse("Offline generic text", Usage: null, IsFallback: true));
        var extraSections = new IWeeklyReviewSection[]
        {
            new FakeSection("Goal health", "Ship Zoe needs attention.")
        };

        await using var provider = BuildProvider(clock, llmClient: fakeLlm, sections: extraSections);

        var goal = new Goal
        {
            Name = "Ship Zoe",
            Why = "Stay consistent",
            WeeklyHoursTarget = 8,
            IsActive = true,
            Priority = 1,
            CreatedAt = At(Monday, 7, 0)
        };
        await provider.GetRequiredService<IGoalRepository>().AddAsync(goal);
        await provider.GetRequiredService<ISpanRepository>().ReplaceDayAsync(
            Monday,
            [MakeSpan(Monday, 9, 0, 12, 0, goal.Id)]);
        await provider.GetRequiredService<ICommitmentRepository>().AddAsync(
            MakeCommitment(Tuesday, 19, 0, CommitmentStatus.Missed, goal.Id, "Late deploy"));
        await provider.GetRequiredService<ICommitmentRepository>().AddAsync(
            MakeCommitment(Monday, 18, 0, CommitmentStatus.Kept, goal.Id));

        await using var scope = provider.CreateAsyncScope();
        var draftService = scope.ServiceProvider.GetRequiredService<IWeeklyReviewDraftService>();
        var draft = await draftService.DraftAsync(Monday);

        Assert.True(draft.IsFallback);
        Assert.Null(draft.OneChange);
        Assert.Empty(draft.Wins);
        Assert.InRange(draft.Questions.Count, 1, 2);

        // Plain-text fallback must contain the week's facts.
        Assert.Contains("2026-06-15 to 2026-06-21", draft.Review);
        Assert.Contains("Ship Zoe", draft.Review);
        Assert.Contains("3.0h / 8h target", draft.Review);
        Assert.Contains("1 kept", draft.Review);
        Assert.Contains("1 missed", draft.Review);
        Assert.Contains("Tuesday (1)", draft.Review);
        Assert.Contains("after 17:00 (1)", draft.Review);
        Assert.Contains("Late deploy", draft.Review);
        Assert.Contains("Goal health: Ship Zoe needs attention.", draft.Review);

        // Verify the LLM request had Job = WeeklyReview, Effort = High, and JSON schema.
        var captured = Assert.Single(fakeLlm.Requests);
        Assert.Equal(LlmJob.WeeklyReview, captured.Job);
        Assert.Equal(LlmEffort.High, captured.Effort);
        Assert.Equal(PromptBuilder.WeeklyReviewDraftSchema, captured.JsonSchema);
        Assert.Contains("Goal health:", captured.Prompt);
        Assert.Contains("Late deploy", captured.Prompt);
    }

    [Fact]
    public async Task DraftAsync_WithValidClaudeJson_ParsesReviewWinsOneChangeAndQuestionsAndCapsWords()
    {
        var clock = CreateClock(Sunday, new TimeOnly(17, 0));
        var longReview = string.Join(' ', Enumerable.Range(1, 280).Select(i => $"word{i}"));
        var json =
            $$"""
            {
              "review": "{{longReview}}",
              "wins": ["Protected three mornings for deep work", "Kept Monday's commitment"],
              "oneChange": {
                "text": "Block 09:00-10:30 before checking Slack",
                "why": "Both misses happened after afternoon interruptions"
              },
              "questions": [
                "What made Wednesday your strongest day?",
                "What gets in the way of starting at 09:00?",
                "Third question should be trimmed"
              ]
            }
            """;

        var fakeLlm = new FakeLlmClient(_ => new LlmResponse(
            json,
            new LlmUsage("claude-opus-5-5", 500, 150, 0, 0),
            IsFallback: false));

        await using var provider = BuildProvider(clock, llmClient: fakeLlm);

        await using var scope = provider.CreateAsyncScope();
        var draftService = scope.ServiceProvider.GetRequiredService<IWeeklyReviewDraftService>();
        var draft = await draftService.DraftAsync(Monday);

        Assert.False(draft.IsFallback);
        var reviewWords = draft.Review.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(WeeklyReviewDraftService.MaxReviewWords, reviewWords.Length);
        Assert.Equal(2, draft.Wins.Count);
        Assert.NotNull(draft.OneChange);
        Assert.Equal("Block 09:00-10:30 before checking Slack", draft.OneChange.Text);
        Assert.Equal("Both misses happened after afternoon interruptions", draft.OneChange.Why);
        Assert.Equal(2, draft.Questions.Count);
    }

    [Fact]
    public async Task DraftAsync_WithMalformedJson_FallsBackToPlainTextFactsWithNoProposedChange()
    {
        var clock = CreateClock(Sunday, new TimeOnly(17, 0));
        var fakeLlm = new FakeLlmClient(_ => new LlmResponse(
            "not valid json at all",
            new LlmUsage("claude-opus-5-5", 200, 30, 0, 0),
            IsFallback: false));

        await using var provider = BuildProvider(clock, llmClient: fakeLlm);

        await using var scope = provider.CreateAsyncScope();
        var draftService = scope.ServiceProvider.GetRequiredService<IWeeklyReviewDraftService>();
        var draft = await draftService.DraftAsync(Monday);

        Assert.True(draft.IsFallback);
        Assert.Null(draft.OneChange);
        Assert.Contains("2026-06-15 to 2026-06-21", draft.Review);
    }

    // ---- AC 4: Delivery, Weekly reflection saving & confirming next week's commitment -------

    [Fact]
    public async Task FullDeliveryFlow_ConfirmingOneChangeCreatesNextWeeksCommitmentAndSavesWeeklyReflection()
    {
        var clock = CreateClock(Sunday, new TimeOnly(17, 0));
        var prompts = new RecordingPromptService();
        var windowService = new RecordingReflectionWindowService();

        var json =
            """
            {
              "review": "Strong midweek focus with 3 kept commitments; afternoons drifted twice.",
              "wins": ["Kept both commitments on Wednesday"],
              "oneChange": {
                "text": "Start the main goal task before noon every weekday",
                "why": "Every afternoon miss followed a late start"
              },
              "questions": [
                "What helped Wednesday stay on track?",
                "What trigger will remind you to start before noon?"
              ]
            }
            """;

        var fakeLlm = new FakeLlmClient(_ => new LlmResponse(
            json,
            new LlmUsage("claude-opus-5-5", 400, 120, 0, 0),
            IsFallback: false));

        await using var provider = BuildProvider(
            clock,
            llmClient: fakeLlm,
            promptService: prompts,
            windowService: windowService);

        // Configure a custom weekly review time to verify dueAt uses next week's review day & time.
        await provider.GetRequiredService<ISettingsRepository>().SaveAsync(new UserSettings
        {
            WeeklyReviewEnabled = true,
            WeeklyReviewDay = DayOfWeek.Friday,
            WeeklyReviewTime = new TimeOnly(16, 30)
        });

        // Step 1: Check-in handler triggers the review.weekly.ready prompt.
        await using (var scope = provider.CreateAsyncScope())
        {
            var handler = scope.ServiceProvider
                .GetServices<ICheckInHandler>()
                .Single(h => h.Kind == CheckInKind.Weekly);
            await handler.RunAsync(Sunday);
        }

        var prompt = Assert.Single(prompts.Shown);
        Assert.Equal(WeeklyReviewPrompts.ReadyKind, prompt.Kind);
        Assert.Equal("2026-06-15", prompt.ReferenceId);
        Assert.Equal([WeeklyReviewPrompts.OpenButton, WeeklyReviewPrompts.LaterButton], prompt.Buttons.Select(b => b.Id).ToArray());

        // Step 2: Clicking "later" does not open the window.
        var dispatcher = provider.GetRequiredService<IPromptDispatcher>();
        await dispatcher.DispatchAsync(new PromptResponse(
            WeeklyReviewPrompts.ReadyKind,
            "2026-06-15",
            WeeklyReviewPrompts.LaterButton,
            null,
            clock.GetUtcNow()));
        Assert.Empty(windowService.Sessions);

        // Step 3: Clicking "open" opens the ReflectionWindow with the weekly session.
        await dispatcher.DispatchAsync(new PromptResponse(
            WeeklyReviewPrompts.ReadyKind,
            "2026-06-15",
            WeeklyReviewPrompts.OpenButton,
            null,
            clock.GetUtcNow()));

        var session = Assert.Single(windowService.Sessions);
        Assert.Equal(ReflectionKind.Weekly, session.Kind);
        Assert.Equal(Monday, session.LocalDate);
        Assert.Equal(CommitmentSource.Review, session.ProposedSource);
        Assert.Equal(NextMonday, session.ProposedDate);
        Assert.False(session.Draft.IsFallback);
        Assert.Contains("Strong midweek focus", session.Draft.Draft);
        Assert.Contains("Kept both commitments on Wednesday", session.Draft.Draft);
        Assert.Contains("Start the main goal task before noon every weekday", session.Draft.Draft);
        Assert.Equal(2, session.Draft.Questions.Count);
        Assert.NotNull(session.ProposeCommitments);

        // Step 4: Save answers -> saves Weekly reflections dated week's Monday and proposes the one change.
        IReadOnlyList<ProposedCommitment> proposed;
        await using (var scope = provider.CreateAsyncScope())
        {
            var workflow = scope.ServiceProvider.GetRequiredService<ReflectionSessionWorkflow>();
            var saveResult = await workflow.SaveAnswersAsync(
                session,
                [
                    (session.Draft.Questions[0], "Blocking the calendar early helped."),
                    (session.Draft.Questions[1], "Opening the repo right after coffee.")
                ]);

            Assert.Equal(2, saveResult.SavedReflections.Count);
            proposed = saveResult.ProposedCommitments;
        }

        var singleProposal = Assert.Single(proposed);
        Assert.Equal("Start the main goal task before noon every weekday", singleProposal.Text);

        var storedReflections = await provider.GetRequiredService<IReflectionRepository>()
            .GetRangeAsync(Monday, Sunday, ReflectionKind.Weekly);
        Assert.Equal(2, storedReflections.Count);
        Assert.All(storedReflections, r =>
        {
            Assert.Equal(ReflectionKind.Weekly, r.Kind);
            Assert.Equal(Monday, r.LocalDate);
            Assert.Contains("Strong midweek focus", r.Draft);
        });

        // No commitment exists yet before explicit confirmation.
        Assert.Empty(await provider.GetRequiredService<ICommitmentRepository>().GetForDateAsync(NextMonday));

        // Step 5: Confirming the one change creates next week's commitment (source Review, next Monday, due next week's review time).
        await using (var scope = provider.CreateAsyncScope())
        {
            var workflow = scope.ServiceProvider.GetRequiredService<ReflectionSessionWorkflow>();
            var created = await workflow.CreateConfirmedCommitmentsAsync(session, [singleProposal]);
            Assert.Single(created);
        }

        var nextWeekCommitments = await provider.GetRequiredService<ICommitmentRepository>().GetForDateAsync(NextMonday);
        var createdCommitment = Assert.Single(nextWeekCommitments);
        Assert.Equal("Start the main goal task before noon every weekday", createdCommitment.Text);
        Assert.Equal(CommitmentSource.Review, createdCommitment.Source);
        Assert.Equal(NextMonday, createdCommitment.LocalDate);
        Assert.Equal(At(NextFriday, 16, 30), createdCommitment.DueAt);
        Assert.Equal(CommitmentStatus.Open, createdCommitment.Status);

        // Step 6: Stale "open" answer after Weekly reflection is saved is ignored.
        await dispatcher.DispatchAsync(new PromptResponse(
            WeeklyReviewPrompts.ReadyKind,
            "2026-06-15",
            WeeklyReviewPrompts.OpenButton,
            null,
            clock.GetUtcNow()));
        Assert.Single(windowService.Sessions);
    }

    [Fact]
    public async Task FullDeliveryFlow_DefaultSundaySettings_SetsDueAtToNextSundayAt1700AndReminderDoesNotPrematurelyClose()
    {
        var clock = CreateClock(Sunday, new TimeOnly(17, 0));
        var windowService = new RecordingReflectionWindowService();
        var json =
            """
            {
              "review": "Steady progress this week.",
              "wins": ["Completed key milestone"],
              "oneChange": { "text": "Review backlog every Monday morning", "why": "Keeps priorities sharp" },
              "questions": ["What stood out this week?"]
            }
            """;

        var fakeLlm = new FakeLlmClient(_ => new LlmResponse(
            json,
            new LlmUsage("claude-opus-5-5", 300, 90, 0, 0),
            IsFallback: false));

        await using var provider = BuildProvider(clock, llmClient: fakeLlm, windowService: windowService);

        var dispatcher = provider.GetRequiredService<IPromptDispatcher>();
        await dispatcher.DispatchAsync(new PromptResponse(
            WeeklyReviewPrompts.ReadyKind,
            "2026-06-15",
            WeeklyReviewPrompts.OpenButton,
            null,
            clock.GetUtcNow()));

        var session = Assert.Single(windowService.Sessions);
        Commitment created;
        await using (var scope = provider.CreateAsyncScope())
        {
            var workflow = scope.ServiceProvider.GetRequiredService<ReflectionSessionWorkflow>();
            var saved = await workflow.SaveAnswersAsync(session, [(session.Draft.Questions[0], "Good momentum.")]);
            var confirmed = await workflow.CreateConfirmedCommitmentsAsync(session, saved.ProposedCommitments);
            created = Assert.Single(confirmed);
        }

        Assert.Equal(NextMonday, created.LocalDate);
        Assert.Equal(At(NextSunday, 17, 0), created.DueAt);

        // On Thursday of next week (3 days after NextMonday, but 3 days BEFORE NextSunday due date),
        // CheckInReminderService must NOT close the week-long commitment as NoAnswer.
        clock.SetUtcNow(At(NextMonday.AddDays(3), 10, 0));
        var reminder = new CheckInReminderService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            clock,
            NullLogger<CheckInReminderService>.Instance);
        await reminder.RunOnceAsync();

        var reloaded = await provider.GetRequiredService<ICommitmentRepository>().GetByIdAsync(created.Id);
        Assert.Equal(CommitmentStatus.Open, reloaded!.Status);
    }

    [Fact]
    public async Task DeliveryWithFallbackLlm_OpensFactsAndProposesNoCommitment()
    {
        var clock = CreateClock(Sunday, new TimeOnly(17, 0));
        var windowService = new RecordingReflectionWindowService();
        var fakeLlm = new FakeLlmClient(_ => new LlmResponse("Offline", Usage: null, IsFallback: true));

        await using var provider = BuildProvider(clock, llmClient: fakeLlm, windowService: windowService);

        var dispatcher = provider.GetRequiredService<IPromptDispatcher>();
        await dispatcher.DispatchAsync(new PromptResponse(
            WeeklyReviewPrompts.ReadyKind,
            "2026-06-15",
            WeeklyReviewPrompts.OpenButton,
            null,
            clock.GetUtcNow()));

        var session = Assert.Single(windowService.Sessions);
        Assert.True(session.Draft.IsFallback);
        Assert.Null(session.ProposeCommitments);
        Assert.Contains("2026-06-15 to 2026-06-21", session.Draft.Draft);

        await using var scope = provider.CreateAsyncScope();
        var workflow = scope.ServiceProvider.GetRequiredService<ReflectionSessionWorkflow>();
        var result = await workflow.SaveAnswersAsync(session, [(session.Draft.Questions[0], "Kept going despite offline mode.")]);

        Assert.Single(result.SavedReflections);
        Assert.Empty(result.ProposedCommitments);
    }

    // ---- Helpers -----------------------------------------------------------------------------

    private static DateTimeOffset At(DateOnly date, int hour, int minute) =>
        LocalDay.At(date, new TimeOnly(hour, minute), DstZone);

    private static FakeTimeProvider CreateClock(DateOnly date, TimeOnly time)
    {
        var clock = new FakeTimeProvider(LocalDay.At(date, time, DstZone));
        clock.SetLocalTimeZone(DstZone);
        return clock;
    }

    private ServiceProvider BuildProvider(
        TimeProvider clock,
        ILlmClient? llmClient = null,
        IPromptService? promptService = null,
        IReflectionWindowService? windowService = null,
        IEnumerable<IWeeklyReviewSection>? sections = null)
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

        if (sections is not null)
        {
            for (var i = services.Count - 1; i >= 0; i--)
            {
                if (services[i].ServiceType == typeof(IWeeklyReviewSection))
                {
                    services.RemoveAt(i);
                }
            }

            foreach (var section in sections)
            {
                services.AddSingleton<IWeeklyReviewSection>(section);
            }
        }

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

    private static Commitment MakeCommitment(
        DateOnly date,
        int dueHour,
        int dueMinute,
        CommitmentStatus status,
        Guid? goalId = null,
        string? reason = null,
        int createdMinute = 0) =>
        new()
        {
            Text = $"Commitment on {date:yyyy-MM-dd} {dueHour:D2}:{dueMinute:D2}",
            LocalDate = date,
            DueAt = At(date, dueHour, dueMinute),
            Source = CommitmentSource.MorningCheckIn,
            GoalId = goalId,
            Status = status,
            CreatedAt = At(date, 9, createdMinute),
            OutcomeAt = status == CommitmentStatus.Open ? null : At(date, dueHour, dueMinute),
            OutcomeReason = reason
        };

    private static ActivityEvent PromptShownEvent(string kind, DateOnly date, DateTimeOffset timestamp) =>
        ActivityEvent.Create(
            EventType.PromptShown,
            "Test",
            EventPayload.FromDictionary(new Dictionary<string, string>
            {
                ["kind"] = kind,
                ["referenceId"] = CheckInPrompts.FormatDate(date)
            }),
            timestamp: timestamp);

    private static ActivityEvent PromptAnsweredEvent(string kind, DateOnly date, DateTimeOffset timestamp) =>
        ActivityEvent.Create(
            EventType.PromptAnswered,
            "Test",
            EventPayload.FromDictionary(new Dictionary<string, string>
            {
                ["kind"] = kind,
                ["referenceId"] = CheckInPrompts.FormatDate(date),
                ["buttonId"] = CheckInPrompts.CommitButton,
                ["hasText"] = "true"
            }),
            timestamp: timestamp);

    private sealed class FakeSection : IWeeklyReviewSection
    {
        private readonly string? _text;

        public FakeSection(string name, string? text)
        {
            Name = name;
            _text = text;
        }

        public string Name { get; }

        public Task<string?> BuildAsync(DateOnly weekStart, CancellationToken ct = default) =>
            Task.FromResult(_text);
    }

    private sealed class ThrowingSection : IWeeklyReviewSection
    {
        public ThrowingSection(string name) => Name = name;

        public string Name { get; }

        public Task<string?> BuildAsync(DateOnly weekStart, CancellationToken ct = default) =>
            throw new InvalidOperationException("Simulated section failure");
    }

    private sealed class FakeLlmClient : ILlmClient
    {
        private readonly Func<LlmRequest, LlmResponse> _handler;

        public FakeLlmClient(Func<LlmRequest, LlmResponse> handler) => _handler = handler;

        public List<LlmRequest> Requests { get; } = [];

        public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct = default)
        {
            Requests.Add(request);
            return Task.FromResult(_handler(request));
        }
    }

    private sealed class RecordingPromptService : IPromptService
    {
        public List<PromptRequest> Shown { get; } = [];

        public Task ShowAsync(PromptRequest request, CancellationToken ct = default)
        {
            Shown.Add(request);
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingReflectionWindowService : IReflectionWindowService
    {
        public List<ReflectionSession> Sessions { get; } = [];

        public Task ShowAsync(ReflectionSession session, CancellationToken ct = default)
        {
            Sessions.Add(session);
            return Task.CompletedTask;
        }
    }
}
