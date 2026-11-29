using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Zoe.Application.Interfaces;
using Zoe.Application.Services.CheckIns;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Domain.ValueObjects;

namespace Zoe.Infrastructure.Services;

/// <summary>
/// Periodically checks whether a daily morning or evening check-in is due and runs registered handlers.
/// </summary>
public sealed class CheckInSchedulerService : BackgroundService
{
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(60);

    private static readonly CheckInKind[] DailyKinds = [CheckInKind.Morning, CheckInKind.Evening];

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<CheckInSchedulerService> _logger;
    private readonly TimeSpan _interval;

    public CheckInSchedulerService(
        IServiceScopeFactory scopeFactory,
        TimeProvider timeProvider,
        ILogger<CheckInSchedulerService> logger)
        : this(scopeFactory, timeProvider, logger, DefaultInterval)
    {
    }

    public CheckInSchedulerService(
        IServiceScopeFactory scopeFactory,
        TimeProvider timeProvider,
        ILogger<CheckInSchedulerService> logger,
        TimeSpan interval)
    {
        _scopeFactory = scopeFactory;
        _timeProvider = timeProvider;
        _logger = logger;
        _interval = interval;
    }

    public async Task RunOnceAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var now = _timeProvider.GetUtcNow();
            var zone = _timeProvider.LocalTimeZone;
            var today = LocalDay.Of(now, zone);
            var todayText = today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

            UserSettings settings;
            bool dailyDueToday;
            DateOnly? weeklyReviewDate;
            IReadOnlyList<ActivityEvent> firedEvents;

            await using (var scope = _scopeFactory.CreateAsyncScope())
            {
                var settingsRepository = scope.ServiceProvider.GetRequiredService<ISettingsRepository>();
                settings = await settingsRepository.GetAsync(cancellationToken) ?? new UserSettings();

                dailyDueToday = settings.CheckInsEnabled && CheckInSchedule.IsCheckInDay(settings, today);
                weeklyReviewDate = FindWeeklyReviewDate(settings, today);

                if (!dailyDueToday && weeklyReviewDate is null)
                {
                    return;
                }

                var eventStore = scope.ServiceProvider.GetRequiredService<IEventStore>();
                firedEvents = await eventStore.GetByTypeAsync(
                    EventType.CheckInFired,
                    cancellationToken: cancellationToken);
            }

            if (dailyDueToday)
            {
                foreach (var kind in DailyKinds)
                {
                    var scheduledAt = CheckInSchedule.ScheduledAt(settings, kind, today, zone);
                    var deadline = CheckInSchedule.Deadline(settings, kind, today, zone);

                    if (now < scheduledAt || now > deadline)
                    {
                        continue;
                    }

                    var kindName = kind.ToString();
                    if (HasFired(firedEvents, kindName, todayText))
                    {
                        continue;
                    }

                    await FireKindAsync(kind, today, todayText, now, cancellationToken);
                }
            }

            if (weeklyReviewDate is { } reviewDate)
            {
                var scheduledAt = CheckInSchedule.ScheduledAt(settings, CheckInKind.Weekly, reviewDate, zone);
                var deadline = CheckInSchedule.Deadline(settings, CheckInKind.Weekly, reviewDate, zone);
                var reviewDateText = reviewDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

                if (now >= scheduledAt &&
                    now < deadline &&
                    !HasFired(firedEvents, nameof(CheckInKind.Weekly), reviewDateText))
                {
                    await FireKindAsync(CheckInKind.Weekly, reviewDate, reviewDateText, now, cancellationToken);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Check-in scheduler tick failed; retrying on the next tick");
        }
    }

    // Run off the caller's synchronization context so a UI host's dispatcher never runs checks.
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.Run(() => LoopAsync(stoppingToken), CancellationToken.None);

    private async Task LoopAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Check-in scheduler started (every {Interval})", _interval);
        using var timer = new PeriodicTimer(_interval, _timeProvider);

        try
        {
            await RunOnceAsync(stoppingToken);

            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await RunOnceAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task FireKindAsync(
        CheckInKind kind,
        DateOnly localDate,
        string localDateText,
        DateTimeOffset timestamp,
        CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var handlers = scope.ServiceProvider
            .GetServices<ICheckInHandler>()
            .Where(handler => handler.Kind == kind)
            .ToList();

        foreach (var handler in handlers)
        {
            try
            {
                await handler.RunAsync(localDate, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(
                    ex,
                    "Check-in handler {Handler} failed for {Kind} on {LocalDate}",
                    handler.GetType().Name,
                    kind,
                    localDateText);
            }
        }

        var eventBus = scope.ServiceProvider.GetRequiredService<IEventBus>();
        await eventBus.PublishAsync(
            ActivityEvent.Create(
                EventType.CheckInFired,
                nameof(CheckInSchedulerService),
                EventPayload.FromDictionary(new Dictionary<string, string>
                {
                    ["kind"] = kind.ToString(),
                    ["localDate"] = localDateText
                }),
                timestamp: timestamp),
            cancellationToken);

        _logger.LogInformation(
            "CheckInFired for {Kind} on {LocalDate} ({HandlerCount} handler(s))",
            kind,
            localDateText,
            handlers.Count);
    }

    private static DateOnly? FindWeeklyReviewDate(UserSettings settings, DateOnly today)
    {
        if (!settings.WeeklyReviewEnabled)
        {
            return null;
        }

        if (CheckInSchedule.IsWeeklyReviewDay(settings, today))
        {
            return today;
        }

        var yesterday = today.AddDays(-1);
        if (CheckInSchedule.IsWeeklyReviewDay(settings, yesterday))
        {
            return yesterday;
        }

        return null;
    }

    private static bool HasFired(
        IReadOnlyList<ActivityEvent> firedEvents,
        string kindName,
        string localDateText)
    {
        foreach (var activityEvent in firedEvents)
        {
            if (string.Equals(activityEvent.Payload.Get("kind"), kindName, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(activityEvent.Payload.Get("localDate"), localDateText, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
