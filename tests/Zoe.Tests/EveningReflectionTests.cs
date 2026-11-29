using System.Globalization;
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
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Domain.ValueObjects;
using Zoe.Infrastructure.DependencyInjection;
using Zoe.Infrastructure.Services;

namespace Zoe.Tests;

public class EveningReflectionTests : IAsyncLifetime
{
    private static readonly TimeZoneInfo DstZone = LocalDayTests.CreateDstZone();

    // 2026-06-15 is Monday, 2026-06-19 is Friday, 2026-06-22 is next Monday (all in DST).
    private static readonly DateOnly Monday = new(2026, 6, 15);
    private static readonly DateOnly Tuesday = new(2026, 6, 16);
    private static readonly DateOnly Friday = new(2026, 6, 19);
    private static readonly DateOnly NextMonday = new(2026, 6, 22);

    private readonly string _databasePath = Path.Combine(
        Path.GetTempPath(),
        $"zoe-evening-reflection-{Guid.NewGuid():N}.db");

    public async Task InitializeAsync()
    {
        var clock = CreateClock(Monday, new TimeOnly(18, 0));
        await using var provider = BuildProvider(clock);
        await provider.MigrateZoeDatabaseAsync();
    }

    public Task DisposeAsync()
    {
        TestDatabase.Delete(_databasePath);
        return Task.CompletedTask;
    }

    // ---- AC 1: Trigger ------------------------------------------------------------------------

    [Fact]
    public async Task Trigger_FiresOnceAfterLastCommitmentOfTodayIsResolved_AndNeverTwiceEvenAcrossRestarts()
    {
        var clock = CreateClock(Monday, new TimeOnly(18, 0));
        var prompts = new RecordingEventPublishingPromptService();

        Commitment first;
        Commitment second;

        await using (var provider = BuildProvider(clock, prompts))
        {
            await using var scope = provider.CreateAsyncScope();
            var commitments = scope.ServiceProvider.GetRequiredService<ICommitmentService>();

            first = await commitments.CreateAsync(
                "Finish API contract",
                Monday,
                At(Monday, 18, 0),
                CommitmentSource.MorningCheckIn);
            second = await commitments.CreateAsync(
                "Write unit tests",
                Monday,
                At(Monday, 18, 0),
                CommitmentSource.MorningCheckIn);

            // First resolved, second still Open -> must NOT trigger yet.
            await commitments.RecordOutcomeAsync(first.Id, CommitmentStatus.Kept);
            Assert.Empty(prompts.Shown);

            // Last open commitment resolved -> triggers once.
            await commitments.RecordOutcomeAsync(second.Id, CommitmentStatus.Partial, "Ran out of time");
            var prompt = Assert.Single(prompts.Shown);
            Assert.Equal("reflection.ready", prompt.Kind);
            Assert.Equal("2026-06-15", prompt.ReferenceId);
            Assert.Equal(["Your evening reflection is ready."], prompt.BodyLines);
            Assert.Equal(
                [new PromptButton("open", "Reflect now"), new PromptButton("later", "Not tonight")],
                prompt.Buttons);
            Assert.Null(prompt.TextBoxPlaceholder);

            // Correcting an outcome emits CommitmentResolved again -> must NOT fire a second time.
            await commitments.CorrectOutcomeAsync(second.Id, CommitmentStatus.Kept, "Finished after dinner");
            Assert.Single(prompts.Shown);
        }

        // Simulate app restart with a fresh DI container against the same SQLite database.
        var promptsAfterRestart = new RecordingEventPublishingPromptService();
        await using (var restartedProvider = BuildProvider(clock, promptsAfterRestart))
        {
            await using var scope = restartedProvider.CreateAsyncScope();
            var commitments = scope.ServiceProvider.GetRequiredService<ICommitmentService>();

            await commitments.CorrectOutcomeAsync(first.Id, CommitmentStatus.Partial, "Minor follow-up left");
            Assert.Empty(promptsAfterRestart.Shown);
        }
    }

