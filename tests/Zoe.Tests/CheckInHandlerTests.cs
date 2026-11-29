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

public class CheckInHandlerTests
{
    private static readonly TimeZoneInfo Zone = LocalDayTests.CreateDstZone();

    // 2026-06-15 is a Monday; 2026-06-19 a Friday (all in DST).
    private static readonly DateOnly Monday = new(2026, 6, 15);
    private static readonly DateOnly Tuesday = new(2026, 6, 16);
    private static readonly DateOnly Friday = new(2026, 6, 19);
    private static readonly DateOnly NextMonday = new(2026, 6, 22);

    private readonly UserSettings _settings = new()
    {
        CheckInDays = CheckInDays.Weekdays,
        MorningCheckInTime = new TimeOnly(8, 30),
        EveningCheckInTime = new TimeOnly(18, 0)
    };

    private readonly FakeTimeProvider _clock = new();
    private readonly InMemoryCommitmentRepository _repository = new();
    private readonly RecordingPromptService _prompts = new();
    private readonly CommitmentService _service;

    public CheckInHandlerTests()
    {
        _clock.SetLocalTimeZone(Zone);
        SetNow(Tuesday, new TimeOnly(8, 30));
        _service = new CommitmentService(_repository, new CapturingEventBus(), _clock);
    }

    // ---- CheckInSchedule ----------------------------------------------------------------------

    [Theory]
    [InlineData(2026, 6, 15, CheckInDays.Weekdays, 2026, 6, 16)] // Monday -> Tuesday
    [InlineData(2026, 6, 19, CheckInDays.Weekdays, 2026, 6, 22)] // Friday -> Monday
    [InlineData(2026, 6, 20, CheckInDays.Weekdays, 2026, 6, 22)] // Saturday -> Monday
    [InlineData(2026, 6, 19, CheckInDays.Everyday, 2026, 6, 20)] // Friday -> Saturday
    [InlineData(2026, 6, 15, CheckInDays.Monday, 2026, 6, 22)]   // a week later
    [InlineData(2026, 6, 15, CheckInDays.None, 2026, 6, 16)]     // no days: the next day
    public void NextCheckInDay_IsTheFirstCheckInDayAfterTheDate(
        int year, int month, int day, CheckInDays days, int nextYear, int nextMonth, int nextDay)
    {
        var settings = new UserSettings { CheckInDays = days };

        Assert.Equal(
            new DateOnly(nextYear, nextMonth, nextDay),
            CheckInSchedule.NextCheckInDay(settings, new DateOnly(year, month, day)));
    }

    [Fact]
    public void PreviousCheckInDay_SkipsDaysOffAndIsNullWithNoDays()
    {
        Assert.Equal(Friday, CheckInSchedule.PreviousCheckInDay(_settings, NextMonday));
        Assert.Equal(Monday, CheckInSchedule.PreviousCheckInDay(_settings, Tuesday));
        Assert.Null(CheckInSchedule.PreviousCheckInDay(new UserSettings { CheckInDays = CheckInDays.None }, Tuesday));
    }

    // ---- Morning: the prompt ------------------------------------------------------------------

    [Fact]
    public async Task Morning_ShowsThePromptWithYesterdaysOutcome()
    {
        var yesterday = await CommitAsync("Write the report", Monday, CommitmentSource.MorningCheckIn);
        await _service.RecordOutcomeAsync(yesterday.Id, CommitmentStatus.Kept);

        await MorningHandler().RunAsync(Tuesday);

        var prompt = Assert.Single(_prompts.Shown);
        Assert.Equal("checkin.morning", prompt.Kind);
        Assert.Equal("2026-06-16", prompt.ReferenceId);
        Assert.Equal("Good morning", prompt.Title);
        Assert.Equal(["Yesterday: kept — Write the report", "What's the one thing today?"], prompt.BodyLines);
        Assert.Equal(
            [new PromptButton("commit", "Commit"), new PromptButton("skip", "Skip today")],
            prompt.Buttons);
        Assert.Equal("One thing, in a few words", prompt.TextBoxPlaceholder);
    }

