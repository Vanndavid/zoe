using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Zoe.Application.Interfaces;
using Zoe.Application.Services.CheckIns;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Infrastructure.Services;

/// <summary>
/// Periodically checks whether an unanswered check-in should be asked once more (after 2 hours and
/// before its deadline) and closes open commitments older than 3 calendar days as NoAnswer.
/// </summary>
public sealed class CheckInReminderService : BackgroundService
{
    public static readonly TimeSpan DefaultInterval = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan ReminderDelay = TimeSpan.FromHours(2);
    public const int CloseOpenAfterDays = 3;

    private static readonly CheckInKind[] DailyKinds = [CheckInKind.Morning, CheckInKind.Evening];

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<CheckInReminderService> _logger;
    private readonly TimeSpan _interval;
    private DateOnly? _lastClosedCommitmentsDate;

    public CheckInReminderService(
        IServiceScopeFactory scopeFactory,
        TimeProvider timeProvider,
        ILogger<CheckInReminderService> logger)
        : this(scopeFactory, timeProvider, logger, DefaultInterval)
    {
    }

    public CheckInReminderService(
        IServiceScopeFactory scopeFactory,
        TimeProvider timeProvider,
        ILogger<CheckInReminderService> logger,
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

            await CloseOldCommitmentsIfDueAsync(today, cancellationToken);
            await RemindUnansweredCheckInsAsync(now, zone, today, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Check-in reminder tick failed; retrying on the next tick");
        }
    }

    // Run off the caller's synchronization context so a UI host's dispatcher never runs checks.
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.Run(() => LoopAsync(stoppingToken), CancellationToken.None);

    private async Task LoopAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Check-in reminder loop started (every {Interval})", _interval);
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

    private async Task CloseOldCommitmentsIfDueAsync(DateOnly today, CancellationToken cancellationToken)
    {
        if (_lastClosedCommitmentsDate == today)
        {
            return;
        }

        await using var scope = _scopeFactory.CreateAsyncScope();
        var commitments = scope.ServiceProvider.GetRequiredService<ICommitmentRepository>();
        var commitmentService = scope.ServiceProvider.GetRequiredService<ICommitmentService>();

        var zone = _timeProvider.LocalTimeZone;
        var cutoff = today.AddDays(-CloseOpenAfterDays);
        var staleCommitments = await commitments.GetOpenAsync(onOrBefore: cutoff, cancellationToken);
        var hadFailure = false;

        foreach (var commitment in staleCommitments)
        {
            // Multi-day commitments (such as week-long review changes) stay open until 3 days after their due date.
            if (LocalDay.Of(commitment.DueAt, zone) > cutoff)
            {
                continue;
            }

            try
            {
                await commitmentService.RecordOutcomeAsync(
                    commitment.Id,
                    CommitmentStatus.NoAnswer,
                    ct: cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (InvalidOperationException ex)
            {
                _logger.LogInformation(
                    "Skipped closing commitment {CommitmentId} as NoAnswer: {Reason}",
                    commitment.Id,
                    ex.Message);
            }
            catch (Exception ex)
            {
                hadFailure = true;
                _logger.LogError(
                    ex,
                    "Failed to close stale commitment {CommitmentId} as NoAnswer",
                    commitment.Id);
            }
        }

        if (!hadFailure)
        {
            _lastClosedCommitmentsDate = today;
        }
    }

    private async Task RemindUnansweredCheckInsAsync(
        DateTimeOffset now,
        TimeZoneInfo zone,
        DateOnly today,
        CancellationToken cancellationToken)
    {
        var todayText = CheckInPrompts.FormatDate(today);
        var (todayStart, todayEnd) = LocalDay.Range(today, zone);

        UserSettings settings;
        IReadOnlyList<ActivityEvent> firedEvents;
        IReadOnlyList<ActivityEvent> shownEvents;
        IReadOnlyList<ActivityEvent> answeredEvents;

        await using (var scope = _scopeFactory.CreateAsyncScope())
        {
            var settingsRepository = scope.ServiceProvider.GetRequiredService<ISettingsRepository>();
            settings = await settingsRepository.GetAsync(cancellationToken) ?? new UserSettings();

            if (!settings.CheckInsEnabled || !CheckInSchedule.IsCheckInDay(settings, today))
            {
                return;
            }

            var eventStore = scope.ServiceProvider.GetRequiredService<IEventStore>();
            firedEvents = await eventStore.GetByTypeAsync(EventType.CheckInFired, todayStart, todayEnd, cancellationToken);

            if (!HasAnyFiredToday(firedEvents, todayText))
            {
                return;
            }

            shownEvents = await eventStore.GetByTypeAsync(EventType.PromptShown, todayStart, todayEnd, cancellationToken);
            answeredEvents = await eventStore.GetByTypeAsync(EventType.PromptAnswered, todayStart, todayEnd, cancellationToken);
        }

        foreach (var kind in DailyKinds)
        {
            var firedAt = FindEarliestFiredAt(firedEvents, kind, todayText);
            if (firedAt is null)
            {
                continue;
            }

            var deadline = CheckInSchedule.Deadline(settings, kind, today, zone);
            if (now > deadline)
            {
                continue;
            }

            if (!ShouldRemindKind(kind, firedAt.Value, todayStart, todayEnd, now, shownEvents, answeredEvents))
            {
                continue;
            }

            await RunHandlersAsync(kind, today, todayText, cancellationToken);
        }
    }

    private async Task RunHandlersAsync(
        CheckInKind kind,
        DateOnly localDate,
        string localDateText,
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
                    "Check-in reminder failed for handler {Handler} ({Kind} on {LocalDate})",
                    handler.GetType().Name,
                    kind,
                    localDateText);
            }
        }