    [Fact]
    public async Task Trigger_FiresWhenLastCommitmentOfTodayIsRenegotiated()
    {
        var clock = CreateClock(Monday, new TimeOnly(18, 15));
        var prompts = new RecordingEventPublishingPromptService();

        await using var provider = BuildProvider(clock, prompts);
        await using var scope = provider.CreateAsyncScope();
        var commitments = scope.ServiceProvider.GetRequiredService<ICommitmentService>();

        var todayCommitment = await commitments.CreateAsync(
            "Draft architecture note",
            Monday,
            At(Monday, 18, 0),
            CommitmentSource.MorningCheckIn);

        await commitments.RenegotiateAsync(
            todayCommitment.Id,
            Tuesday,
            At(Tuesday, 18, 0),
            reason: "Moved after incident");

        var prompt = Assert.Single(prompts.Shown);
        Assert.Equal(ReflectionPrompts.ReadyKind, prompt.Kind);
        Assert.Equal("2026-06-15", prompt.ReferenceId);
    }

    [Fact]
    public async Task Trigger_DoesNotFireWhenResolvingYesterdaysCommitment()
    {
        var clock = CreateClock(Tuesday, new TimeOnly(9, 0));
        var prompts = new RecordingEventPublishingPromptService();

        await using var provider = BuildProvider(clock, prompts);
        await using var scope = provider.CreateAsyncScope();
        var commitments = scope.ServiceProvider.GetRequiredService<ICommitmentService>();

        var yesterdaysCommitment = await commitments.CreateAsync(
            "Yesterday task",
            Monday,
            At(Monday, 18, 0),
            CommitmentSource.MorningCheckIn);

        await commitments.RecordOutcomeAsync(yesterdaysCommitment.Id, CommitmentStatus.Kept);

        Assert.Empty(prompts.Shown);
    }

    [Theory]
    [InlineData(CheckInPrompts.NotNowButton)]
    [InlineData(CheckInPrompts.CommitButton)]
    public async Task Trigger_FiresOnceOnEveningNoneAnswered_AndNeverTwice(string buttonId)
    {
        var clock = CreateClock(Monday, new TimeOnly(18, 5));
        var prompts = new RecordingEventPublishingPromptService();

        await using var provider = BuildProvider(clock, prompts);
        var dispatcher = provider.GetRequiredService<IPromptDispatcher>();

        var response = new PromptResponse(
            Kind: CheckInPrompts.EveningNoneKind,
            ReferenceId: "2026-06-15",
            ButtonId: buttonId,
            Text: buttonId == CheckInPrompts.CommitButton ? "Start clean tomorrow" : null,
            AnsweredAt: At(Monday, 18, 5));

        await dispatcher.DispatchAsync(response);

        var shown = Assert.Single(prompts.Shown);
        Assert.Equal(ReflectionPrompts.ReadyKind, shown.Kind);
        Assert.Equal("2026-06-15", shown.ReferenceId);

        // Answering again must not fire a second reflection prompt.
        await dispatcher.DispatchAsync(response);
        Assert.Single(prompts.Shown);
    }

    [Fact]
    public async Task Trigger_DoesNotFireWhenEveningReflectionAlreadyExistsForToday()
    {
        var clock = CreateClock(Monday, new TimeOnly(18, 30));
        var prompts = new RecordingEventPublishingPromptService();

        await using var provider = BuildProvider(clock, prompts);
        await using var scope = provider.CreateAsyncScope();

        var reflectionService = scope.ServiceProvider.GetRequiredService<IReflectionService>();
        await reflectionService.SaveAsync(
            Monday,
            ReflectionKind.Evening,
            "Already reflected on the day.",
            prompt: "What went well today?");

        var commitments = scope.ServiceProvider.GetRequiredService<ICommitmentService>();
        var commitment = await commitments.CreateAsync(
            "Wrap up PR",
            Monday,
            At(Monday, 18, 0),
            CommitmentSource.MorningCheckIn);

        await commitments.RecordOutcomeAsync(commitment.Id, CommitmentStatus.Kept);

        Assert.Empty(prompts.Shown);
    }

