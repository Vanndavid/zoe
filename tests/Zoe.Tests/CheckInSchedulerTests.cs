using System.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Zoe.Application.Interfaces;
using Zoe.Application.Services.CheckIns;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Infrastructure.DependencyInjection;
using Zoe.Infrastructure.Services;
using ActivityEvent = Zoe.Domain.Entities.ActivityEvent;

namespace Zoe.Tests;

public class CheckInSchedulerTests : IAsyncLifetime
{
    private static readonly TimeZoneInfo DstZone = LocalDayTests.CreateDstZone();

    // 2026-06-15 is a Monday in DST (UTC-4).
    private static readonly DateOnly TestMonday = new(2026, 6, 15);
    // 2026-06-19 is a Friday in DST (UTC-4).
    private static readonly DateOnly TestFriday = new(2026, 6, 19);
    // 2026-06-20 is a Saturday in DST (UTC-4).
    private static readonly DateOnly TestSaturday = new(2026, 6, 20);
    // 2026-06-21 is a Sunday in DST (UTC-4).
    private static readonly DateOnly TestSunday = new(2026, 6, 21);
    // 2026-06-22 is the following Monday in DST (UTC-4).
    private static readonly DateOnly TestNextMonday = new(2026, 6, 22);
    // 2026-06-23 is the following Tuesday in DST (UTC-4).
    private static readonly DateOnly TestNextTuesday = new(2026, 6, 23);

    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"zoe-checkin-{Guid.NewGuid():N}.db");

    public async Task InitializeAsync()
    {
        var clock = CreateClock(TestMonday, new TimeOnly(8, 0));
        await using var provider = BuildProvider(clock);
        await provider.MigrateZoeDatabaseAsync();
        await provider.GetRequiredService<ISettingsRepository>().SaveAsync(new UserSettings
        {
            WeeklyReviewEnabled = false
        });
    }

    public Task DisposeAsync()
    {
        TestDatabase.Delete(_databasePath);
        return Task.CompletedTask;
    }

    [Theory]
    [InlineData(2026, 6, 15, CheckInDays.Weekdays, true)]   // Monday
    [InlineData(2026, 6, 19, CheckInDays.Weekdays, true)]   // Friday
    [InlineData(2026, 6, 20, CheckInDays.Weekdays, false)]  // Saturday
    [InlineData(2026, 6, 21, CheckInDays.Weekdays, false)]  // Sunday
    [InlineData(2026, 6, 20, CheckInDays.Everyday, true)]   // Saturday
    [InlineData(2026, 6, 21, CheckInDays.Everyday, true)]   // Sunday
    [InlineData(2026, 6, 15, CheckInDays.None, false)]
    [InlineData(2026, 6, 20, CheckInDays.Saturday | CheckInDays.Sunday, true)]
    [InlineData(2026, 6, 15, CheckInDays.Saturday | CheckInDays.Sunday, false)]
    public void CheckInSchedule_IsCheckInDay_MatchesConfiguredFlags(
        int year, int month, int day, CheckInDays days, bool expected)
    {
        var settings = new UserSettings { CheckInDays = days };

        Assert.Equal(expected, CheckInSchedule.IsCheckInDay(settings, new DateOnly(year, month, day)));
    }

    [Fact]
    public void CheckInSchedule_Deadline_UsesDefaultsAndExtendsLateSchedulesCappedAtEndOfDay()
    {
        var defaultSettings = new UserSettings();
        Assert.Equal(
            LocalDay.At(TestMonday, new TimeOnly(12, 0), DstZone),
            CheckInSchedule.Deadline(defaultSettings, CheckInKind.Morning, TestMonday, DstZone));
        Assert.Equal(
            LocalDay.At(TestMonday, new TimeOnly(23, 0), DstZone),
            CheckInSchedule.Deadline(defaultSettings, CheckInKind.Evening, TestMonday, DstZone));

        // Morning scheduled after 12:00 gets +3h.
        var lateMorning = new UserSettings { MorningCheckInTime = new TimeOnly(13, 30) };
        Assert.Equal(
            LocalDay.At(TestMonday, new TimeOnly(16, 30), DstZone),
            CheckInSchedule.Deadline(lateMorning, CheckInKind.Morning, TestMonday, DstZone));

        // Morning scheduled at 22:00 gets +3h capped at end of local day.
        var veryLateMorning = new UserSettings { MorningCheckInTime = new TimeOnly(22, 0) };
        var (_, dayEnd) = LocalDay.Range(TestMonday, DstZone);
        Assert.Equal(
            dayEnd,
            CheckInSchedule.Deadline(veryLateMorning, CheckInKind.Morning, TestMonday, DstZone));

        // Evening scheduled after 23:00 gets +3h capped at end of local day.
        var lateEvening = new UserSettings { EveningCheckInTime = new TimeOnly(23, 15) };
        Assert.Equal(
            dayEnd,
            CheckInSchedule.Deadline(lateEvening, CheckInKind.Evening, TestMonday, DstZone));
    }

    [Fact]
    public void CheckInSchedule_HandlesDstTransitions()
    {
        // Spring-forward day: 2026-03-08 (02:00 -> 03:00 gap).
        var springForward = new DateOnly(2026, 3, 8);
        var gapSettings = new UserSettings { MorningCheckInTime = new TimeOnly(2, 30) };
        Assert.Equal(
            new DateTimeOffset(2026, 3, 8, 3, 0, 0, TimeSpan.FromHours(-4)),
            CheckInSchedule.ScheduledAt(gapSettings, CheckInKind.Morning, springForward, DstZone));

        // Fall-back day: 2026-11-01 (25-hour day, ends at 2026-11-02 00:00-05:00).
        var fallBack = new DateOnly(2026, 11, 1);
        var lateEvening = new UserSettings { EveningCheckInTime = new TimeOnly(23, 30) };
        Assert.Equal(
            new DateTimeOffset(2026, 11, 2, 0, 0, 0, TimeSpan.FromHours(-5)),
            CheckInSchedule.Deadline(lateEvening, CheckInKind.Evening, fallBack, DstZone));
    }

    [Fact]
    public async Task RunOnceAsync_FiresAtScheduledTimeAndNotBefore()
    {
        var morningHandler = new FakeCheckInHandler(CheckInKind.Morning);
        var eveningHandler = new FakeCheckInHandler(CheckInKind.Evening);
        var clock = CreateClock(TestMonday, new TimeOnly(8, 59));

        await using var provider = BuildProvider(clock, morningHandler, eveningHandler);
        var scheduler = CreateScheduler(provider, clock);

        // Before 09:00 -> nothing fires.
        await scheduler.RunOnceAsync();
        Assert.Empty(morningHandler.RunDates);
        Assert.Empty(eveningHandler.RunDates);

        // At 09:00 -> morning fires, evening does not.
        clock.Advance(TimeSpan.FromMinutes(1));
        await scheduler.RunOnceAsync();

        Assert.Equal([TestMonday], morningHandler.RunDates);
        Assert.Empty(eveningHandler.RunDates);

        // At 17:59 -> evening still does not fire, morning does not repeat.
        clock.SetUtcNow(LocalDay.At(TestMonday, new TimeOnly(17, 59), DstZone));
        await scheduler.RunOnceAsync();
        Assert.Single(morningHandler.RunDates);
        Assert.Empty(eveningHandler.RunDates);

        // At 18:00 -> evening fires.
        clock.Advance(TimeSpan.FromMinutes(1));
        await scheduler.RunOnceAsync();
        Assert.Single(morningHandler.RunDates);
        Assert.Equal([TestMonday], eveningHandler.RunDates);

        var firedEvents = await GetFiredEventsAsync(provider);
        Assert.Equal(2, firedEvents.Count);
        Assert.Contains(firedEvents, e => e.Payload.Get("kind") == "Morning" && e.Payload.Get("localDate") == "2026-06-15");
        Assert.Contains(firedEvents, e => e.Payload.Get("kind") == "Evening" && e.Payload.Get("localDate") == "2026-06-15");
    }

    [Fact]
    public async Task RunOnceAsync_CatchesUpAfterSleepBeforeDeadline()
    {
        var morningHandler = new FakeCheckInHandler(CheckInKind.Morning);
        var clock = CreateClock(TestMonday, new TimeOnly(8, 0));

        await using var provider = BuildProvider(clock, morningHandler);
        var scheduler = CreateScheduler(provider, clock);

        // Last tick before sleep at 08:00 -> nothing fires.
        await scheduler.RunOnceAsync();
        Assert.Empty(morningHandler.RunDates);

        // Machine wakes up at 10:30 (between 09:00 and 12:00 deadline) -> catches up.
        clock.SetUtcNow(LocalDay.At(TestMonday, new TimeOnly(10, 30), DstZone));
        await scheduler.RunOnceAsync();

        Assert.Equal([TestMonday], morningHandler.RunDates);
        var fired = Assert.Single(await GetFiredEventsAsync(provider));
        Assert.Equal("Morning", fired.Payload.Get("kind"));
        Assert.Equal("2026-06-15", fired.Payload.Get("localDate"));
    }

    [Fact]
    public async Task RunOnceAsync_DoesNotFireAfterDeadline()
    {
        var morningHandler = new FakeCheckInHandler(CheckInKind.Morning);
        var eveningHandler = new FakeCheckInHandler(CheckInKind.Evening);
        var clock = CreateClock(TestMonday, new TimeOnly(13, 0));

        await using var provider = BuildProvider(clock, morningHandler, eveningHandler);
        var scheduler = CreateScheduler(provider, clock);

        // 13:00 is past morning's 12:00 deadline.
        await scheduler.RunOnceAsync();
        Assert.Empty(morningHandler.RunDates);
        Assert.Empty(eveningHandler.RunDates);

        // 23:01 is past evening's 23:00 deadline.
        clock.SetUtcNow(LocalDay.At(TestMonday, new TimeOnly(23, 1), DstZone));
        await scheduler.RunOnceAsync();
        Assert.Empty(morningHandler.RunDates);
        Assert.Empty(eveningHandler.RunDates);
        Assert.Empty(await GetFiredEventsAsync(provider));
    }

    [Fact]
    public async Task RunOnceAsync_DoesNotFireSecondTimeAfterRestart()
    {
        var firstHandler = new FakeCheckInHandler(CheckInKind.Morning);
        var clock = CreateClock(TestMonday, new TimeOnly(9, 0));

        await using (var firstProvider = BuildProvider(clock, firstHandler))
        {
            var firstScheduler = CreateScheduler(firstProvider, clock);
            await firstScheduler.RunOnceAsync();
        }

        Assert.Equal([TestMonday], firstHandler.RunDates);

        // Simulate app restart 5 minutes later with a brand-new ServiceProvider and scheduler over the same DB.
        clock.Advance(TimeSpan.FromMinutes(5));
        var secondHandler = new FakeCheckInHandler(CheckInKind.Morning);

        await using var secondProvider = BuildProvider(clock, secondHandler);
        var secondScheduler = CreateScheduler(secondProvider, clock);
        await secondScheduler.RunOnceAsync();

        Assert.Empty(secondHandler.RunDates);
        var fired = Assert.Single(await GetFiredEventsAsync(secondProvider));
        Assert.Equal("Morning", fired.Payload.Get("kind"));
        Assert.Equal("2026-06-15", fired.Payload.Get("localDate"));
    }

    [Fact]
    public async Task RunOnceAsync_DoesNothingOnNonCheckInDayOrWhenDisabled()
    {
        var morningHandler = new FakeCheckInHandler(CheckInKind.Morning);
        var eveningHandler = new FakeCheckInHandler(CheckInKind.Evening);

        // Saturday with default Weekdays setting -> does nothing.
        var weekendClock = CreateClock(TestSaturday, new TimeOnly(9, 0));
        await using (var weekendProvider = BuildProvider(weekendClock, morningHandler, eveningHandler))
        {
            var scheduler = CreateScheduler(weekendProvider, weekendClock);
            await scheduler.RunOnceAsync();

            weekendClock.SetUtcNow(LocalDay.At(TestSaturday, new TimeOnly(18, 0), DstZone));
            await scheduler.RunOnceAsync();

            Assert.Empty(morningHandler.RunDates);
            Assert.Empty(eveningHandler.RunDates);
            Assert.Empty(await GetFiredEventsAsync(weekendProvider));
        }

        // Monday with CheckInsEnabled = false -> does nothing.
        var weekdayClock = CreateClock(TestMonday, new TimeOnly(9, 0));
        await using var disabledProvider = BuildProvider(weekdayClock, morningHandler, eveningHandler);
        await disabledProvider.GetRequiredService<ISettingsRepository>().SaveAsync(new UserSettings
        {
            CheckInsEnabled = false,
            CheckInDays = CheckInDays.Everyday,
            WeeklyReviewEnabled = false
        });

        var disabledScheduler = CreateScheduler(disabledProvider, weekdayClock);
        await disabledScheduler.RunOnceAsync();

        weekdayClock.SetUtcNow(LocalDay.At(TestMonday, new TimeOnly(18, 0), DstZone));
        await disabledScheduler.RunOnceAsync();

        Assert.Empty(morningHandler.RunDates);
        Assert.Empty(eveningHandler.RunDates);
        Assert.Empty(await GetFiredEventsAsync(disabledProvider));
    }

    [Fact]
    public async Task RunOnceAsync_ThrowingHandlerDoesNotStopOtherHandlersOrKindsAndStillMarksFired()
    {
        var throwingMorning = new FakeCheckInHandler(
            CheckInKind.Morning,
            onRun: _ => throw new InvalidOperationException("Simulated morning failure"));
        var healthyMorning = new FakeCheckInHandler(CheckInKind.Morning);
        var healthyEvening = new FakeCheckInHandler(CheckInKind.Evening);

        // Schedule morning at 17:00 (deadline 20:00) and evening at 18:00 (deadline 23:00),
        // so both kinds are due on the same tick at 18:30.
        var clock = CreateClock(TestMonday, new TimeOnly(18, 30));
        await using var provider = BuildProvider(clock, throwingMorning, healthyMorning, healthyEvening);
        await provider.GetRequiredService<ISettingsRepository>().SaveAsync(new UserSettings
        {
            CheckInsEnabled = true,
            MorningCheckInTime = new TimeOnly(17, 0),
            EveningCheckInTime = new TimeOnly(18, 0),
            CheckInDays = CheckInDays.Weekdays,
            WeeklyReviewEnabled = false
        });

        var scheduler = CreateScheduler(provider, clock);
        await scheduler.RunOnceAsync();

        Assert.Equal([TestMonday], throwingMorning.RunDates);
        Assert.Equal([TestMonday], healthyMorning.RunDates);
        Assert.Equal([TestMonday], healthyEvening.RunDates);

        var firedEvents = await GetFiredEventsAsync(provider);
        Assert.Equal(2, firedEvents.Count);
        Assert.Contains(firedEvents, e => e.Payload.Get("kind") == "Morning" && e.Payload.Get("localDate") == "2026-06-15");
        Assert.Contains(firedEvents, e => e.Payload.Get("kind") == "Evening" && e.Payload.Get("localDate") == "2026-06-15");

        // Next tick does not re-run the throwing handler or publish duplicate events.
        clock.Advance(TimeSpan.FromMinutes(1));
        await scheduler.RunOnceAsync();

        Assert.Single(throwingMorning.RunDates);
        Assert.Single(healthyMorning.RunDates);
        Assert.Single(healthyEvening.RunDates);
        Assert.Equal(2, (await GetFiredEventsAsync(provider)).Count);
    }

    [Fact]
    public async Task StartAsync_DrivesPeriodicTimerWithFakeTimeProvider()
    {
        var morningHandler = new FakeCheckInHandler(CheckInKind.Morning);
        var clock = CreateClock(TestMonday, new TimeOnly(8, 59));

        await using var provider = BuildProvider(clock, morningHandler);
        var scheduler = CreateScheduler(provider, clock);

        await scheduler.StartAsync(CancellationToken.None);
        try
        {
            await Task.Delay(50);
            Assert.Empty(morningHandler.RunDates);

            // Advance 60 seconds to 09:00 -> next timer tick fires morning check-in.
            clock.Advance(TimeSpan.FromSeconds(60));

            var stopwatch = Stopwatch.StartNew();
            while (morningHandler.RunDates.Count == 0 && stopwatch.Elapsed < TimeSpan.FromSeconds(5))
            {
                await Task.Delay(20);
            }

            Assert.Equal([TestMonday], morningHandler.RunDates);
        }
        finally
        {
            await scheduler.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public void AddZoeCheckIns_RegistersResolvableHostedServiceAndTimeProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddZoeCheckIns();

        using var provider = services.BuildServiceProvider();

        Assert.Same(TimeProvider.System, provider.GetRequiredService<TimeProvider>());
        var hostedServices = provider.GetServices<IHostedService>().ToList();
        Assert.Contains(hostedServices, service => service is CheckInSchedulerService);
        Assert.Contains(hostedServices, service => service is CheckInReminderService);
    }

    [Fact]
    public void CheckInSchedule_WeeklyReview_ComputesDateScheduledTimeAndFollowingDayDeadline()
    {
        var defaults = new UserSettings();
        Assert.True(CheckInSchedule.IsWeeklyReviewDay(defaults, TestSunday));
        Assert.False(CheckInSchedule.IsWeeklyReviewDay(defaults, TestMonday));
        Assert.Equal(TestSunday, CheckInSchedule.WeeklyReviewDate(defaults, TestMonday));
        Assert.Equal(TestSunday, CheckInSchedule.WeeklyReviewDate(defaults, TestSunday));

        Assert.Equal(
            LocalDay.At(TestSunday, new TimeOnly(17, 0), DstZone),
            CheckInSchedule.ScheduledAt(defaults, CheckInKind.Weekly, TestSunday, DstZone));

        var (_, mondayEnd) = LocalDay.Range(TestNextMonday, DstZone);
        Assert.Equal(
            mondayEnd,
            CheckInSchedule.Deadline(defaults, CheckInKind.Weekly, TestSunday, DstZone));

        var fridaySettings = new UserSettings { WeeklyReviewDay = DayOfWeek.Friday, WeeklyReviewTime = new TimeOnly(16, 0) };
        Assert.Equal(TestFriday, CheckInSchedule.WeeklyReviewDate(fridaySettings, TestMonday));
        Assert.Equal(TestFriday, CheckInSchedule.WeeklyReviewDate(fridaySettings, TestSunday));
    }

    [Fact]
    public async Task RunOnceAsync_WeeklyReview_FiresOnReviewDayIgnoringCheckInDaysAndDoesNotRepeat()
    {
        var weeklyHandler = new FakeCheckInHandler(CheckInKind.Weekly);
        var clock = CreateClock(TestSunday, new TimeOnly(16, 59));

        await using var provider = BuildProvider(clock, weeklyHandler);
        await provider.GetRequiredService<ISettingsRepository>().SaveAsync(new UserSettings
        {
            CheckInsEnabled = false,
            CheckInDays = CheckInDays.Weekdays, // Sunday is NOT a daily check-in day.
            WeeklyReviewEnabled = true,
            WeeklyReviewDay = DayOfWeek.Sunday,
            WeeklyReviewTime = new TimeOnly(17, 0)
        });

        var scheduler = CreateScheduler(provider, clock);

        // 16:59 Sunday -> too early.
        await scheduler.RunOnceAsync();
        Assert.Empty(weeklyHandler.RunDates);

        // 17:00 Sunday -> fires even though CheckInDays is Weekdays and CheckInsEnabled is false.
        clock.Advance(TimeSpan.FromMinutes(1));
        await scheduler.RunOnceAsync();
        Assert.Equal([TestSunday], weeklyHandler.RunDates);

        // Next day (Monday 09:00) -> already fired for Sunday, must NOT fire again.
        clock.SetUtcNow(LocalDay.At(TestNextMonday, new TimeOnly(9, 0), DstZone));
        await scheduler.RunOnceAsync();
        Assert.Single(weeklyHandler.RunDates);

        var fired = Assert.Single(await GetFiredEventsAsync(provider));
        Assert.Equal("Weekly", fired.Payload.Get("kind"));
        Assert.Equal("2026-06-21", fired.Payload.Get("localDate"));
    }

    [Fact]
    public async Task RunOnceAsync_WeeklyReview_CatchesUpUntilEndOfFollowingDay()
    {
        var weeklyHandler = new FakeCheckInHandler(CheckInKind.Weekly);
        var clock = CreateClock(TestNextMonday, new TimeOnly(23, 59));

        await using var provider = BuildProvider(clock, weeklyHandler);
        await provider.GetRequiredService<ISettingsRepository>().SaveAsync(new UserSettings
        {
            CheckInsEnabled = false,
            WeeklyReviewEnabled = true,
            WeeklyReviewDay = DayOfWeek.Sunday,
            WeeklyReviewTime = new TimeOnly(17, 0)
        });

        var scheduler = CreateScheduler(provider, clock);

        // Missed Sunday; catches up at 23:59 on Monday (the following day) for Sunday's review date.
        await scheduler.RunOnceAsync();
        Assert.Equal([TestSunday], weeklyHandler.RunDates);
        Assert.Equal(TestMonday, LocalDay.WeekStart(weeklyHandler.RunDates[0]));

        // Restart / second tick on Monday -> does not fire twice.
        await scheduler.RunOnceAsync();
        Assert.Single(weeklyHandler.RunDates);
    }

    [Fact]
    public async Task RunOnceAsync_WeeklyReview_DoesNotFireAfterCatchUpDeadlineOrWhenDisabled()
    {
        var weeklyHandler = new FakeCheckInHandler(CheckInKind.Weekly);
        var clock = CreateClock(TestNextTuesday, new TimeOnly(0, 0));

        await using var provider = BuildProvider(clock, weeklyHandler);
        await provider.GetRequiredService<ISettingsRepository>().SaveAsync(new UserSettings
        {
            CheckInsEnabled = false,
            WeeklyReviewEnabled = true,
            WeeklyReviewDay = DayOfWeek.Sunday,
            WeeklyReviewTime = new TimeOnly(17, 0)
        });

        var scheduler = CreateScheduler(provider, clock);

        // Tuesday 00:00 is past Monday's end-of-day catch-up deadline.
        await scheduler.RunOnceAsync();
        Assert.Empty(weeklyHandler.RunDates);

        // Disabled on the following Sunday at 17:00 -> does not fire.
        var nextSunday = TestSunday.AddDays(7);
        clock.SetUtcNow(LocalDay.At(nextSunday, new TimeOnly(17, 0), DstZone));
        await provider.GetRequiredService<ISettingsRepository>().SaveAsync(new UserSettings
        {
            CheckInsEnabled = false,
            WeeklyReviewEnabled = false,
            WeeklyReviewDay = DayOfWeek.Sunday,
            WeeklyReviewTime = new TimeOnly(17, 0)
        });

        await scheduler.RunOnceAsync();
        Assert.Empty(weeklyHandler.RunDates);
    }

    [Fact]
    public async Task RunOnceAsync_WeeklyReview_SupportsCustomReviewDayAndCatchUp()
    {
        var weeklyHandler = new FakeCheckInHandler(CheckInKind.Weekly);
        var clock = CreateClock(TestSaturday, new TimeOnly(10, 0));

        await using var provider = BuildProvider(clock, weeklyHandler);
        await provider.GetRequiredService<ISettingsRepository>().SaveAsync(new UserSettings
        {
            CheckInsEnabled = false,
            WeeklyReviewEnabled = true,
            WeeklyReviewDay = DayOfWeek.Friday,
            WeeklyReviewTime = new TimeOnly(16, 0)
        });

        var scheduler = CreateScheduler(provider, clock);

        // Missed Friday 16:00 -> catches up on Saturday morning for Friday's review date.
        await scheduler.RunOnceAsync();
        Assert.Equal([TestFriday], weeklyHandler.RunDates);
        Assert.Equal(TestMonday, LocalDay.WeekStart(weeklyHandler.RunDates[0]));
    }

    private static FakeTimeProvider CreateClock(DateOnly date, TimeOnly time)
    {
        var clock = new FakeTimeProvider(LocalDay.At(date, time, DstZone));
        clock.SetLocalTimeZone(DstZone);
        return clock;
    }

    private ServiceProvider BuildProvider(TimeProvider clock, params ICheckInHandler[] handlers)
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

        foreach (var handler in handlers)
        {
            services.AddSingleton<ICheckInHandler>(handler);
        }

        return services.BuildServiceProvider();
    }

    private static CheckInSchedulerService CreateScheduler(ServiceProvider provider, TimeProvider clock) =>
        new(
            provider.GetRequiredService<IServiceScopeFactory>(),
            clock,
            provider.GetService<ILogger<CheckInSchedulerService>>() ?? NullLogger<CheckInSchedulerService>.Instance);

    private static async Task<IReadOnlyList<ActivityEvent>> GetFiredEventsAsync(ServiceProvider provider)
    {
        using var scope = provider.CreateScope();
        var eventStore = scope.ServiceProvider.GetRequiredService<IEventStore>();
        return await eventStore.GetByTypeAsync(EventType.CheckInFired);
    }

    private sealed class FakeCheckInHandler : ICheckInHandler
    {
        private readonly Action<DateOnly>? _onRun;

        public FakeCheckInHandler(CheckInKind kind, Action<DateOnly>? onRun = null)
        {
            Kind = kind;
            _onRun = onRun;
        }

        public CheckInKind Kind { get; }

        public List<DateOnly> RunDates { get; } = [];

        public Task RunAsync(DateOnly localDate, CancellationToken ct = default)
        {
            RunDates.Add(localDate);
            _onRun?.Invoke(localDate);
            return Task.CompletedTask;
        }
    }
}