    [Theory]
    [InlineData(CommitmentStatus.Kept, "kept")]
    [InlineData(CommitmentStatus.Partial, "partly")]
    [InlineData(CommitmentStatus.Missed, "missed")]
    [InlineData(CommitmentStatus.NoAnswer, "no answer")]
    [InlineData(CommitmentStatus.Renegotiated, "moved")]
    public async Task Morning_DescribesEachOutcome(CommitmentStatus status, string word)
    {
        var yesterday = await CommitAsync("Call the bank", Monday, CommitmentSource.MorningCheckIn);
        if (status == CommitmentStatus.Renegotiated)
        {
            // Moved past today, so today still has no morning commitment.
            var wednesday = Tuesday.AddDays(1);
            await _service.RenegotiateAsync(yesterday.Id, wednesday, DueAt(wednesday));
        }
        else
        {
            await _service.RecordOutcomeAsync(yesterday.Id, status);
        }

        await MorningHandler().RunAsync(Tuesday);

        Assert.Equal($"Yesterday: {word} — Call the bank", Assert.Single(_prompts.Shown).BodyLines[0]);
    }

    [Fact]
    public async Task Morning_AfterAWeekend_NamesThePreviousCheckInDay()
    {
        SetNow(NextMonday, new TimeOnly(8, 30));
        var friday = await CommitAsync("Ship the release", Friday, CommitmentSource.MorningCheckIn);
        await _service.RecordOutcomeAsync(friday.Id, CommitmentStatus.Missed);

        await MorningHandler().RunAsync(NextMonday);

        Assert.Equal("Friday: missed — Ship the release", Assert.Single(_prompts.Shown).BodyLines[0]);
    }

    [Fact]
    public async Task Morning_WithNoResolvedCommitmentYesterday_OnlyAsksTheQuestion()
    {
        await CommitAsync("Still open", Monday, CommitmentSource.MorningCheckIn);

        await MorningHandler().RunAsync(Tuesday);

        var morningPrompt = Assert.Single(_prompts.Shown, prompt => prompt.Kind == "checkin.morning");
        Assert.Equal(["What's the one thing today?"], morningPrompt.BodyLines);
    }

    [Theory]
    [InlineData(CommitmentSource.MorningCheckIn)]
    [InlineData(CommitmentSource.Manual)]
    public async Task Morning_ShowsNoPromptWhenTodayAlreadyHasACommitment(CommitmentSource source)
    {
        await CommitAsync("Already decided", Tuesday, source);

        await MorningHandler().RunAsync(Tuesday);

        Assert.Empty(_prompts.Shown);
    }

    [Fact]
    public async Task Morning_StillAsksWhenTodaysOnlyCommitmentCameFromLastNight()
    {
        await CommitAsync("Promised last night", Tuesday, CommitmentSource.EveningCheckIn);

        await MorningHandler().RunAsync(Tuesday);

        Assert.Single(_prompts.Shown);
    }

    // ---- Morning: the answer ------------------------------------------------------------------

    [Fact]
    public async Task MorningAnswer_CommitCreatesOneCommitmentDueAtTheEveningCheckIn()
    {
        await MorningResponder().HandleAsync(Answer("checkin.morning", "2026-06-16", "commit", "  Finish the slides  "));

        var commitment = Assert.Single(await _repository.GetForDateAsync(Tuesday));
        Assert.Equal("Finish the slides", commitment.Text);
        Assert.Equal(CommitmentSource.MorningCheckIn, commitment.Source);
        Assert.Equal(LocalDay.At(Tuesday, new TimeOnly(18, 0), Zone), commitment.DueAt);
        Assert.Equal(CommitmentStatus.Open, commitment.Status);
    }

    [Fact]
    public async Task MorningAnswer_DuplicateAnswersCreateNoSecondCommitment()
    {
        var responder = MorningResponder();

        await responder.HandleAsync(Answer("checkin.morning", "2026-06-16", "commit", "Finish the slides"));
        await responder.HandleAsync(Answer("checkin.morning", "2026-06-16", "commit", "Finish the slides"));
        await responder.HandleAsync(Answer("checkin.morning", "2026-06-16", "commit", "Something else"));

        Assert.Single(await _repository.GetForDateAsync(Tuesday));
    }