    [Fact]
    public async Task Trigger_DoesNotFireOnSilentDay()
    {
        var clock = CreateClock(Monday, new TimeOnly(22, 0));
        var prompts = new RecordingEventPublishingPromptService();

        await using var provider = BuildProvider(clock, prompts);
        await using var scope = provider.CreateAsyncScope();

        var eventBus = scope.ServiceProvider.GetRequiredService<IEventBus>();
        var commitments = scope.ServiceProvider.GetRequiredService<ICommitmentService>();

        // Morning and evening prompts were shown, never answered.
        await eventBus.PublishAsync(ActivityEvent.Create(
            EventType.PromptShown,
            "Test",
            EventPayload.FromDictionary(new Dictionary<string, string>
            {
                ["kind"] = CheckInPrompts.MorningKind,
                ["referenceId"] = "2026-06-15"
            }),
            timestamp: At(Monday, 9, 0)));

        var openCommitment = await commitments.CreateAsync(
            "Ship report",
            Monday,
            At(Monday, 18, 0),
            CommitmentSource.MorningCheckIn);

        await eventBus.PublishAsync(ActivityEvent.Create(
            EventType.PromptShown,
            "Test",
            EventPayload.FromDictionary(new Dictionary<string, string>
            {
                ["kind"] = CheckInPrompts.EveningKind,
                ["referenceId"] = openCommitment.Id.ToString()
            }),
            timestamp: At(Monday, 18, 0)));

        // Even if closed as NoAnswer on the same day, silence never triggers reflection.ready.
        await commitments.RecordOutcomeAsync(openCommitment.Id, CommitmentStatus.NoAnswer);

        Assert.Empty(prompts.Shown);
    }

    // ---- Prompt response handler (reflection.ready) -------------------------------------------

    [Fact]
    public async Task ReadyResponseHandler_Open_DraftsAndOpensWindowWithNextCheckInDay()
    {
        var clock = CreateClock(Friday, new TimeOnly(18, 30));
        var fakeLlm = new CapturingLlmClient(_ => new LlmResponse(
            """{"draft":"Strong Friday focus.","questions":["What kept momentum high?"]}""",
            Usage: null,
            IsFallback: false));
        var windowService = new RecordingReflectionWindowService();

        await using var provider = BuildProvider(clock, llmClient: fakeLlm, windowService: windowService);
        var settingsRepo = provider.GetRequiredService<ISettingsRepository>();
        await settingsRepo.SaveAsync(new UserSettings
        {
            CheckInDays = CheckInDays.Weekdays,
            EveningCheckInTime = new TimeOnly(18, 0)
        });

        var dispatcher = provider.GetRequiredService<IPromptDispatcher>();
        await dispatcher.DispatchAsync(new PromptResponse(
            Kind: ReflectionPrompts.ReadyKind,
            ReferenceId: "2026-06-19",
            ButtonId: ReflectionPrompts.OpenButton,
            Text: null,
            AnsweredAt: At(Friday, 18, 30)));

        var session = Assert.Single(windowService.Shown);
        Assert.Equal(ReflectionKind.Evening, session.Kind);
        Assert.Equal(Friday, session.LocalDate);
        Assert.Equal("Evening reflection", session.Title);
        Assert.Equal("Strong Friday focus.", session.Draft.Draft);
        Assert.Equal(["What kept momentum high?"], session.Draft.Questions);
        Assert.False(session.Draft.IsFallback);
        Assert.Equal(CommitmentSource.Reflection, session.ProposedSource);
        Assert.Equal(NextMonday, session.ProposedDate);
        Assert.NotNull(session.ProposeCommitments);
    }

