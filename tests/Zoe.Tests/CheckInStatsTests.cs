using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Zoe.Application.Interfaces;
using Zoe.Application.Services.CheckIns;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Domain.ValueObjects;
using Zoe.Infrastructure.DependencyInjection;
using Zoe.Infrastructure.Services;
using ActivityEvent = Zoe.Domain.Entities.ActivityEvent;

namespace Zoe.Tests;

public class CheckInStatsTests : IAsyncLifetime
{
    private static readonly TimeZoneInfo DstZone = LocalDayTests.CreateDstZone();

    // 2026-06-15 is a Monday in DST (UTC-4).
    private static readonly DateOnly Monday = new(2026, 6, 15);
    private static readonly DateOnly Tuesday = new(2026, 6, 16);
    private static readonly DateOnly Wednesday = new(2026, 6, 17);
    private static readonly DateOnly Thursday = new(2026, 6, 18);
    private static readonly DateOnly Friday = new(2026, 6, 19);
    private static readonly DateOnly Saturday = new(2026, 6, 20);
    private static readonly DateOnly Sunday = new(2026, 6, 21);
    private static readonly DateOnly NextMonday = new(2026, 6, 22);

    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"zoe-stats-{Guid.NewGuid():N}.db");

    public async Task InitializeAsync()
    {
        var clock = CreateClock(Monday, new TimeOnly(9, 0));
        await using var provider = BuildProvider(clock);
        await provider.MigrateZoeDatabaseAsync();
    }

    public Task DisposeAsync()
    {
        TestDatabase.Delete(_databasePath);
        return Task.CompletedTask;
    }

    // ---- Streak acceptance criteria -----------------------------------------------------------

    [Fact]
    public async Task Streak_RunOfAnsweredDaysCountsCorrectly()
    {
        var days = new FakeCheckInDayService(new Dictionary<DateOnly, CheckInDayStatus>
        {
            [Monday] = CheckInDayStatus.Answered,
            [Tuesday] = CheckInDayStatus.Answered,
            [Wednesday] = CheckInDayStatus.Answered,
            [Thursday] = CheckInDayStatus.Answered,
            [Friday] = CheckInDayStatus.Answered
        });
        var stats = new CheckInStatsService(days, new FakeCommitmentRepository());

        var streak = await stats.GetStreakAsync(Friday);

        Assert.Equal(new StreakInfo(Days: 5, AtRisk: false), streak);
    }

    [Fact]
    public async Task Streak_OneSilentDayIsToleratedAndMarksAtRiskWhenMostRecent()
    {
        var days = new FakeCheckInDayService(new Dictionary<DateOnly, CheckInDayStatus>
        {
            [Monday] = CheckInDayStatus.Answered,
            [Tuesday] = CheckInDayStatus.Answered,
            [Wednesday] = CheckInDayStatus.Silent,
            [Thursday] = CheckInDayStatus.NotShown
        });
        var stats = new CheckInStatsService(days, new FakeCommitmentRepository());

        // Thursday not yet answered -> most recent counted day is Wednesday (Silent) -> AtRisk = true.
        var atRisk = await stats.GetStreakAsync(Thursday);
        Assert.Equal(new StreakInfo(Days: 2, AtRisk: true), atRisk);

        // Once Thursday is answered, the single silent Wednesday is tolerated and AtRisk clears.
        days.Set(Thursday, CheckInDayStatus.Answered);
        var recovered = await stats.GetStreakAsync(Thursday);
        Assert.Equal(new StreakInfo(Days: 3, AtRisk: false), recovered);
    }

    [Fact]
    public async Task Streak_TwoSilentDaysInARowEndTheStreak()
    {
        var days = new FakeCheckInDayService(new Dictionary<DateOnly, CheckInDayStatus>
        {
            [Monday] = CheckInDayStatus.Answered,
            [Tuesday] = CheckInDayStatus.Answered,
            [Wednesday] = CheckInDayStatus.Silent,
            [Thursday] = CheckInDayStatus.Silent,
            [Friday] = CheckInDayStatus.NotShown
        });
        var stats = new CheckInStatsService(days, new FakeCommitmentRepository());

        // Two silent days (Wed, Thu) end the run before reaching Mon/Tue.
        Assert.Equal(new StreakInfo(Days: 0, AtRisk: false), await stats.GetStreakAsync(Friday));

        // Answering Friday starts a fresh 1-day streak and still stops at Thu + Wed.
        days.Set(Friday, CheckInDayStatus.Answered);
        Assert.Equal(new StreakInfo(Days: 1, AtRisk: false), await stats.GetStreakAsync(Friday));

        // Two silent days separated only by NotScheduled (weekend) also end the streak.
        var acrossWeekend = new FakeCheckInDayService(new Dictionary<DateOnly, CheckInDayStatus>
        {
            [Thursday] = CheckInDayStatus.Answered,
            [Friday] = CheckInDayStatus.Silent,
            [Saturday] = CheckInDayStatus.NotScheduled,
            [Sunday] = CheckInDayStatus.NotScheduled,
            [NextMonday] = CheckInDayStatus.Silent,
            [NextMonday.AddDays(1)] = CheckInDayStatus.NotShown
        });
        var weekendStats = new CheckInStatsService(acrossWeekend, new FakeCommitmentRepository());

        Assert.Equal(new StreakInfo(Days: 0, AtRisk: false), await weekendStats.GetStreakAsync(NextMonday.AddDays(1)));
    }

    [Fact]
    public async Task Streak_NotShownAndNotScheduledDaysHaveNoEffect()
    {
        var days = new FakeCheckInDayService(new Dictionary<DateOnly, CheckInDayStatus>
        {
            [Monday] = CheckInDayStatus.Answered,
            [Tuesday] = CheckInDayStatus.NotShown,
            [Wednesday] = CheckInDayStatus.Answered,
            [Thursday] = CheckInDayStatus.Silent,
            [Friday] = CheckInDayStatus.NotShown,
            [Saturday] = CheckInDayStatus.NotScheduled,
            [Sunday] = CheckInDayStatus.NotScheduled,
            [NextMonday] = CheckInDayStatus.NotShown
        });
        var stats = new CheckInStatsService(days, new FakeCommitmentRepository());

        // Skipping NotShown (Mon, Fri, Tue) and NotScheduled (Sat, Sun):
        // most recent counted day is Thursday (Silent), followed by Wed (Answered) and Mon (Answered).
        Assert.Equal(new StreakInfo(Days: 2, AtRisk: true), await stats.GetStreakAsync(NextMonday));

        // Answering NextMonday recovers the streak across the intervening NotShown/NotScheduled days.
        days.Set(NextMonday, CheckInDayStatus.Answered);
        Assert.Equal(new StreakInfo(Days: 3, AtRisk: false), await stats.GetStreakAsync(NextMonday));
    }

    [Fact]
    public async Task Streak_HonestMissedAnswerCountsTowardStreak()
    {
        var clock = CreateClock(Monday, new TimeOnly(9, 0));
        await using var provider = BuildProvider(clock);

        await using (var scope = provider.CreateAsyncScope())
        {
            var commitments = scope.ServiceProvider.GetRequiredService<ICommitmentService>();

            // Monday: kept commitment.
            var mon = await commitments.CreateAsync("Ship feature", Monday, At(Monday, 18, 0), CommitmentSource.MorningCheckIn);
            clock.SetUtcNow(At(Monday, 18, 5));
            await commitments.RecordOutcomeAsync(mon.Id, CommitmentStatus.Kept);

            // Tuesday: honest "Missed" answer (even without creating a commitment on Tuesday).
            var tue = await commitments.CreateAsync("Write docs", Tuesday, At(Tuesday, 18, 0), CommitmentSource.Manual);
            clock.SetUtcNow(At(Tuesday, 18, 10));
            await commitments.RecordOutcomeAsync(tue.Id, CommitmentStatus.Missed, "Got pulled into incident");
        }

        // Wednesday: only an honest Missed resolution (commitment was created earlier via repo directly).
        var wedCommitment = new Commitment
        {
            Text = "Review PR",
            LocalDate = Wednesday,
            DueAt = At(Wednesday, 18, 0),
            Source = CommitmentSource.EveningCheckIn,
            Status = CommitmentStatus.Open,
            CreatedAt = At(Tuesday, 18, 15)
        };
        await provider.GetRequiredService<ICommitmentRepository>().AddAsync(wedCommitment);

        clock.SetUtcNow(At(Wednesday, 18, 15));
        await using (var scope = provider.CreateAsyncScope())
        {
            var commitments = scope.ServiceProvider.GetRequiredService<ICommitmentService>();
            await commitments.RecordOutcomeAsync(wedCommitment.Id, CommitmentStatus.Missed, "Ran out of energy");
        }

        await using var readScope = provider.CreateAsyncScope();
        var stats = readScope.ServiceProvider.GetRequiredService<ICheckInStatsService>();

        // All three days count toward the streak despite two honest Missed outcomes.
        var streak = await stats.GetStreakAsync(Wednesday);
        Assert.Equal(new StreakInfo(Days: 3, AtRisk: false), streak);

        // Kept rate measures success separately: 1 kept out of 3 resolved.
        var keptRate = await stats.GetKeptRateAsync(Wednesday, 7);
        Assert.Equal(3, keptRate.Resolved);
        Assert.Equal(1, keptRate.Kept);
        Assert.Equal(0, keptRate.Partial);
        Assert.Equal(1d / 3d, keptRate.Rate, precision: 6);
    }

    [Fact]
    public async Task Streak_TodayNotYetAnsweredNeitherCountsNorBreaksStreak()
    {
        var days = new FakeCheckInDayService(new Dictionary<DateOnly, CheckInDayStatus>
        {
            [Monday] = CheckInDayStatus.Answered,
            [Tuesday] = CheckInDayStatus.Answered,
            [Wednesday] = CheckInDayStatus.NotShown
        });
        var stats = new CheckInStatsService(days, new FakeCommitmentRepository());

        // Today is NotShown -> counts Mon + Tue, does not add today.
        Assert.Equal(new StreakInfo(Days: 2, AtRisk: false), await stats.GetStreakAsync(Wednesday));

        // Today is Silent (prompt shown, not answered yet) -> still does not break or mark at risk.
        days.Set(Wednesday, CheckInDayStatus.Silent);
        Assert.Equal(new StreakInfo(Days: 2, AtRisk: false), await stats.GetStreakAsync(Wednesday));

        // Yesterday Silent AND today Silent (not yet answered) -> today's Silent must NOT combine with
        // yesterday's Silent to break the streak; streak stays at 1 and is AtRisk.
        days.Set(Tuesday, CheckInDayStatus.Silent);
        Assert.Equal(new StreakInfo(Days: 1, AtRisk: true), await stats.GetStreakAsync(Wednesday));
    }

    [Fact]
    public async Task Streak_EmptyOrOnlySilentHistoryReturnsZeroAndNotAtRisk()
    {
        var emptyStats = new CheckInStatsService(new FakeCheckInDayService(), new FakeCommitmentRepository());
        Assert.Equal(new StreakInfo(Days: 0, AtRisk: false), await emptyStats.GetStreakAsync(Friday));

        var singleSilent = new FakeCheckInDayService(new Dictionary<DateOnly, CheckInDayStatus>
        {
            [Thursday] = CheckInDayStatus.Silent,
            [Friday] = CheckInDayStatus.NotShown
        });
        var singleSilentStats = new CheckInStatsService(singleSilent, new FakeCommitmentRepository());
        Assert.Equal(new StreakInfo(Days: 0, AtRisk: false), await singleSilentStats.GetStreakAsync(Friday));
    }

    [Fact]
    public async Task Streak_LongRunAcrossChunkBoundaryCountsAccurately()
    {
        var statuses = new Dictionary<DateOnly, CheckInDayStatus>();
        var today = new DateOnly(2026, 6, 15);
        for (var i = 0; i < 75; i++)
        {
            statuses[today.AddDays(-i)] = CheckInDayStatus.Answered;
        }

        // Two silent days just before the 75-day run, and an older answered day beyond them.
        statuses[today.AddDays(-75)] = CheckInDayStatus.Silent;
        statuses[today.AddDays(-76)] = CheckInDayStatus.Silent;
        statuses[today.AddDays(-77)] = CheckInDayStatus.Answered;

        var stats = new CheckInStatsService(new FakeCheckInDayService(statuses), new FakeCommitmentRepository());

        Assert.Equal(new StreakInfo(Days: 75, AtRisk: false), await stats.GetStreakAsync(today));
    }

    // ---- Kept-rate acceptance criteria --------------------------------------------------------

    [Fact]
    public async Task KeptRate_ComputesFormulaAndExcludesOpenRenegotiatedAndNoAnswer()
    {
        var commitments = new FakeCommitmentRepository(
        [
            MakeCommitment(Monday, CommitmentStatus.Kept),
            MakeCommitment(Tuesday, CommitmentStatus.Kept),
            MakeCommitment(Wednesday, CommitmentStatus.Partial),
            MakeCommitment(Thursday, CommitmentStatus.Missed),
            MakeCommitment(Thursday, CommitmentStatus.Open),
            MakeCommitment(Friday, CommitmentStatus.Renegotiated),
            MakeCommitment(Friday, CommitmentStatus.NoAnswer)
        ]);
        var stats = new CheckInStatsService(new FakeCheckInDayService(), commitments);

        var rate = await stats.GetKeptRateAsync(Friday, 7);

        Assert.Equal(4, rate.Resolved);
        Assert.Equal(2, rate.Kept);
        Assert.Equal(1, rate.Partial);
        Assert.Equal(0.625d, rate.Rate, precision: 6);
    }

    [Fact]
    public async Task KeptRate_RespectsHalfOpenDateWindowBoundary()
    {
        // today = 2026-06-15, days = 7 -> LocalDate in (2026-06-08, 2026-06-15] == [2026-06-09, 2026-06-15].
        var commitments = new FakeCommitmentRepository(
        [
            MakeCommitment(new DateOnly(2026, 6, 8), CommitmentStatus.Missed), // excluded: exact today - 7
            MakeCommitment(new DateOnly(2026, 6, 9), CommitmentStatus.Kept),   // included: earliest in window
            MakeCommitment(new DateOnly(2026, 6, 15), CommitmentStatus.Partial), // included: today
            MakeCommitment(new DateOnly(2026, 6, 16), CommitmentStatus.Missed) // excluded: after today
        ]);
        var stats = new CheckInStatsService(new FakeCheckInDayService(), commitments);

        var rate = await stats.GetKeptRateAsync(new DateOnly(2026, 6, 15), 7);

        Assert.Equal(2, rate.Resolved);
        Assert.Equal(1, rate.Kept);
        Assert.Equal(1, rate.Partial);
        Assert.Equal(0.75d, rate.Rate, precision: 6);
    }

    [Fact]
    public async Task KeptRate_ReturnsZeroWhenNothingResolvedOrDaysNonPositive()
    {
        var emptyStats = new CheckInStatsService(new FakeCheckInDayService(), new FakeCommitmentRepository());
        Assert.Equal(new KeptRate(0, 0, 0, 0d), await emptyStats.GetKeptRateAsync(Friday, 7));

        var excludedOnly = new FakeCommitmentRepository(
        [
            MakeCommitment(Monday, CommitmentStatus.Open),
            MakeCommitment(Tuesday, CommitmentStatus.Renegotiated),
            MakeCommitment(Wednesday, CommitmentStatus.NoAnswer)
        ]);
        var excludedStats = new CheckInStatsService(new FakeCheckInDayService(), excludedOnly);
        Assert.Equal(new KeptRate(0, 0, 0, 0d), await excludedStats.GetKeptRateAsync(Friday, 7));

        var keptRepo = new FakeCommitmentRepository([MakeCommitment(Friday, CommitmentStatus.Kept)]);
        var keptStats = new CheckInStatsService(new FakeCheckInDayService(), keptRepo);
        Assert.Equal(new KeptRate(0, 0, 0, 0d), await keptStats.GetKeptRateAsync(Friday, 0));
        Assert.Equal(new KeptRate(0, 0, 0, 0d), await keptStats.GetKeptRateAsync(Friday, -5));
    }

    // ---- Tray tooltip formatter, event handler, and startup -----------------------------------

    [Fact]
    public void TrayStreakFormatter_FormatsTooltipAndHeader()
    {
        Assert.Null(TrayStreakFormatter.Format(new StreakInfo(0, AtRisk: false)));
        Assert.Null(TrayStreakFormatter.Format(new StreakInfo(0, AtRisk: true)));
        Assert.Equal("Streak 1 day", TrayStreakFormatter.Format(new StreakInfo(1, AtRisk: false)));
        Assert.Equal("Streak 1 day — check in today to keep it", TrayStreakFormatter.Format(new StreakInfo(1, AtRisk: true)));
        Assert.Equal("Streak 5 days", TrayStreakFormatter.Format(new StreakInfo(5, AtRisk: false)));
        Assert.Equal("Streak 5 days — check in today to keep it", TrayStreakFormatter.Format(new StreakInfo(5, AtRisk: true)));

        Assert.Equal(
            "Streak: 5 days · Kept (7 days): 80% · (30 days): 72%",
            TrayStreakFormatter.FormatHeader(
                new StreakInfo(5, AtRisk: false),
                new KeptRate(5, 4, 0, 0.8d),
                new KeptRate(25, 18, 0, 0.72d)));

        Assert.Equal(
            "Streak: 1 day (at risk) · Kept (7 days): — · (30 days): 0%",
            TrayStreakFormatter.FormatHeader(
                new StreakInfo(1, AtRisk: true),
                new KeptRate(0, 0, 0, 0d),
                new KeptRate(2, 0, 0, 0d)));
    }

    [Fact]
    public async Task TrayStreakEventHandler_IgnoresUnrelatedEventsAndUpdatesOnCheckInEvents()
    {
        var clock = CreateClock(Thursday, new TimeOnly(10, 0));
        var stats = new CountingStatsService(new StreakInfo(5, AtRisk: false));
        var tray = new RecordingTrayStatus();
        var handler = new TrayStreakEventHandler(stats, tray, clock, NullLogger<TrayStreakEventHandler>.Instance);

        // Hot-path / unrelated events must not query stats or touch the tray.
        await handler.HandleAsync(ActivityEvent.Create(EventType.WindowChanged, "WindowMonitor"));
        await handler.HandleAsync(ActivityEvent.Create(EventType.IdleStarted, "IdleMonitor"));
        await handler.HandleAsync(ActivityEvent.Create(EventType.IdleEnded, "IdleMonitor"));
        await handler.HandleAsync(ActivityEvent.Create(EventType.PromptShown, "PromptService"));
        await handler.HandleAsync(ActivityEvent.Create(EventType.CheckInFired, "CheckInScheduler"));

        Assert.Equal(0, stats.GetStreakCalls);
        Assert.Empty(tray.StatusLines);

        // CommitmentCreated updates tray.
        await handler.HandleAsync(ActivityEvent.Create(EventType.CommitmentCreated, "CommitmentService"));
        Assert.Equal(1, stats.GetStreakCalls);
        Assert.Equal(["Streak 5 days"], tray.StatusLines);

        // CommitmentResolved with AtRisk includes the nudge suffix.
        stats.NextStreak = new StreakInfo(5, AtRisk: true);
        await handler.HandleAsync(ActivityEvent.Create(EventType.CommitmentResolved, "CommitmentService"));
        Assert.Equal(2, stats.GetStreakCalls);
        Assert.Equal("Streak 5 days — check in today to keep it", tray.StatusLines[^1]);

        // PromptAnswered updates tray (and clears when streak is 0).
        stats.NextStreak = new StreakInfo(0, AtRisk: false);
        await handler.HandleAsync(ActivityEvent.Create(EventType.PromptAnswered, "PromptDispatcher"));
        Assert.Equal(3, stats.GetStreakCalls);
        Assert.Null(tray.StatusLines[^1]);
    }

    [Fact]
    public async Task TrayStreakStartupAndEventBus_UpdateTrayTooltipEndToEnd()
    {
        var clock = CreateClock(Wednesday, new TimeOnly(9, 0));
        var tray = new RecordingTrayStatus();
        await using var provider = BuildProvider(clock, tray);

        // Seed Monday = Answered (skipped prompt) and Tuesday = Silent (prompt shown, no answer).
        await using (var scope = provider.CreateAsyncScope())
        {
            var eventStore = scope.ServiceProvider.GetRequiredService<IEventStore>();
            await eventStore.AppendAsync(PromptShownEvent("checkin.morning", "2026-06-15", At(Monday, 9, 0)));
            await eventStore.AppendAsync(PromptAnsweredEvent("checkin.morning", "2026-06-15", "skip", At(Monday, 9, 5)));
            await eventStore.AppendAsync(PromptShownEvent("checkin.morning", "2026-06-16", At(Tuesday, 9, 0)));
        }

        // Startup hosted service sets the initial at-risk tooltip.
        var startupService = provider.GetServices<IHostedService>()
            .OfType<TrayStreakStartupService>()
            .Single();
        await startupService.StartAsync(CancellationToken.None);

        Assert.Equal("Streak 1 day — check in today to keep it", Assert.Single(tray.StatusLines));

        // Creating a commitment today publishes CommitmentCreated -> EventStoreHandler stores it first,
        // then TrayStreakEventHandler recomputes the streak and clears the at-risk warning.
        await using (var scope = provider.CreateAsyncScope())
        {
            var commitments = scope.ServiceProvider.GetRequiredService<ICommitmentService>();
            await commitments.CreateAsync("Finish check-in stats", Wednesday, At(Wednesday, 18, 0), CommitmentSource.MorningCheckIn);
        }

        Assert.Equal("Streak 2 days", tray.StatusLines[^1]);
    }

    // ---- Helpers ------------------------------------------------------------------------------

    private static DateTimeOffset At(DateOnly date, int hour, int minute) =>
        LocalDay.At(date, new TimeOnly(hour, minute), DstZone);

    private static FakeTimeProvider CreateClock(DateOnly date, TimeOnly time)
    {
        var clock = new FakeTimeProvider(LocalDay.At(date, time, DstZone));
        clock.SetLocalTimeZone(DstZone);
        return clock;
    }

    private ServiceProvider BuildProvider(TimeProvider clock, ITrayStatus? trayStatus = null)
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
        services.AddZoeCheckIns();

        if (trayStatus is not null)
        {
            services.AddSingleton(trayStatus);
        }

        return services.BuildServiceProvider();
    }

    private static Commitment MakeCommitment(DateOnly date, CommitmentStatus status) =>
        new()
        {
            Text = $"Task for {date:yyyy-MM-dd}",
            LocalDate = date,
            DueAt = At(date, 18, 0),
            Source = CommitmentSource.MorningCheckIn,
            Status = status,
            CreatedAt = At(date, 9, 0)
        };

    private static ActivityEvent PromptShownEvent(string kind, string referenceId, DateTimeOffset timestamp) =>
        ActivityEvent.Create(
            EventType.PromptShown,
            "PromptService",
            EventPayload.FromDictionary(new Dictionary<string, string>
            {
                ["kind"] = kind,
                ["referenceId"] = referenceId
            }),
            timestamp: timestamp);

    private static ActivityEvent PromptAnsweredEvent(
        string kind,
        string referenceId,
        string buttonId,
        DateTimeOffset timestamp) =>
        ActivityEvent.Create(
            EventType.PromptAnswered,
            "PromptDispatcher",
            EventPayload.FromDictionary(new Dictionary<string, string>
            {
                ["kind"] = kind,
                ["referenceId"] = referenceId,
                ["buttonId"] = buttonId,
                ["hasText"] = "false"
            }),
            timestamp: timestamp);

    private sealed class FakeCheckInDayService : ICheckInDayService
    {
        private readonly Dictionary<DateOnly, CheckInDayStatus> _statuses;

        public FakeCheckInDayService(Dictionary<DateOnly, CheckInDayStatus>? statuses = null)
        {
            _statuses = statuses is null ? [] : new Dictionary<DateOnly, CheckInDayStatus>(statuses);
        }

        public void Set(DateOnly date, CheckInDayStatus status) => _statuses[date] = status;

        public Task<CheckInDayStatus> GetStatusAsync(DateOnly localDate, CancellationToken ct = default) =>
            Task.FromResult(_statuses.GetValueOrDefault(localDate, CheckInDayStatus.NotShown));

        public Task<IReadOnlyList<(DateOnly Date, CheckInDayStatus Status)>> GetRangeAsync(
            DateOnly from,
            DateOnly to,
            CancellationToken ct = default)
        {
            if (from > to)
            {
                return Task.FromResult<IReadOnlyList<(DateOnly Date, CheckInDayStatus Status)>>([]);
            }

            var totalDays = to.DayNumber - from.DayNumber + 1;
            var results = new List<(DateOnly Date, CheckInDayStatus Status)>(totalDays);
            for (var i = 0; i < totalDays; i++)
            {
                var date = from.AddDays(i);
                results.Add((date, _statuses.GetValueOrDefault(date, CheckInDayStatus.NotShown)));
            }

            return Task.FromResult<IReadOnlyList<(DateOnly Date, CheckInDayStatus Status)>>(results);
        }
    }

    private sealed class FakeCommitmentRepository : ICommitmentRepository
    {
        private readonly List<Commitment> _items;

        public FakeCommitmentRepository(IEnumerable<Commitment>? items = null)
        {
            _items = items?.ToList() ?? [];
        }

        public Task<Commitment?> GetByIdAsync(Guid id, CancellationToken ct = default) =>
            Task.FromResult(_items.FirstOrDefault(c => c.Id == id));

        public Task<IReadOnlyList<Commitment>> GetForDateAsync(DateOnly localDate, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<Commitment>>(_items.Where(c => c.LocalDate == localDate).ToList());

        public Task<IReadOnlyList<Commitment>> GetRangeAsync(DateOnly from, DateOnly to, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<Commitment>>(
                _items.Where(c => c.LocalDate >= from && c.LocalDate <= to).ToList());

        public Task<IReadOnlyList<Commitment>> GetOpenAsync(DateOnly? onOrBefore = null, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<Commitment>>(
                _items.Where(c => c.Status == CommitmentStatus.Open && (!onOrBefore.HasValue || c.LocalDate <= onOrBefore.Value)).ToList());

        public Task AddAsync(Commitment commitment, CancellationToken ct = default)
        {
            _items.Add(commitment);
            return Task.CompletedTask;
        }

        public Task UpdateAsync(Commitment commitment, CancellationToken ct = default)
        {
            var idx = _items.FindIndex(c => c.Id == commitment.Id);
            if (idx >= 0)
            {
                _items[idx] = commitment;
            }

            return Task.CompletedTask;
        }

        public Task ReplaceAsync(Commitment updatedOld, Commitment successor, CancellationToken ct = default)
        {
            UpdateAsync(updatedOld, ct);
            _items.Add(successor);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<Commitment>> SearchAsync(string text, int limit = 50, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(text) || limit <= 0)
            {
                return Task.FromResult<IReadOnlyList<Commitment>>([]);
            }

            IReadOnlyList<Commitment> result = _items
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

    private sealed class CountingStatsService : ICheckInStatsService
    {
        public CountingStatsService(StreakInfo initialStreak)
        {
            NextStreak = initialStreak;
        }

        public StreakInfo NextStreak { get; set; }

        public int GetStreakCalls { get; private set; }

        public Task<StreakInfo> GetStreakAsync(DateOnly today, CancellationToken ct = default)
        {
            GetStreakCalls++;
            return Task.FromResult(NextStreak);
        }

        public Task<KeptRate> GetKeptRateAsync(DateOnly today, int days, CancellationToken ct = default) =>
            Task.FromResult(new KeptRate(0, 0, 0, 0d));
    }

    private sealed class RecordingTrayStatus : ITrayStatus
    {
        public List<string?> StatusLines { get; } = [];

        public void SetStatusLine(string? text) => StatusLines.Add(text);
    }
}