    [Theory]
    [InlineData("skip", "I'd rather not")]
    [InlineData(null, "clicked the toast body")]
    [InlineData("commit", "   ")]
    [InlineData("commit", null)]
    public async Task MorningAnswer_SkipBodyClickOrEmptyTextCreatesNothing(string? button, string? text)
    {
        await MorningResponder().HandleAsync(Answer("checkin.morning", "2026-06-16", button, text));

        Assert.Empty(await _repository.GetForDateAsync(Tuesday));
    }

    [Theory]
    [InlineData("2026-06-15")] // yesterday's toast answered today
    [InlineData("not-a-date")]
    public async Task MorningAnswer_StaleOrMalformedAnswersAreIgnored(string reference)
    {
        await MorningResponder().HandleAsync(Answer("checkin.morning", reference, "commit", "Late answer"));

        Assert.Empty(await _repository.GetRangeAsync(Monday, Tuesday));
    }

    // ---- Evening: the prompts -----------------------------------------------------------------

    [Fact]
    public async Task Evening_AsksAboutEachOpenCommitment()
    {
        SetNow(Tuesday, new TimeOnly(18, 0));
        var first = await CommitAsync("Finish the slides", Tuesday, CommitmentSource.MorningCheckIn);
        var second = await CommitAsync("Walk 30 minutes", Tuesday, CommitmentSource.Manual);
        var done = await CommitAsync("Already answered", Tuesday, CommitmentSource.EveningCheckIn);
        await _service.RecordOutcomeAsync(done.Id, CommitmentStatus.Kept);

        await EveningHandler().RunAsync(Tuesday);

        Assert.Equal(2, _prompts.Shown.Count);
        Assert.Equal([first.Id.ToString(), second.Id.ToString()], _prompts.Shown.Select(p => p.ReferenceId));

        var prompt = _prompts.Shown[0];
        Assert.Equal("checkin.evening", prompt.Kind);
        Assert.Equal("Evening check-in", prompt.Title);
        Assert.Equal(["Finish the slides", "Did you do it?"], prompt.BodyLines);
        Assert.Equal(
            [
                new PromptButton("kept", "Yes"),
                new PromptButton("partial", "Partly"),
                new PromptButton("missed", "No"),
                new PromptButton("moved", "Move it")
            ],
            prompt.Buttons);
        Assert.Equal("What got in the way? (optional)", prompt.TextBoxPlaceholder);
    }

    [Fact]
    public async Task Evening_WithNoCommitmentsToday_AsksAboutTomorrow()
    {
        await EveningHandler().RunAsync(Tuesday);

        var prompt = Assert.Single(_prompts.Shown);
        Assert.Equal("checkin.evening.none", prompt.Kind);
        Assert.Equal("2026-06-16", prompt.ReferenceId);
        Assert.Equal(["Anything you want to commit to for tomorrow?"], prompt.BodyLines);
        Assert.Equal(
            [new PromptButton("commit", "Commit"), new PromptButton("notnow", "Not now")],
            prompt.Buttons);
        Assert.NotNull(prompt.TextBoxPlaceholder);
    }

    [Fact]
    public async Task Evening_WhenEverythingIsAlreadyAnswered_ShowsNothing()
    {
        var done = await CommitAsync("Answered early", Tuesday, CommitmentSource.MorningCheckIn);
        await _service.RecordOutcomeAsync(done.Id, CommitmentStatus.Partial);

        await EveningHandler().RunAsync(Tuesday);

        Assert.Empty(_prompts.Shown);
    }

    // ---- Evening: the answers -----------------------------------------------------------------

    [Theory]
    [InlineData("kept", CommitmentStatus.Kept)]
    [InlineData("partial", CommitmentStatus.Partial)]
    [InlineData("missed", CommitmentStatus.Missed)]
    public async Task EveningAnswer_EachButtonRecordsTheOutcomeAndReason(string button, CommitmentStatus expected)
    {
        var commitment = await CommitAsync("Finish the slides", Tuesday, CommitmentSource.MorningCheckIn);

        await EveningResponder().HandleAsync(Answer("checkin.evening", commitment.Id.ToString(), button, " Meetings ran long "));

        var stored = await _repository.GetByIdAsync(commitment.Id);
        Assert.Equal(expected, stored!.Status);
        Assert.Equal("Meetings ran long", stored.OutcomeReason);
        Assert.Equal(_clock.GetUtcNow(), stored.OutcomeAt);
    }