    [Fact]
    public async Task ReadyResponseHandler_LaterOrStale_DoesNotDraftOrOpenWindow()
    {
        var clock = CreateClock(Monday, new TimeOnly(18, 30));
        var fakeLlm = new CapturingLlmClient(_ => new LlmResponse(
            """{"draft":"Should not run.","questions":["Q?"]}""",
            Usage: null,
            IsFallback: false));
        var windowService = new RecordingReflectionWindowService();

        await using var provider = BuildProvider(clock, llmClient: fakeLlm, windowService: windowService);
        var dispatcher = provider.GetRequiredService<IPromptDispatcher>();

        // "Not tonight" -> ignored.
        await dispatcher.DispatchAsync(new PromptResponse(
            Kind: ReflectionPrompts.ReadyKind,
            ReferenceId: "2026-06-15",
            ButtonId: ReflectionPrompts.LaterButton,
            Text: null,
            AnsweredAt: At(Monday, 18, 30)));

        Assert.Empty(fakeLlm.Requests);
        Assert.Empty(windowService.Shown);

        // Save an Evening reflection -> subsequent "open" is stale and ignored.
        await using (var scope = provider.CreateAsyncScope())
        {
            var reflections = scope.ServiceProvider.GetRequiredService<IReflectionService>();
            await reflections.SaveAsync(Monday, ReflectionKind.Evening, "Already saved.");
        }

        await dispatcher.DispatchAsync(new PromptResponse(
            Kind: ReflectionPrompts.ReadyKind,
            ReferenceId: "2026-06-15",
            ButtonId: ReflectionPrompts.OpenButton,
            Text: null,
            AnsweredAt: At(Monday, 18, 35)));

        Assert.Empty(fakeLlm.Requests);
        Assert.Empty(windowService.Shown);
    }

    // ---- AC 2: DraftAsync (normal + fallback) -------------------------------------------------

    [Fact]
    public async Task DraftAsync_NormalCase_UsesEveningReflectionMediumEffortWithEvidenceAndParsesJson()
    {
        var clock = CreateClock(Monday, new TimeOnly(19, 0));
        var fakeLlm = new CapturingLlmClient(_ => new LlmResponse(
            """
            {
              "draft": "You logged 1h 30m on Ship Zoe and kept your morning commitment, staying true to your why of building an honest mirror.",
              "questions": [
                "What made it easier to protect that 90-minute block?",
                "What is the first concrete step you want tomorrow morning?"
              ]
            }
            """,
            Usage: null,
            IsFallback: false));

        await using var provider = BuildProvider(clock, llmClient: fakeLlm);

        var goalId = await SeedDayWithEvidenceAsync(provider, clock, Monday);

        await using var scope = provider.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<IEveningReflectionService>();
        var draft = await service.DraftAsync(Monday);

        Assert.False(draft.IsFallback);
        Assert.Contains("Ship Zoe", draft.Draft);
        Assert.Equal(2, draft.Questions.Count);
        Assert.Equal("What made it easier to protect that 90-minute block?", draft.Questions[0]);
        Assert.Equal("What is the first concrete step you want tomorrow morning?", draft.Questions[1]);

        var request = Assert.Single(fakeLlm.Requests);
        Assert.Equal(LlmJob.EveningReflection, request.Job);
        Assert.Equal(LlmEffort.Medium, request.Effort);
        Assert.False(string.IsNullOrWhiteSpace(request.JsonSchema));

        // Verify the JSON schema is valid for Anthropic structured output wire format.
        var wireParams = ClaudeRequestFactory.Build(request, ClaudeRequestFactory.DefaultModel);
        Assert.NotNull(wireParams.OutputConfig?.Format);

        // Prompt includes commitment outcome, reason, and observed evidence for the goal-linked commitment.
        Assert.Contains("Ship the reflection service", request.Prompt);
        Assert.Contains("status: Kept", request.Prompt);
        Assert.Contains("Finished before standup", request.Prompt);
        Assert.Contains("observed 1h 30m", request.Prompt);
        Assert.Contains("target: 2h", request.Prompt);
        Assert.Contains("Ship Zoe", request.StablePrefix);
        Assert.NotEqual(Guid.Empty, goalId);
    }

    [Fact]
    public async Task DraftAsync_Enforces120WordLimitAndAtMostTwoQuestions()
    {
        var longDraft = string.Join(' ', Enumerable.Range(1, 150).Select(i => $"word{i}"));
        var json = $$"""
            {
              "draft": "{{longDraft}}",
              "questions": ["Q1?", "Q2?", "Q3?", "Q4?"]
            }
            """;

        var clock = CreateClock(Monday, new TimeOnly(19, 0));
        var fakeLlm = new CapturingLlmClient(_ => new LlmResponse(json, Usage: null, IsFallback: false));

        await using var provider = BuildProvider(clock, llmClient: fakeLlm);
        await using var scope = provider.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<IEveningReflectionService>();

        var draft = await service.DraftAsync(Monday);

        Assert.False(draft.IsFallback);
        var wordCount = draft.Draft.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
        Assert.Equal(120, wordCount);
        Assert.Equal(["Q1?", "Q2?"], draft.Questions);
    }