        _logger.LogInformation(
            "Asked {Kind} check-in again on {LocalDate} ({HandlerCount} handler(s))",
            kind,
            localDateText,
            handlers.Count);
    }

    private static bool HasAnyFiredToday(IReadOnlyList<ActivityEvent> firedEvents, string todayText) =>
        firedEvents.Any(e => string.Equals(e.Payload.Get("localDate"), todayText, StringComparison.Ordinal));

    private static DateTimeOffset? FindEarliestFiredAt(
        IReadOnlyList<ActivityEvent> firedEvents,
        CheckInKind kind,
        string todayText)
    {
        var kindName = kind.ToString();
        DateTimeOffset? earliest = null;

        foreach (var activityEvent in firedEvents)
        {
            if (string.Equals(activityEvent.Payload.Get("kind"), kindName, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(activityEvent.Payload.Get("localDate"), todayText, StringComparison.Ordinal))
            {
                if (earliest is null || activityEvent.Timestamp < earliest.Value)
                {
                    earliest = activityEvent.Timestamp;
                }
            }
        }

        return earliest;
    }

    private static bool ShouldRemindKind(
        CheckInKind kind,
        DateTimeOffset firedAt,
        DateTimeOffset todayStart,
        DateTimeOffset todayEnd,
        DateTimeOffset now,
        IReadOnlyList<ActivityEvent> shownEvents,
        IReadOnlyList<ActivityEvent> answeredEvents)
    {
        var shownByPrompt = new Dictionary<(string Kind, string ReferenceId), (DateTimeOffset FirstShown, int Count)>();

        foreach (var shown in shownEvents)
        {
            if (shown.Timestamp < todayStart || shown.Timestamp >= todayEnd)
            {
                continue;
            }

            var promptKind = shown.Payload.Get("kind");
            if (!PromptBelongsToKind(kind, promptKind))
            {
                continue;
            }

            // Exclude morning follow-up checkin.evening prompts shown before today's evening check-in fired.
            if (kind == CheckInKind.Evening && shown.Timestamp < firedAt)
            {
                continue;
            }

            var key = (promptKind!, shown.Payload.Get("referenceId") ?? string.Empty);
            if (shownByPrompt.TryGetValue(key, out var existing))
            {
                var first = shown.Timestamp < existing.FirstShown ? shown.Timestamp : existing.FirstShown;
                shownByPrompt[key] = (first, existing.Count + 1);
            }
            else
            {
                shownByPrompt[key] = (shown.Timestamp, 1);
            }
        }

        if (shownByPrompt.Count == 0)
        {
            return false;
        }

        foreach (var (key, info) in shownByPrompt)
        {
            if (info.Count >= 2)
            {
                continue;
            }

            if (now - info.FirstShown < ReminderDelay)
            {
                continue;
            }

            var wasAnswered = answeredEvents.Any(answer =>
                answer.Timestamp >= info.FirstShown &&
                answer.Timestamp < todayEnd &&
                string.Equals(answer.Payload.Get("kind"), key.Kind, StringComparison.Ordinal) &&
                string.Equals(answer.Payload.Get("referenceId") ?? string.Empty, key.ReferenceId, StringComparison.Ordinal));

            if (!wasAnswered)
            {
                return true;
            }
        }

        return false;
    }

    private static bool PromptBelongsToKind(CheckInKind checkInKind, string? promptKind) =>
        checkInKind switch
        {
            CheckInKind.Morning => promptKind is CheckInPrompts.MorningKind or CheckInPrompts.OneLineKind,
            CheckInKind.Evening => promptKind is CheckInPrompts.EveningKind or CheckInPrompts.EveningNoneKind,
            _ => false
        };
}