    [Fact]
    public async Task EveningAnswer_WithoutTextRecordsNoReason()
    {
        var commitment = await CommitAsync("Finish the slides", Tuesday, CommitmentSource.MorningCheckIn);

        await EveningResponder().HandleAsync(Answer("checkin.evening", commitment.Id.ToString(), "kept", "  "));

        var stored = await _repository.GetByIdAsync(commitment.Id);
        Assert.Equal(CommitmentStatus.Kept, stored!.Status);
        Assert.Null(stored.OutcomeReason);
    }

    [Fact]
    public async Task EveningAnswer_StaleOrDuplicateAnswersChangeNothing()
    {
        var commitment = await CommitAsync("Finish the slides", Tuesday, CommitmentSource.MorningCheckIn);
        var responder = EveningResponder();
        await responder.HandleAsync(Answer("checkin.evening", commitment.Id.ToString(), "kept", "Done early"));
        var afterFirst = await _repository.GetByIdAsync(commitment.Id);
        var countAfterFirst = (await _repository.GetRangeAsync(Monday, NextMonday)).Count;

        _clock.Advance(TimeSpan.FromMinutes(5));
        await responder.HandleAsync(Answer("checkin.evening", commitment.Id.ToString(), "missed", "Changed my mind"));
        await responder.HandleAsync(Answer("checkin.evening", commitment.Id.ToString(), "moved", "Move it"));
        await responder.HandleAsync(Answer("checkin.evening", Guid.NewGuid().ToString(), "kept", null));
        await responder.HandleAsync(Answer("checkin.evening", "not-a-guid", "kept", null));

        var afterAll = await _repository.GetByIdAsync(commitment.Id);
        Assert.Equal(CommitmentStatus.Kept, afterAll!.Status);
        Assert.Equal("Done early", afterAll.OutcomeReason);
        Assert.Equal(afterFirst!.OutcomeAt, afterAll.OutcomeAt);
        Assert.Equal(countAfterFirst, (await _repository.GetRangeAsync(Monday, NextMonday)).Count);
    }

    [Fact]
    public async Task EveningAnswer_BodyClickChangesNothing()
    {
        var commitment = await CommitAsync("Finish the slides", Tuesday, CommitmentSource.MorningCheckIn);

        await EveningResponder().HandleAsync(Answer("checkin.evening", commitment.Id.ToString(), null, "typed something"));

        Assert.Equal(CommitmentStatus.Open, (await _repository.GetByIdAsync(commitment.Id))!.Status);
    }

    [Fact]
    public async Task EveningAnswer_MoveItOnAFriday_CreatesALinkedSuccessorOnMonday()
    {
        SetNow(Friday, new TimeOnly(18, 5));
        var commitment = await CommitAsync("Ship the release", Friday, CommitmentSource.MorningCheckIn);

        await EveningResponder().HandleAsync(Answer("checkin.evening", commitment.Id.ToString(), "moved", "Waiting on review"));

        var old = await _repository.GetByIdAsync(commitment.Id);
        Assert.Equal(CommitmentStatus.Renegotiated, old!.Status);
        Assert.Equal("Waiting on review", old.OutcomeReason);

        var successor = Assert.Single(await _repository.GetForDateAsync(NextMonday));
        Assert.Equal(successor.Id, old.RenegotiatedToId);
        Assert.Equal(commitment.Id, successor.RenegotiatedFromId);
        Assert.Equal("Ship the release", successor.Text);
        Assert.Equal(CommitmentStatus.Open, successor.Status);
        Assert.Equal(LocalDay.At(NextMonday, new TimeOnly(18, 0), Zone), successor.DueAt);
    }

    // ---- Evening: "anything for tomorrow?" ----------------------------------------------------

    [Fact]
    public async Task NothingTodayAnswer_CreatesTomorrowsCommitmentExactlyOnce()
    {
        SetNow(Tuesday, new TimeOnly(18, 5));
        var responder = NothingTodayResponder();

        await responder.HandleAsync(Answer("checkin.evening.none", "2026-06-16", "commit", " Plan the sprint "));
        await responder.HandleAsync(Answer("checkin.evening.none", "2026-06-16", "commit", "plan the sprint"));

        var tomorrow = Assert.Single(await _repository.GetForDateAsync(new DateOnly(2026, 6, 17)));
        Assert.Equal("Plan the sprint", tomorrow.Text);
        Assert.Equal(CommitmentSource.EveningCheckIn, tomorrow.Source);
        Assert.Equal(LocalDay.At(new DateOnly(2026, 6, 17), new TimeOnly(18, 0), Zone), tomorrow.DueAt);
    }