    [Fact]
    public async Task DraftAsync_WhenLlmFallsBack_ReturnsFactBasedDraftAndFixedQuestions()
    {
        var clock = CreateClock(Monday, new TimeOnly(19, 0));
        var fakeLlm = new CapturingLlmClient(_ => new LlmResponse(
            "Offline generic text",
            Usage: null,
            IsFallback: true));

        await using var provider = BuildProvider(clock, llmClient: fakeLlm);
        await SeedDayWithEvidenceAsync(provider, clock, Monday);

        await using var scope = provider.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<IEveningReflectionService>();
        var draft = await service.DraftAsync(Monday);

        Assert.True(draft.IsFallback);
        Assert.Equal(
            ["What went well today?", "What would make tomorrow better?"],
            draft.Questions);
        Assert.Contains("1h 30m", draft.Draft);
        Assert.Contains("Ship the reflection service", draft.Draft);
        Assert.Contains("kept", draft.Draft, StringComparison.OrdinalIgnoreCase);
        Assert.True(draft.Draft.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 120);
    }

    [Theory]
    [InlineData("not valid json")]
    [InlineData("""{"draft": "", "questions": ["Q1?"]}""")]
    [InlineData("""{"draft": "Only a draft", "questions": []}""")]
    [InlineData("""{"draft": "Only a draft", "questions": ["   "]}""")]
    public async Task DraftAsync_WhenJsonIsInvalidOrIncomplete_FallsBackCleanly(string responseText)
    {
        var clock = CreateClock(Monday, new TimeOnly(19, 0));
        var fakeLlm = new CapturingLlmClient(_ => new LlmResponse(responseText, Usage: null, IsFallback: false));

        await using var provider = BuildProvider(clock, llmClient: fakeLlm);
        await using var scope = provider.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<IEveningReflectionService>();

        var draft = await service.DraftAsync(Monday);

        Assert.True(draft.IsFallback);
        Assert.Equal(
            ["What went well today?", "What would make tomorrow better?"],
            draft.Questions);
    }

    // ---- AC 3: ExtractCommitmentsAsync + Confirmation workflow --------------------------------

    [Fact]
    public async Task ExtractCommitmentsAsync_MatchesActiveGoalExactCaseInsensitive_AndIgnoresInactiveOrPartial()
    {
        var clock = CreateClock(Monday, new TimeOnly(19, 0));
        var fakeLlm = new CapturingLlmClient(_ => new LlmResponse(
            """
            {
              "commitments": [
                { "text": "Finish integration tests", "goalName": "ship zoe v1" },
                { "text": "Archive old notes", "goalName": "Retired Goal" },
                { "text": "Read release notes", "goalName": "Ship Zoe" }
              ]
            }
            """,
            Usage: null,
            IsFallback: false));

        await using var provider = BuildProvider(clock, llmClient: fakeLlm);
        var goalRepo = provider.GetRequiredService<IGoalRepository>();

        var activeGoal = new Goal
        {
            Name = "Ship Zoe v1",
            Why = "Build a dependable mentor",
            Priority = 1,
            IsActive = true,
            CreatedAt = At(Monday, 8, 0)
        };
        var inactiveGoal = new Goal
        {
            Name = "Retired Goal",
            Why = "Already done",
            Priority = 2,
            IsActive = false,
            CreatedAt = At(Monday, 8, 0)
        };
        await goalRepo.AddAsync(activeGoal);
        await goalRepo.AddAsync(inactiveGoal);

        await using var scope = provider.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<IEveningReflectionService>();

        var proposals = await service.ExtractCommitmentsAsync(
            Monday,
            [("What would make tomorrow better?", "I want to finish integration tests, archive old notes, and read release notes.")]);

        Assert.Equal(3, proposals.Count);
        Assert.Equal(new ProposedCommitment("Finish integration tests", activeGoal.Id), proposals[0]);
        Assert.Equal(new ProposedCommitment("Archive old notes", null), proposals[1]);
        Assert.Equal(new ProposedCommitment("Read release notes", null), proposals[2]);

        var request = Assert.Single(fakeLlm.Requests);
        Assert.Equal(LlmJob.EveningReflection, request.Job);
        Assert.Equal(LlmEffort.Low, request.Effort);
        Assert.False(string.IsNullOrWhiteSpace(request.JsonSchema));

        var wireParams = ClaudeRequestFactory.Build(request, ClaudeRequestFactory.DefaultModel);
        Assert.NotNull(wireParams.OutputConfig?.Format);

        // Extraction alone must never create commitments.
        var commitmentRepo = provider.GetRequiredService<ICommitmentRepository>();
        Assert.Empty(await commitmentRepo.GetRangeAsync(Monday, NextMonday));
    }

