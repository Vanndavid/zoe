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
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Infrastructure.DependencyInjection;

namespace Zoe.Tests;

public class MorningCheckInAiTests
{
    private static readonly TimeZoneInfo Zone = LocalDayTests.CreateDstZone();

    // 2026-06-15 is a Monday; 2026-06-16 is a Tuesday; 2026-06-19 is a Friday; 2026-06-22 is next Monday.
    private static readonly DateOnly Monday = new(2026, 6, 15);
    private static readonly DateOnly Tuesday = new(2026, 6, 16);
    private static readonly DateOnly Friday = new(2026, 6, 19);
    private static readonly DateOnly NextMonday = new(2026, 6, 22);

    private readonly UserSettings _settings = new()
    {
        CheckInDays = CheckInDays.Weekdays,
        MorningCheckInTime = new TimeOnly(8, 30),
        EveningCheckInTime = new TimeOnly(18, 0),
        CoachTone = CoachTone.Straight,
        LifeProfile = "Builder focused on shipping steadily."
    };

    private readonly FakeTimeProvider _clock = new();
    private readonly InMemoryCommitmentRepository _commitments = new();
    private readonly InMemoryCommitmentSuggestionRepository _suggestions = new();
    private readonly InMemoryGoalRepository _goals = new();
    private readonly RecordingPromptService _prompts = new();
    private readonly CommitmentService _commitmentService;

    public MorningCheckInAiTests()
    {
        _clock.SetLocalTimeZone(Zone);
        SetNow(Tuesday, new TimeOnly(8, 30));
        _commitmentService = new CommitmentService(_commitments, new CapturingEventBus(), _clock);
    }

    // ---- Yesterday in three lines -------------------------------------------------------------

    [Fact]
    public async Task Morning_UsesClaudeYesterdayInThreeLinesWithMorningCheckInJobAndLowEffort()
    {
        var contextBuilder = new StubCoachingContextBuilder();
        var llm = new StubLlmClient(_ => new LlmResponse(
            "3h 20m in deep work, 25m distracted.\nYesterday's commitment was kept.\nWhat's the one thing today?",
            Usage: null,
            IsFallback: false));

        var summaryService = new MorningCheckInSummaryService(
            contextBuilder,
            _goals,
            new FixedSettingsRepository(_settings),
            llm);
        var handler = new MorningCheckInHandler(
            _commitments,
            new FixedSettingsRepository(_settings),
            new FixedCheckInDayService(CheckInDayStatus.NotShown),
            _prompts,
            summaryService);

        SetNow(NextMonday, new TimeOnly(8, 30));
        await handler.RunAsync(NextMonday);

        // Previous check-in day for Monday (Weekdays schedule) is Friday.
        Assert.Equal([Friday], contextBuilder.RequestedDays);

        var request = Assert.Single(llm.Requests);
        Assert.Equal(LlmJob.MorningCheckIn, request.Job);
        Assert.Equal(LlmEffort.Low, request.Effort);
        Assert.Equal(PromptBuilder.BuildStablePrefix(_settings, []), request.StablePrefix);

        var prompt = Assert.Single(_prompts.Shown);
        Assert.Equal(CheckInPrompts.MorningKind, prompt.Kind);
        Assert.Equal(
            [
                "3h 20m in deep work, 25m distracted.",
                "Yesterday's commitment was kept.",
                "What's the one thing today?"
            ],
            prompt.BodyLines);
    }