    [Fact]
    public async Task NothingTodayAnswer_OnAFriday_CommitsForMonday()
    {
        await NothingTodayResponder().HandleAsync(Answer("checkin.evening.none", "2026-06-19", "commit", "Plan the sprint"));

        Assert.Single(await _repository.GetForDateAsync(NextMonday));
    }

    [Theory]
    [InlineData("notnow", "Plan the sprint")]
    [InlineData("commit", "")]
    [InlineData(null, "Plan the sprint")]
    public async Task NothingTodayAnswer_NotNowOrEmptyCreatesNothing(string? button, string? text)
    {
        await NothingTodayResponder().HandleAsync(Answer("checkin.evening.none", "2026-06-16", button, text));

        Assert.Empty(await _repository.GetRangeAsync(Monday, NextMonday));
    }

    // ---- Wiring -------------------------------------------------------------------------------

    [Fact]
    public async Task AddZoeInfrastructure_RegistersTheHandlersSoDispatchedAnswersCreateCommitments()
    {
        var databasePath = Path.Combine(Path.GetTempPath(), $"zoe-checkin-handlers-{Guid.NewGuid():N}.db");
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
            await using var provider = services.BuildServiceProvider();
            await provider.MigrateZoeDatabaseAsync();

            using (var scope = provider.CreateScope())
            {
                var kinds = scope.ServiceProvider.GetServices<ICheckInHandler>().Select(h => h.Kind).ToList();
                Assert.Contains(CheckInKind.Morning, kinds);
                Assert.Contains(CheckInKind.Evening, kinds);
                var responseKinds = scope.ServiceProvider.GetServices<IPromptResponseHandler>().Select(h => h.Kind).ToList();
                Assert.Contains("checkin.morning", responseKinds);
                Assert.Contains("checkin.evening", responseKinds);
                Assert.Contains("checkin.evening.none", responseKinds);
                Assert.Contains("checkin.oneline", responseKinds);
            }

            var dispatcher = provider.GetRequiredService<IPromptDispatcher>();
            await dispatcher.DispatchAsync(Answer("checkin.morning", "2026-06-16", "commit", "Finish the slides"));

            var stored = await provider.GetRequiredService<ICommitmentRepository>().GetForDateAsync(Tuesday);
            Assert.Equal("Finish the slides", Assert.Single(stored).Text);
        }
        finally
        {
            TestDatabase.Delete(databasePath);
        }
    }

    // ---- Helpers ------------------------------------------------------------------------------

    private void SetNow(DateOnly date, TimeOnly time) => _clock.SetUtcNow(LocalDay.At(date, time, Zone));

    private DateTimeOffset DueAt(DateOnly date) =>
        CheckInSchedule.ScheduledAt(_settings, CheckInKind.Evening, date, Zone);

    private Task<Commitment> CommitAsync(string text, DateOnly date, CommitmentSource source) =>
        _service.CreateAsync(text, date, DueAt(date), source);

    private PromptResponse Answer(string kind, string reference, string? button, string? text) =>
        new(kind, reference, button, text, _clock.GetUtcNow());

    private FixedSettingsRepository Settings() => new(_settings);

    private MorningCheckInHandler MorningHandler() =>
        new(_repository, Settings(), new FixedCheckInDayService(CheckInDayStatus.NotShown), _prompts);

    private EveningCheckInHandler EveningHandler() => new(_repository, _prompts);

    private MorningCheckInResponseHandler MorningResponder() =>
        new(_service, _repository, Settings(), _clock, NullLogger<MorningCheckInResponseHandler>.Instance);

    private EveningCheckInResponseHandler EveningResponder() =>
        new(_service, _repository, Settings(), _clock, NullLogger<EveningCheckInResponseHandler>.Instance);

    private EveningNoneResponseHandler NothingTodayResponder() =>
        new(_service, _repository, Settings(), _clock, NullLogger<EveningNoneResponseHandler>.Instance);
}