    [Fact]
    public async Task ExtractCommitmentsAsync_CapsAtThreeUniqueItems_AndCreatesNothingWithoutConfirmation()
    {
        var clock = CreateClock(Monday, new TimeOnly(19, 0));
        var fakeLlm = new CapturingLlmClient(_ => new LlmResponse(
            """
            {
              "commitments": [
                { "text": "First task", "goalName": null },
                { "text": "first task", "goalName": null },
                { "text": "Second task", "goalName": null },
                { "text": "Third task", "goalName": null },
                { "text": "Fourth task", "goalName": null },
                { "text": "Fifth task", "goalName": null }
              ]
            }
            """,
            Usage: null,
            IsFallback: false));

        await using var provider = BuildProvider(clock, llmClient: fakeLlm);
        await using var scope = provider.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<IEveningReflectionService>();

        var proposals = await service.ExtractCommitmentsAsync(
            Monday,
            [("What would make tomorrow better?", "First, second, third, fourth, fifth.")]);

        Assert.Equal(
            [
                new ProposedCommitment("First task", null),
                new ProposedCommitment("Second task", null),
                new ProposedCommitment("Third task", null)
            ],
            proposals);

        var commitmentRepo = provider.GetRequiredService<ICommitmentRepository>();
        Assert.Empty(await commitmentRepo.GetRangeAsync(Monday, NextMonday));
    }

    [Fact]
    public async Task ExtractCommitmentsAsync_BlankAnswersOrFallback_ReturnsEmpty()
    {
        var clock = CreateClock(Monday, new TimeOnly(19, 0));
        var fakeLlm = new CapturingLlmClient(_ => new LlmResponse("Offline", Usage: null, IsFallback: true));

        await using var provider = BuildProvider(clock, llmClient: fakeLlm);
        await using var scope = provider.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<IEveningReflectionService>();

        var emptyResult = await service.ExtractCommitmentsAsync(Monday, [("Q1?", "   ")]);
        Assert.Empty(emptyResult);
        Assert.Empty(fakeLlm.Requests);

        var fallbackResult = await service.ExtractCommitmentsAsync(Monday, [("Q1?", "Do one focused hour.")]);
        Assert.Empty(fallbackResult);
        Assert.Single(fakeLlm.Requests);
    }

