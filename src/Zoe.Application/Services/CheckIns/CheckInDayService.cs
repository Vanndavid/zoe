using Zoe.Application.Interfaces;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Application.Services.CheckIns;

/// <summary>
/// Derives each check-in day's engagement status (NotScheduled, NotShown, Answered, Silent)
/// from stored check-in and commitment events.
/// </summary>
public sealed class CheckInDayService : ICheckInDayService
{
    private readonly IEventStore _eventStore;
    private readonly ISettingsRepository _settingsRepository;
    private readonly TimeProvider _clock;

    public CheckInDayService(
        IEventStore eventStore,
        ISettingsRepository settingsRepository,
        TimeProvider clock)
    {
        _eventStore = eventStore;
        _settingsRepository = settingsRepository;
        _clock = clock;
    }

    public async Task<CheckInDayStatus> GetStatusAsync(DateOnly localDate, CancellationToken ct = default)
    {
        var results = await GetRangeAsync(localDate, localDate, ct);
        return results[0].Status;
    }

    public async Task<IReadOnlyList<(DateOnly Date, CheckInDayStatus Status)>> GetRangeAsync(
        DateOnly from,
        DateOnly to,
        CancellationToken ct = default)
    {
        if (from > to)
        {
            return [];
        }

        var settings = await _settingsRepository.GetAsync(ct) ?? new UserSettings();
        var totalDays = to.DayNumber - from.DayNumber + 1;

        var anyScheduled = false;
        for (var offset = 0; offset < totalDays; offset++)
        {
            if (CheckInSchedule.IsCheckInDay(settings, from.AddDays(offset)))
            {
                anyScheduled = true;
                break;
            }
        }

        if (!anyScheduled)
        {
            var notScheduled = new List<(DateOnly Date, CheckInDayStatus Status)>(totalDays);
            for (var offset = 0; offset < totalDays; offset++)
            {
                notScheduled.Add((from.AddDays(offset), CheckInDayStatus.NotScheduled));
            }

            return notScheduled;
        }

        var zone = _clock.LocalTimeZone;
        var (rangeStart, _) = LocalDay.Range(from, zone);
        var (_, rangeEnd) = LocalDay.Range(to, zone);
        var (_, answerWindowEnd) = LocalDay.Range(to.AddDays(1), zone);

        var shownEvents = await _eventStore.GetByTypeAsync(EventType.PromptShown, rangeStart, rangeEnd, ct);
        var answeredEvents = await _eventStore.GetByTypeAsync(EventType.PromptAnswered, rangeStart, answerWindowEnd, ct);
        var createdEvents = await _eventStore.GetByTypeAsync(EventType.CommitmentCreated, rangeStart, rangeEnd, ct);
        var resolvedEvents = await _eventStore.GetByTypeAsync(EventType.CommitmentResolved, rangeStart, rangeEnd, ct);

        var results = new List<(DateOnly Date, CheckInDayStatus Status)>(totalDays);
        for (var offset = 0; offset < totalDays; offset++)
        {
            var date = from.AddDays(offset);
            var status = EvaluateDay(
                date,
                settings,
                zone,
                shownEvents,
                answeredEvents,
                createdEvents,
                resolvedEvents);
            results.Add((date, status));
        }

        return results;
    }

    private static CheckInDayStatus EvaluateDay(
        DateOnly date,
        UserSettings settings,
        TimeZoneInfo zone,
        IReadOnlyList<ActivityEvent> shownEvents,
        IReadOnlyList<ActivityEvent> answeredEvents,
        IReadOnlyList<ActivityEvent> createdEvents,
        IReadOnlyList<ActivityEvent> resolvedEvents)
    {
        if (!CheckInSchedule.IsCheckInDay(settings, date))
        {
            return CheckInDayStatus.NotScheduled;
        }

        var (dayStart, dayEnd) = LocalDay.Range(date, zone);
        var (_, nextDayEnd) = LocalDay.Range(date.AddDays(1), zone);

        // Earliest timestamp per check-in (kind, referenceId) shown on this local day.
        Dictionary<(string Kind, string ReferenceId), DateTimeOffset>? shownOnDay = null;
        foreach (var shown in shownEvents)
        {
            if (shown.Timestamp < dayStart || shown.Timestamp >= dayEnd)
            {
                continue;
            }

            var kind = shown.Payload.Get("kind");
            if (!CheckInPrompts.IsCheckInPromptKind(kind))
            {
                continue;
            }

            var key = (kind!, shown.Payload.Get("referenceId") ?? string.Empty);
            shownOnDay ??= new Dictionary<(string Kind, string ReferenceId), DateTimeOffset>();
            if (!shownOnDay.TryGetValue(key, out var earliest) || shown.Timestamp < earliest)
            {
                shownOnDay[key] = shown.Timestamp;
            }
        }

        if (shownOnDay is not null)
        {
            foreach (var answered in answeredEvents)
            {
                if (answered.Timestamp >= nextDayEnd)
                {
                    continue;
                }

                var kind = answered.Payload.Get("kind");
                if (!CheckInPrompts.IsCheckInPromptKind(kind))
                {
                    continue;
                }

                var key = (kind!, answered.Payload.Get("referenceId") ?? string.Empty);
                if (shownOnDay.TryGetValue(key, out var earliestShown) && answered.Timestamp >= earliestShown)
                {
                    return CheckInDayStatus.Answered;
                }
            }
        }

        foreach (var created in createdEvents)
        {
            if (created.Timestamp >= dayStart && created.Timestamp < dayEnd)
            {
                return CheckInDayStatus.Answered;
            }
        }

        foreach (var resolved in resolvedEvents)
        {
            if (resolved.Timestamp < dayStart || resolved.Timestamp >= dayEnd)
            {
                continue;
            }

            // Automatic NoAnswer closure by the reminder loop is silence expiry, not a user answer.
            if (string.Equals(
                    resolved.Payload.Get("status"),
                    nameof(CommitmentStatus.NoAnswer),
                    StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            return CheckInDayStatus.Answered;
        }

        return shownOnDay is { Count: > 0 }
            ? CheckInDayStatus.Silent
            : CheckInDayStatus.NotShown;
    }
}