internal sealed class RecordingPromptService : IPromptService
{
    public List<PromptRequest> Shown { get; } = [];

    public Task ShowAsync(PromptRequest request, CancellationToken ct = default)
    {
        Shown.Add(request);
        return Task.CompletedTask;
    }
}

internal sealed class FixedSettingsRepository : ISettingsRepository
{
    private UserSettings _settings;

    public FixedSettingsRepository(UserSettings settings) => _settings = settings;

    public Task<UserSettings?> GetAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<UserSettings?>(_settings);

    public Task SaveAsync(UserSettings settings, CancellationToken cancellationToken = default)
    {
        _settings = settings;
        return Task.CompletedTask;
    }
}

internal sealed class InMemoryCommitmentRepository : ICommitmentRepository
{
    private readonly List<Commitment> _commitments = [];

    public Task<Commitment?> GetByIdAsync(Guid id, CancellationToken ct = default) =>
        Task.FromResult(_commitments.FirstOrDefault(commitment => commitment.Id == id));

    public Task<IReadOnlyList<Commitment>> GetForDateAsync(DateOnly localDate, CancellationToken ct = default) =>
        GetRangeAsync(localDate, localDate, ct);

    public Task<IReadOnlyList<Commitment>> GetRangeAsync(DateOnly from, DateOnly to, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<Commitment>>(_commitments
            .Where(commitment => commitment.LocalDate >= from && commitment.LocalDate <= to)
            .OrderBy(commitment => commitment.LocalDate)
            .ThenBy(commitment => commitment.CreatedAt)
            .ToList());

    public Task<IReadOnlyList<Commitment>> GetOpenAsync(DateOnly? onOrBefore = null, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<Commitment>>(_commitments
            .Where(commitment => commitment.Status == CommitmentStatus.Open &&
                                 (onOrBefore is null || commitment.LocalDate <= onOrBefore))
            .ToList());

    public Task AddAsync(Commitment commitment, CancellationToken ct = default)
    {
        _commitments.Add(commitment);
        return Task.CompletedTask;
    }

    public Task UpdateAsync(Commitment commitment, CancellationToken ct = default)
    {
        var index = _commitments.FindIndex(existing => existing.Id == commitment.Id);
        _commitments[index] = commitment;
        return Task.CompletedTask;
    }

    public async Task ReplaceAsync(Commitment updatedOld, Commitment successor, CancellationToken ct = default)
    {
        await UpdateAsync(updatedOld, ct);
        await AddAsync(successor, ct);
    }

    public Task<IReadOnlyList<Commitment>> SearchAsync(string text, int limit = 50, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text) || limit <= 0)
        {
            return Task.FromResult<IReadOnlyList<Commitment>>([]);
        }

        IReadOnlyList<Commitment> result = _commitments
            .Where(c =>
                c.Text.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                (c.OutcomeReason?.Contains(text, StringComparison.OrdinalIgnoreCase) ?? false))
            .OrderByDescending(c => c.LocalDate)
            .ThenByDescending(c => c.CreatedAt)
            .Take(limit)
            .ToList();
        return Task.FromResult(result);
    }
}

internal sealed class FixedCheckInDayService : ICheckInDayService
{
    private readonly Func<DateOnly, CheckInDayStatus> _resolver;

    public FixedCheckInDayService(CheckInDayStatus status)
        : this(_ => status)
    {
    }

    public FixedCheckInDayService(Func<DateOnly, CheckInDayStatus> resolver) => _resolver = resolver;

    public Task<CheckInDayStatus> GetStatusAsync(DateOnly localDate, CancellationToken ct = default) =>
        Task.FromResult(_resolver(localDate));

    public Task<IReadOnlyList<(DateOnly Date, CheckInDayStatus Status)>> GetRangeAsync(
        DateOnly from,
        DateOnly to,
        CancellationToken ct = default)
    {
        if (from > to)
        {
            return Task.FromResult<IReadOnlyList<(DateOnly Date, CheckInDayStatus Status)>>([]);
        }

        var list = new List<(DateOnly Date, CheckInDayStatus Status)>();
        for (var date = from; date <= to; date = date.AddDays(1))
        {
            list.Add((date, _resolver(date)));
        }

        return Task.FromResult<IReadOnlyList<(DateOnly Date, CheckInDayStatus Status)>>(list);
    }
}