    [Fact]
    public async Task SessionWorkflow_SavesOneReflectionPerAnsweredQuestion_AndOnlyConfirmedItemsBecomeCommitments()
    {
        var clock = CreateClock(Friday, new TimeOnly(19, 0));
        var fakeLlm = new CapturingLlmClient(_ => new LlmResponse(
            """
            {
              "commitments": [
                { "text": "Protect 90m deep work block", "goalName": "Ship Zoe" },
                { "text": "Clean inbox before noon", "goalName": null }
              ]
            }
            """,
            Usage: null,
            IsFallback: false));

        await using var provider = BuildProvider(clock, llmClient: fakeLlm);

        var settingsRepo = provider.GetRequiredService<ISettingsRepository>();
        await settingsRepo.SaveAsync(new UserSettings
        {
            CheckInDays = CheckInDays.Weekdays,
            EveningCheckInTime = new TimeOnly(18, 30)
        });

        var goalRepo = provider.GetRequiredService<IGoalRepository>();
        var goal = new Goal
        {
            Name = "Ship Zoe",
            Why = "Stay honest with myself",
            Priority = 1,
            IsActive = true,
            CreatedAt = At(Friday, 8, 0)
        };
        await goalRepo.AddAsync(goal);

        await using var scope = provider.CreateAsyncScope();
        var reflectionService = scope.ServiceProvider.GetRequiredService<IEveningReflectionService>();
        var workflow = scope.ServiceProvider.GetRequiredService<ReflectionSessionWorkflow>();

        var draft = new ReflectionDraft(
            Draft: "Solid afternoon block after a slow morning.",
            Questions: ["What went well today?", "What would make tomorrow better?"],
            IsFallback: false);

        var session = new ReflectionSession(
            Kind: ReflectionKind.Evening,
            LocalDate: Friday,
            Title: "Evening reflection",
            Draft: draft,
            ProposeCommitments: (answers, ct) => reflectionService.ExtractCommitmentsAsync(Friday, answers, ct),
            ProposedSource: CommitmentSource.Reflection,
            ProposedDate: NextMonday);

        // Save with 1st question answered and 2nd question left blank -> stores only 1 reflection, creates 0 commitments.
        var saveResult = await workflow.SaveAnswersAsync(
            session,
            [
                ("What went well today?", "  Afternoon coding block went great; Monday I'll protect 90m and clear inbox. "),
                ("What would make tomorrow better?", "   ")
            ]);

        var savedReflection = Assert.Single(saveResult.SavedReflections);
        Assert.Equal(ReflectionKind.Evening, savedReflection.Kind);
        Assert.Equal(Friday, savedReflection.LocalDate);
        Assert.Equal("What went well today?", savedReflection.Prompt);
        Assert.Equal(draft.Draft, savedReflection.Draft);
        Assert.Equal("Afternoon coding block went great; Monday I'll protect 90m and clear inbox.", savedReflection.Text);

        Assert.Equal(2, saveResult.ProposedCommitments.Count);

        var commitmentRepo = provider.GetRequiredService<ICommitmentRepository>();
        Assert.Empty(await commitmentRepo.GetRangeAsync(Friday, NextMonday));

        // User confirms only the first item -> only that one is created, on NextCheckInDay at evening time.
        var created = await workflow.CreateConfirmedCommitmentsAsync(
            session,
            [saveResult.ProposedCommitments[0]]);

        var commitment = Assert.Single(created);
        Assert.Equal("Protect 90m deep work block", commitment.Text);
        Assert.Equal(CommitmentSource.Reflection, commitment.Source);
        Assert.Equal(NextMonday, commitment.LocalDate);
        Assert.Equal(LocalDay.At(NextMonday, new TimeOnly(18, 30), DstZone), commitment.DueAt);
        Assert.Equal(goal.Id, commitment.GoalId);
        Assert.Equal(CommitmentStatus.Open, commitment.Status);

        var persisted = await commitmentRepo.GetForDateAsync(NextMonday);
        Assert.Single(persisted);
    }

    // ---- Helpers ------------------------------------------------------------------------------

    private async Task<Guid> SeedDayWithEvidenceAsync(
        ServiceProvider provider,
        FakeTimeProvider clock,
        DateOnly date)
    {
        var goalRepo = provider.GetRequiredService<IGoalRepository>();
        var goal = new Goal
        {
            Name = "Ship Zoe",
            Why = "Build an honest mirror",
            Horizon = GoalHorizon.Quarter,
            WeeklyHoursTarget = 10,
            Priority = 1,
            IsActive = true,
            CreatedAt = At(date, 8, 0)
        };
        await goalRepo.AddAsync(goal);

        var ruleRepo = provider.GetRequiredService<IClassificationRuleRepository>();
        await ruleRepo.AddAsync(new ClassificationRule
        {
            Order = 0,
            AppPattern = "Code",
            TitlePattern = null,
            Category = ActivityCategory.Work,
            GoalId = goal.Id,
            Source = RuleSource.User,
            CreatedAt = At(date, 8, 0)
        });
        var classifier = provider.GetRequiredService<IActivityClassifier>();
        classifier.Invalidate();
        await classifier.WarmUpAsync();

        await using (var eventScope = provider.CreateAsyncScope())
        {
            var eventStore = eventScope.ServiceProvider.GetRequiredService<IEventStore>();
            await eventStore.AppendAsync(ActivityEvent.Create(
                EventType.WindowChanged,
                "WindowMonitor",
                EventPayload.FromDictionary(new Dictionary<string, string>
                {
                    ["application"] = "Code",
                    ["windowTitle"] = "Zoe"
                }),
                timestamp: At(date, 9, 0)));
            await eventStore.AppendAsync(ActivityEvent.Create(
                EventType.IdleStarted,
                "IdleMonitor",
                EventPayload.FromDictionary(new Dictionary<string, string>
                {
                    ["idleSince"] = At(date, 10, 30).ToString("O", CultureInfo.InvariantCulture)
                }),
                timestamp: At(date, 10, 30)));
        }

        await using var scope = provider.CreateAsyncScope();
        var commitments = scope.ServiceProvider.GetRequiredService<ICommitmentService>();
        var created = await commitments.CreateAsync(
            "Ship the reflection service",
            date,
            At(date, 18, 0),
            CommitmentSource.MorningCheckIn,
            goalId: goal.Id,
            targetMinutes: 120);
        await commitments.RecordOutcomeAsync(created.Id, CommitmentStatus.Kept, "Finished before standup");

        // Ensure clock is set back to the test instant after seeding.
        clock.SetUtcNow(At(date, 19, 0));
        return goal.Id;
    }