    [Fact]
    public async Task Morning_ClampsClaudeSummaryToAtMostThreeLinesAndTwoHundredCharacters()
    {
        var longText = string.Join("\n", [
            "Line one has plenty of concrete activity details from yesterday morning and afternoon sessions totaling four hours.",
            "Line two adds another long explanation about your commitment outcome and how you handled distractions after lunch.",
            "Line three keeps going with extra guidance for today's focus block.",
            "Line four must never appear in the toast body."
        ]);

        var llm = new StubLlmClient(_ => new LlmResponse(longText, Usage: null, IsFallback: false));
        var summaryService = new MorningCheckInSummaryService(
            new StubCoachingContextBuilder(),
            _goals,
            new FixedSettingsRepository(_settings),
            llm);

        var lines = await summaryService.BuildYesterdaySummaryAsync(Monday);

        Assert.NotNull(lines);
        Assert.InRange(lines.Count, 1, MorningCheckInSummaryService.MaxLines);
        Assert.True(string.Join("\n", lines).Length <= MorningCheckInSummaryService.MaxCharacters);
        Assert.DoesNotContain(lines, line => line.Contains("Line four", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Morning_OnFallback_KeepsFixedLineFromIssue13()
    {
        var yesterday = await CommitAsync("Write the report", Monday, CommitmentSource.MorningCheckIn);
        await _commitmentService.RecordOutcomeAsync(yesterday.Id, CommitmentStatus.Kept);

        var llm = new StubLlmClient(_ => new LlmResponse("Offline fallback text", Usage: null, IsFallback: true));
        var summaryService = new MorningCheckInSummaryService(
            new StubCoachingContextBuilder(),
            _goals,
            new FixedSettingsRepository(_settings),
            llm);
        var handler = new MorningCheckInHandler(
            _commitments,
            new FixedSettingsRepository(_settings),
            new FixedCheckInDayService(CheckInDayStatus.NotShown),
            _prompts,
            summaryService);

        await handler.RunAsync(Tuesday);

        var prompt = Assert.Single(_prompts.Shown);
        Assert.Equal(["Yesterday: kept — Write the report", "What's the one thing today?"], prompt.BodyLines);
    }

    // ---- Capacity calculation -----------------------------------------------------------------

    [Fact]
    public async Task Capacity_AveragesActiveSpansOnSameWeekdayOverLastFourWeeks()
    {
        // Target date: Tuesday 2026-06-16.
        // Same weekdays in last 4 weeks: -7 (Jun 9), -14 (Jun 2), -21 (May 26), -28 (May 19).
        var spansByDate = new Dictionary<DateOnly, IReadOnlyList<ActivitySpan>>
        {
            // -7d: 4h active + 1h idle (idle must not count)
            [Tuesday.AddDays(-7)] =
            [
                ActiveSpan(Tuesday.AddDays(-7), 9, 0, TimeSpan.FromHours(4)),
                IdleSpan(Tuesday.AddDays(-7), 13, 0, TimeSpan.FromHours(1))
            ],
            // -14d: 6h active (split across two spans)
            [Tuesday.AddDays(-14)] =
            [
                ActiveSpan(Tuesday.AddDays(-14), 9, 0, TimeSpan.FromHours(3)),
                ActiveSpan(Tuesday.AddDays(-14), 14, 0, TimeSpan.FromHours(3))
            ],
            // -21d: no spans (unrecorded day; should not dilute the average)
            // -28d: 5h active
            [Tuesday.AddDays(-28)] =
            [
                ActiveSpan(Tuesday.AddDays(-28), 10, 0, TimeSpan.FromHours(5))
            ],
            // Noise: other weekdays and > 4 weeks ago must be ignored.
            [Tuesday.AddDays(-1)] = [ActiveSpan(Tuesday.AddDays(-1), 9, 0, TimeSpan.FromHours(12))],
            [Tuesday.AddDays(-35)] = [ActiveSpan(Tuesday.AddDays(-35), 9, 0, TimeSpan.FromHours(10))]
        };

        var service = CreateCheckService(new FakeSpanService(spansByDate), new StubLlmClient(_ => OkJson()));

        var capacity = await service.CalculateWeekdayCapacityAsync(Tuesday);

        Assert.NotNull(capacity);
        Assert.Equal(DayOfWeek.Tuesday, capacity.DayOfWeek);
        Assert.Equal(3, capacity.SampleDays);
        Assert.Equal(TimeSpan.FromHours(5), capacity.AverageActiveTime);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task Capacity_IsSkippedWhenFewerThanTwoSameWeekdaysExist(int recordedWeeks)
    {
        var spansByDate = new Dictionary<DateOnly, IReadOnlyList<ActivitySpan>>();
        if (recordedWeeks == 1)
        {
            spansByDate[Tuesday.AddDays(-7)] = [ActiveSpan(Tuesday.AddDays(-7), 9, 0, TimeSpan.FromHours(4))];
        }

        // An idle-only day does not count as recorded active time.
        spansByDate[Tuesday.AddDays(-14)] = [IdleSpan(Tuesday.AddDays(-14), 9, 0, TimeSpan.FromHours(2))];
        // Other weekdays don't count toward Tuesday's capacity.
        spansByDate[Tuesday.AddDays(-1)] = [ActiveSpan(Tuesday.AddDays(-1), 9, 0, TimeSpan.FromHours(8))];

        var llm = new StubLlmClient(_ => OkJson());
        var service = CreateCheckService(new FakeSpanService(spansByDate), llm);

        var capacity = await service.CalculateWeekdayCapacityAsync(Tuesday);
        Assert.Null(capacity);

        var commitment = await CommitAsync("Finish API tests", Tuesday, CommitmentSource.MorningCheckIn);
        await service.CheckAsync(commitment);

        var request = Assert.Single(llm.Requests);
        Assert.Contains("Not enough Tuesday history yet", request.Prompt);
    }

    [Fact]
    public async Task CheckAsync_IncludesCapacityAndTodaysOtherCommitmentsInPrompt()
    {
        var spansByDate = new Dictionary<DateOnly, IReadOnlyList<ActivitySpan>>
        {
            [Tuesday.AddDays(-7)] = [ActiveSpan(Tuesday.AddDays(-7), 9, 0, TimeSpan.FromHours(4))],
            [Tuesday.AddDays(-14)] = [ActiveSpan(Tuesday.AddDays(-14), 9, 0, TimeSpan.FromHours(6))]
        };

        var existing = await CommitAsync("Review architecture doc", Tuesday, CommitmentSource.EveningCheckIn);
        var moved = await CommitAsync("Moved item", Tuesday, CommitmentSource.Manual);
        await _commitmentService.RenegotiateAsync(moved.Id, Tuesday.AddDays(1), DueAt(Tuesday.AddDays(1)));
        var current = await CommitAsync("Rewrite entire backend and ship docs", Tuesday, CommitmentSource.MorningCheckIn);

        var llm = new StubLlmClient(_ => OkJson());
        var service = CreateCheckService(new FakeSpanService(spansByDate), llm);

        await service.CheckAsync(current);

        var request = Assert.Single(llm.Requests);
        Assert.Equal(LlmJob.CommitmentCheck, request.Job);
        Assert.Equal(LlmEffort.Low, request.Effort);
        Assert.Equal(PromptBuilder.CommitmentCheckJsonSchema, request.JsonSchema);
        Assert.Contains("5h", request.Prompt);
        Assert.Contains("2 recorded days", request.Prompt);
        Assert.Contains(existing.Text, request.Prompt);
        Assert.DoesNotContain(moved.Text, request.Prompt);
    }

    // ---- CommitmentCheckService verdicts, malformed JSON & fallback ---------------------------

    [Fact]
    public async Task CheckAsync_HandlesEachVerdict()
    {
        var commitment = await CommitAsync("Work on project", Tuesday, CommitmentSource.MorningCheckIn);

        var okService = CreateCheckService(
            new FakeSpanService(),
            new StubLlmClient(_ => new LlmResponse(
                """{"verdict":"ok","suggestion":"","ifThen":null}""",
                Usage: null,
                IsFallback: false)));
        var okResult = await okService.CheckAsync(commitment);
        Assert.Equal(CommitmentVerdict.Ok, okResult.Verdict);
        Assert.Null(okResult.Suggestion);
        Assert.Null(okResult.IfThen);

        var vagueService = CreateCheckService(
            new FakeSpanService(),
            new StubLlmClient(_ => new LlmResponse(
                """{"verdict":"vague","suggestion":"Draft section 1 of the spec (45m)","ifThen":"If I check Slack before 10am, close it and write 200 words."}""",
                Usage: null,
                IsFallback: false)));
        var vagueResult = await vagueService.CheckAsync(commitment);
        Assert.Equal(CommitmentVerdict.Vague, vagueResult.Verdict);
        Assert.Equal("Draft section 1 of the spec (45m)", vagueResult.Suggestion);
        Assert.Equal("If I check Slack before 10am, close it and write 200 words.", vagueResult.IfThen);

        var overloadedService = CreateCheckService(
            new FakeSpanService(),
            new StubLlmClient(_ => new LlmResponse(
                """{"verdict":"overloaded","suggestion":"Finish the auth PR only; move docs to tomorrow","ifThen":null}""",
                Usage: null,
                IsFallback: false)));
        var overloadedResult = await overloadedService.CheckAsync(commitment);
        Assert.Equal(CommitmentVerdict.Overloaded, overloadedResult.Verdict);
        Assert.Equal("Finish the auth PR only; move docs to tomorrow", overloadedResult.Suggestion);
        Assert.Null(overloadedResult.IfThen);
    }

    [Theory]
    [InlineData("not valid json")]
    [InlineData("[1, 2, 3]")]
    [InlineData("""{"verdict":"unknown","suggestion":"Do x","ifThen":null}""")]
    [InlineData("""{"suggestion":"Missing verdict","ifThen":null}""")]
    [InlineData("""{"verdict":"vague","suggestion":"","ifThen":null}""")]
    [InlineData("""{"verdict":"vague","suggestion":123,"ifThen":null}""")]
    [InlineData("""{"verdict":"overloaded","suggestion":"Trim scope","ifThen":["bad"]}""")]
    public async Task CheckAsync_MalformedJsonCountsAsOk(string rawJson)
    {
        var commitment = await CommitAsync("Work on project", Tuesday, CommitmentSource.MorningCheckIn);
        var service = CreateCheckService(
            new FakeSpanService(),
            new StubLlmClient(_ => new LlmResponse(rawJson, Usage: null, IsFallback: false)));

        var result = await service.CheckAsync(commitment);

        Assert.Equal(CommitmentVerdict.Ok, result.Verdict);
        Assert.Null(result.Suggestion);
        Assert.Null(result.IfThen);
    }

    [Fact]
    public async Task CheckAsync_FallbackCountsAsOk()
    {
        var commitment = await CommitAsync("Work on project", Tuesday, CommitmentSource.MorningCheckIn);
        var service = CreateCheckService(
            new FakeSpanService(),
            new StubLlmClient(_ => new LlmResponse(
                """{"verdict":"vague","suggestion":"Should be ignored on fallback","ifThen":null}""",
                Usage: null,
                IsFallback: true)));

        var result = await service.CheckAsync(commitment);

        Assert.Equal(CommitmentVerdict.Ok, result.Verdict);
        Assert.Null(result.Suggestion);
        Assert.Null(result.IfThen);
    }

    // ---- Flow tests: commit -> check -> suggest -> use / keep / typed / stale ----------------

    [Fact]
    public async Task Flow_OkVerdictCreatesCommitmentAndShowsNoFollowUp()
    {
        var responder = MorningResponder(new StubCommitmentCheckService(
            new CommitmentCheck(CommitmentVerdict.Ok, null, null)));

        await responder.HandleAsync(Answer(CheckInPrompts.MorningKind, "2026-06-16", CheckInPrompts.CommitButton, "Ship login PR"));

        var saved = Assert.Single(await _commitments.GetForDateAsync(Tuesday));
        Assert.Equal("Ship login PR", saved.Text);
        Assert.Empty(_prompts.Shown);
    }

    [Fact]
    public async Task Flow_VagueVerdictShowsSuggestionPromptAndUseUpdatesTextAndIfThen()
    {
        var responder = MorningResponder(new StubCommitmentCheckService(
            new CommitmentCheck(
                CommitmentVerdict.Vague,
                "Write the first 500 words of chapter 2",
                "If I open news first, close the tab and write for 20 minutes.")));

        await responder.HandleAsync(Answer(CheckInPrompts.MorningKind, "2026-06-16", CheckInPrompts.CommitButton, "Work on thesis"));

        var created = Assert.Single(await _commitments.GetForDateAsync(Tuesday));
        Assert.Equal("Work on thesis", created.Text);

        var suggestPrompt = Assert.Single(_prompts.Shown);
        Assert.Equal(CheckInPrompts.MorningSuggestKind, suggestPrompt.Kind);
        Assert.Equal(created.Id.ToString(), suggestPrompt.ReferenceId);
        Assert.Equal(
            [
                "Write the first 500 words of chapter 2",
                "If-then: If I open news first, close the tab and write for 20 minutes."
            ],
            suggestPrompt.BodyLines);
        Assert.Equal(
            [
                new PromptButton(CheckInPrompts.UseButton, "Use this"),
                new PromptButton(CheckInPrompts.KeepButton, "Keep mine")
            ],
            suggestPrompt.Buttons);
        Assert.NotNull(suggestPrompt.TextBoxPlaceholder);

        await SuggestResponder().HandleAsync(Answer(
            CheckInPrompts.MorningSuggestKind,
            created.Id.ToString(),
            CheckInPrompts.UseButton,
            null));

        var updated = await _commitments.GetByIdAsync(created.Id);
        Assert.Equal("Write the first 500 words of chapter 2", updated!.Text);
        Assert.Equal("If I open news first, close the tab and write for 20 minutes.", updated.IfThenPlan);
    }

    [Fact]
    public async Task Flow_OverloadedWithoutIfThenOmitsIfThenLineFromPrompt()
    {
        var responder = MorningResponder(new StubCommitmentCheckService(
            new CommitmentCheck(
                CommitmentVerdict.Overloaded,
                "Finish API migration only",
                null)));

        await responder.HandleAsync(Answer(
            CheckInPrompts.MorningKind,
            "2026-06-16",
            CheckInPrompts.CommitButton,
            "Migrate API, rewrite UI, and update all docs"));

        var suggestPrompt = Assert.Single(_prompts.Shown);
        Assert.Equal(CheckInPrompts.MorningSuggestKind, suggestPrompt.Kind);
        Assert.Equal(["Finish API migration only"], suggestPrompt.BodyLines);
    }

    [Fact]
    public async Task Flow_KeepChangesNothing()
    {
        var responder = MorningResponder(new StubCommitmentCheckService(
            new CommitmentCheck(
                CommitmentVerdict.Vague,
                "Sharper suggestion",
                "If distracted, reset timer.")));

        await responder.HandleAsync(Answer(CheckInPrompts.MorningKind, "2026-06-16", CheckInPrompts.CommitButton, "Work on thesis"));
        var created = Assert.Single(await _commitments.GetForDateAsync(Tuesday));

        await SuggestResponder().HandleAsync(Answer(
            CheckInPrompts.MorningSuggestKind,
            created.Id.ToString(),
            CheckInPrompts.KeepButton,
            "Even if something was in the box"));

        var after = await _commitments.GetByIdAsync(created.Id);
        Assert.Equal("Work on thesis", after!.Text);
        Assert.Null(after.IfThenPlan);
    }

    [Fact]
    public async Task Flow_TypedTextWinsAndKeepsSuggestedIfThen()
    {
        var responder = MorningResponder(new StubCommitmentCheckService(
            new CommitmentCheck(
                CommitmentVerdict.Vague,
                "Sharper suggestion",
                "If I check email first, close it and start the doc.")));

        await responder.HandleAsync(Answer(CheckInPrompts.MorningKind, "2026-06-16", CheckInPrompts.CommitButton, "Work on thesis"));
        var created = Assert.Single(await _commitments.GetForDateAsync(Tuesday));

        await SuggestResponder().HandleAsync(Answer(
            CheckInPrompts.MorningSuggestKind,
            created.Id.ToString(),
            CheckInPrompts.UseButton,
            "  Draft chapter 2 outline and intro  "));

        var after = await _commitments.GetByIdAsync(created.Id);
        Assert.Equal("Draft chapter 2 outline and intro", after!.Text);
        Assert.Equal("If I check email first, close it and start the doc.", after.IfThenPlan);
    }

    [Theory]
    [InlineData(CommitmentStatus.Kept)]
    [InlineData(CommitmentStatus.Partial)]
    [InlineData(CommitmentStatus.Missed)]
    [InlineData(CommitmentStatus.NoAnswer)]
    [InlineData(CommitmentStatus.Renegotiated)]
    public async Task Flow_StaleAnswersAreIgnoredWhenCommitmentIsNoLongerOpen(CommitmentStatus resolvedStatus)
    {
        var responder = MorningResponder(new StubCommitmentCheckService(
            new CommitmentCheck(
                CommitmentVerdict.Vague,
                "Sharper suggestion",
                "If distracted, close browser.")));

        await responder.HandleAsync(Answer(CheckInPrompts.MorningKind, "2026-06-16", CheckInPrompts.CommitButton, "Original plan"));
        var created = Assert.Single(await _commitments.GetForDateAsync(Tuesday));

        if (resolvedStatus == CommitmentStatus.Renegotiated)
        {
            await _commitmentService.RenegotiateAsync(created.Id, Tuesday.AddDays(1), DueAt(Tuesday.AddDays(1)));
        }
        else
        {
            await _commitmentService.RecordOutcomeAsync(created.Id, resolvedStatus);
        }

        await SuggestResponder().HandleAsync(Answer(
            CheckInPrompts.MorningSuggestKind,
            created.Id.ToString(),
            CheckInPrompts.UseButton,
            "Late rewrite"));

        var after = await _commitments.GetByIdAsync(created.Id);
        Assert.Equal("Original plan", after!.Text);
        Assert.Null(after.IfThenPlan);
        Assert.Equal(resolvedStatus, after.Status);
    }

    [Fact]
    public async Task Flow_InvalidReferenceOrBodyClickChangesNothing()
    {
        var commitment = await CommitAsync("Original plan", Tuesday, CommitmentSource.MorningCheckIn);
        await _suggestions.UpsertAsync(new CommitmentSuggestion
        {
            CommitmentId = commitment.Id,
            Suggestion = "Sharper plan",
            IfThen = "If stuck, break it down.",
            CreatedAt = _clock.GetUtcNow()
        });

        var suggestResponder = SuggestResponder();
        await suggestResponder.HandleAsync(Answer(CheckInPrompts.MorningSuggestKind, "not-a-guid", CheckInPrompts.UseButton, null));
        await suggestResponder.HandleAsync(Answer(CheckInPrompts.MorningSuggestKind, Guid.NewGuid().ToString(), CheckInPrompts.UseButton, null));
        await suggestResponder.HandleAsync(Answer(CheckInPrompts.MorningSuggestKind, commitment.Id.ToString(), null, "Clicked body"));

        var after = await _commitments.GetByIdAsync(commitment.Id);
        Assert.Equal("Original plan", after!.Text);
        Assert.Null(after.IfThenPlan);
    }

    // ---- Up to 3 a day constant & end-to-end DI wiring ----------------------------------------

    [Fact]
    public void MaxCommitmentsPerDay_IsThree()
    {
        Assert.Equal(3, CheckInSchedule.MaxCommitmentsPerDay);
        Assert.True(CheckInSchedule.CanAddCommitment(0));
        Assert.True(CheckInSchedule.CanAddCommitment(1));
        Assert.True(CheckInSchedule.CanAddCommitment(2));
        Assert.False(CheckInSchedule.CanAddCommitment(3));
        Assert.False(CheckInSchedule.CanAddCommitment(4));
    }

    [Fact]
    public async Task EndToEndDiWiring_DispatchesMorningCommitThroughCheckAndSuggestUseInSqlite()
    {
        var dbPath = Path.Combine(Path.GetTempPath(), $"zoe-morning-ai-{Guid.NewGuid():N}.db");
        try
        {
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:ZoeDatabase"] = $"Data Source={dbPath}"
                })
                .Build();

            var recordingPrompts = new RecordingPromptService();
            var stubLlm = new StubLlmClient(request => request.Job switch
            {
                LlmJob.CommitmentCheck => new LlmResponse(
                    """{"verdict":"vague","suggestion":"Write 3 unit tests for login","ifThen":"If tests stall, ask for help after 20m."}""",
                    Usage: null,
                    IsFallback: false),
                _ => new LlmResponse("Yesterday summary line.", Usage: null, IsFallback: false)
            });

            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<TimeProvider>(_clock);
            services.AddZoeInfrastructure(config);
            services.AddZoeAi();
            services.AddSingleton<IPromptService>(recordingPrompts);
            services.AddSingleton<ILlmClient>(stubLlm);

            await using var provider = services.BuildServiceProvider();
            await provider.MigrateZoeDatabaseAsync();

            var dispatcher = provider.GetRequiredService<IPromptDispatcher>();
            await dispatcher.DispatchAsync(Answer(
                CheckInPrompts.MorningKind,
                "2026-06-16",
                CheckInPrompts.CommitButton,
                "Do testing"));

            var suggestPrompt = Assert.Single(recordingPrompts.Shown);
            Assert.Equal(CheckInPrompts.MorningSuggestKind, suggestPrompt.Kind);

            await dispatcher.DispatchAsync(Answer(
                CheckInPrompts.MorningSuggestKind,
                suggestPrompt.ReferenceId,
                CheckInPrompts.UseButton,
                null));

            var stored = Assert.Single(await provider.GetRequiredService<ICommitmentRepository>().GetForDateAsync(Tuesday));
            Assert.Equal("Write 3 unit tests for login", stored.Text);
            Assert.Equal("If tests stall, ask for help after 20m.", stored.IfThenPlan);
        }
        finally
        {
            TestDatabase.Delete(dbPath);
        }
    }

    // ---- Helpers ------------------------------------------------------------------------------

    private void SetNow(DateOnly date, TimeOnly time) => _clock.SetUtcNow(LocalDay.At(date, time, Zone));

    private DateTimeOffset DueAt(DateOnly date) =>
        CheckInSchedule.ScheduledAt(_settings, CheckInKind.Evening, date, Zone);

    private Task<Commitment> CommitAsync(string text, DateOnly date, CommitmentSource source) =>
        _commitmentService.CreateAsync(text, date, DueAt(date), source);

    private PromptResponse Answer(string kind, string reference, string? button, string? text) =>
        new(kind, reference, button, text, _clock.GetUtcNow());

    private CommitmentCheckService CreateCheckService(ISpanService spanService, ILlmClient llmClient) =>
        new(
            spanService,
            _commitments,
            _goals,
            new FixedSettingsRepository(_settings),
            llmClient,
            NullLogger<CommitmentCheckService>.Instance);

    private MorningCheckInResponseHandler MorningResponder(ICommitmentCheckService checkService) =>
        new(
            _commitmentService,
            _commitments,
            new FixedSettingsRepository(_settings),
            _clock,
            NullLogger<MorningCheckInResponseHandler>.Instance,
            checkService,
            _prompts,
            _suggestions);

    private SuggestResponseHandler SuggestResponder() =>
        new(
            _commitmentService,
            _commitments,
            _suggestions,
            NullLogger<SuggestResponseHandler>.Instance);

    private static LlmResponse OkJson() =>
        new("""{"verdict":"ok","suggestion":"","ifThen":null}""", Usage: null, IsFallback: false);

    private static ActivitySpan ActiveSpan(DateOnly date, int startHour, int startMinute, TimeSpan duration)
    {
        var start = LocalDay.At(date, new TimeOnly(startHour, startMinute), Zone);
        return new ActivitySpan
        {
            LocalDate = date,
            Start = start,
            End = start + duration,
            Kind = SpanKind.Active,
            Application = "Code",
            Category = nameof(ActivityCategory.Work)
        };
    }

    private static ActivitySpan IdleSpan(DateOnly date, int startHour, int startMinute, TimeSpan duration)
    {
        var start = LocalDay.At(date, new TimeOnly(startHour, startMinute), Zone);
        return new ActivitySpan
        {
            LocalDate = date,
            Start = start,
            End = start + duration,
            Kind = SpanKind.Idle
        };
    }

    private sealed class StubLlmClient : ILlmClient
    {
        private readonly Func<LlmRequest, LlmResponse> _handler;

        public StubLlmClient(Func<LlmRequest, LlmResponse> handler) => _handler = handler;

        public List<LlmRequest> Requests { get; } = [];

        public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct = default)
        {
            Requests.Add(request);
            return Task.FromResult(_handler(request));
        }
    }

    private sealed class StubCoachingContextBuilder : ICoachingContextBuilder
    {
        public List<DateOnly> RequestedDays { get; } = [];

        public Task<CoachingContext> ForDayAsync(DateOnly date, CancellationToken ct = default)
        {
            RequestedDays.Add(date);
            return Task.FromResult(new CoachingContext(
                From: date,
                To: date,
                Goals: [],
                Categories: [new CategoryTotal(ActivityCategory.Work, TimeSpan.FromHours(3))],
                TopActivities: [("Code — Program.cs", TimeSpan.FromMinutes(180))],
                Commitments: [],
                LifeProfile: string.Empty));
        }

        public Task<CoachingContext> ForWeekAsync(DateOnly weekStart, CancellationToken ct = default) =>
            ForDayAsync(weekStart, ct);
    }

    private sealed class FakeSpanService : ISpanService
    {
        private readonly Dictionary<DateOnly, IReadOnlyList<ActivitySpan>> _spans;

        public FakeSpanService(Dictionary<DateOnly, IReadOnlyList<ActivitySpan>>? spans = null) =>
            _spans = spans ?? [];

        public Task<IReadOnlyList<ActivitySpan>> GetSpansAsync(DateOnly localDate, CancellationToken ct = default) =>
            Task.FromResult(_spans.TryGetValue(localDate, out var list) ? list : Array.Empty<ActivitySpan>());

        public Task<IReadOnlyList<ActivitySpan>> GetSpansAsync(DateOnly from, DateOnly to, CancellationToken ct = default)
        {
            var result = new List<ActivitySpan>();
            for (var day = from; day <= to; day = day.AddDays(1))
            {
                if (_spans.TryGetValue(day, out var list))
                {
                    result.AddRange(list);
                }
            }

            return Task.FromResult<IReadOnlyList<ActivitySpan>>(result);
        }

        public Task RebuildAsync(DateOnly from, DateOnly to, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class StubCommitmentCheckService : ICommitmentCheckService
    {
        private readonly CommitmentCheck _result;

        public StubCommitmentCheckService(CommitmentCheck result) => _result = result;

        public Task<CommitmentCheck> CheckAsync(Commitment commitment, CancellationToken ct = default) =>
            Task.FromResult(_result);
    }

    private sealed class InMemoryGoalRepository : IGoalRepository
    {
        private readonly List<Goal> _goals = [];

        public Task<IReadOnlyList<Goal>> GetAllAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Goal>>(_goals.ToList());

        public Task<IReadOnlyList<Goal>> GetActiveAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Goal>>(_goals.Where(g => g.IsActive).ToList());

        public Task<Goal?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
            Task.FromResult(_goals.FirstOrDefault(g => g.Id == id));

        public Task AddAsync(Goal goal, CancellationToken cancellationToken = default)
        {
            _goals.Add(goal);
            return Task.CompletedTask;
        }

        public Task UpdateAsync(Goal goal, CancellationToken cancellationToken = default)
        {
            var index = _goals.FindIndex(g => g.Id == goal.Id);
            if (index >= 0)
            {
                _goals[index] = goal;
            }

            return Task.CompletedTask;
        }

        public Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
        {
            _goals.RemoveAll(g => g.Id == id);
            return Task.CompletedTask;
        }
    }

    private sealed class InMemoryCommitmentSuggestionRepository : ICommitmentSuggestionRepository
    {
        private readonly Dictionary<Guid, CommitmentSuggestion> _items = [];

        public Task<CommitmentSuggestion?> GetByCommitmentIdAsync(Guid commitmentId, CancellationToken ct = default) =>
            Task.FromResult(_items.GetValueOrDefault(commitmentId));

        public Task UpsertAsync(CommitmentSuggestion suggestion, CancellationToken ct = default)
        {
            _items[suggestion.CommitmentId] = suggestion;
            return Task.CompletedTask;
        }

        public Task DeleteAsync(Guid commitmentId, CancellationToken ct = default)
        {
            _items.Remove(commitmentId);
            return Task.CompletedTask;
        }
    }
}