    private ServiceProvider BuildProvider(
        FakeTimeProvider clock,
        RecordingEventPublishingPromptService? promptService = null,
        ILlmClient? llmClient = null,
        IReflectionWindowService? windowService = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:ZoeDatabase"] = $"Data Source={_databasePath}"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
        services.AddZoeInfrastructure(configuration);
        services.AddZoeAi();

        if (promptService is not null)
        {
            services.AddSingleton<IPromptService>(provider =>
            {
                promptService.Attach(provider.GetRequiredService<IEventBus>(), clock);
                return promptService;
            });
        }

        if (llmClient is not null)
        {
            services.AddSingleton(llmClient);
        }

        if (windowService is not null)
        {
            services.AddSingleton(windowService);
        }

        return services.BuildServiceProvider();
    }

    private static FakeTimeProvider CreateClock(DateOnly date, TimeOnly time)
    {
        var clock = new FakeTimeProvider();
        clock.SetLocalTimeZone(DstZone);
        clock.SetUtcNow(LocalDay.At(date, time, DstZone));
        return clock;
    }

    private static DateTimeOffset At(DateOnly date, int hour, int minute) =>
        LocalDay.At(date, new TimeOnly(hour, minute), DstZone);

    private sealed class RecordingEventPublishingPromptService : IPromptService
    {
        private IEventBus? _eventBus;
        private TimeProvider? _clock;

        public List<PromptRequest> Shown { get; } = [];

        public void Attach(IEventBus eventBus, TimeProvider clock)
        {
            _eventBus = eventBus;
            _clock = clock;
        }

        public async Task ShowAsync(PromptRequest request, CancellationToken ct = default)
        {
            Shown.Add(request);

            if (_eventBus is not null && _clock is not null)
            {
                await _eventBus.PublishAsync(
                    ActivityEvent.Create(
                        EventType.PromptShown,
                        nameof(RecordingEventPublishingPromptService),
                        EventPayload.FromDictionary(new Dictionary<string, string>
                        {
                            ["kind"] = request.Kind,
                            ["referenceId"] = request.ReferenceId
                        }),
                        timestamp: _clock.GetUtcNow()),
                    ct);
            }
        }
    }

    private sealed class RecordingReflectionWindowService : IReflectionWindowService
    {
        public List<ReflectionSession> Shown { get; } = [];

        public Task ShowAsync(ReflectionSession session, CancellationToken ct = default)
        {
            Shown.Add(session);
            return Task.CompletedTask;
        }
    }

    private sealed class CapturingLlmClient : ILlmClient
    {
        private readonly Func<LlmRequest, LlmResponse> _handler;

        public CapturingLlmClient(Func<LlmRequest, LlmResponse> handler)
        {
            _handler = handler;
        }

        public List<LlmRequest> Requests { get; } = [];

        public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct = default)
        {
            Requests.Add(request);
            return Task.FromResult(_handler(request));
        }
    }
}
