using Zoe.Application.Interfaces;
using Zoe.Application.Time;
using Zoe.Domain.Entities;

namespace Zoe.Application.Services.Spans;

public sealed class SpanService : ISpanService
{
    private static readonly TimeSpan LookbackWindow = TimeSpan.FromHours(12);
    private static readonly TimeSpan LookaheadWindow = TimeSpan.FromHours(4);

    private readonly IEventStore _eventStore;
    private readonly ISpanRepository _spanRepository;
    private readonly ISpanLabeler _labeler;
    private readonly TimeProvider _clock;
    private readonly ISettingsRepository? _settingsRepository;

    public SpanService(
        IEventStore eventStore,
        ISpanRepository spanRepository,
        ISpanLabeler? labeler = null,
        TimeProvider? clock = null,
        ISettingsRepository? settingsRepository = null)
    {
        _eventStore = eventStore;
        _spanRepository = spanRepository;
        _labeler = labeler ?? NullSpanLabeler.Instance;
        _clock = clock ?? TimeProvider.System;
        _settingsRepository = settingsRepository;
    }

    public async Task<IReadOnlyList<ActivitySpan>> GetSpansAsync(
        DateOnly localDate,
        CancellationToken ct = default)
    {
        var today = LocalDay.Today(_clock);

        if (localDate > today)
        {
            return Array.Empty<ActivitySpan>();
        }

        if (localDate == today)
        {
            return await BuildLiveDayAsync(today, ct);
        }

        var stored = await _spanRepository.GetByDateAsync(localDate, ct);
        if (stored.Count > 0)
        {
            return stored;
        }

        return await BuildAndStorePastDayAsync(localDate, ct);
    }

    public async Task<IReadOnlyList<ActivitySpan>> GetSpansAsync(
        DateOnly from,
        DateOnly to,
        CancellationToken ct = default)
    {
        if (to < from)
        {
            return Array.Empty<ActivitySpan>();
        }

        var today = LocalDay.Today(_clock);
        var result = new List<ActivitySpan>();

        var pastEnd = to < today ? to : today.AddDays(-1);
        if (from <= pastEnd)
        {
            var stored = await _spanRepository.GetByDateRangeAsync(from, pastEnd, ct);
            var storedByDate = stored
                .GroupBy(span => span.LocalDate)
                .ToDictionary(group => group.Key, group => (IReadOnlyList<ActivitySpan>)group.ToList());

            for (var date = from; date <= pastEnd; date = date.AddDays(1))
            {
                if (storedByDate.TryGetValue(date, out var daySpans))
                {
                    result.AddRange(daySpans);
                }
                else
                {
                    result.AddRange(await BuildAndStorePastDayAsync(date, ct));
                }
            }
        }

        if (from <= today && today <= to)
        {
            result.AddRange(await BuildLiveDayAsync(today, ct));
        }

        result.Sort((left, right) => left.Start.CompareTo(right.Start));
        return result;
    }

    public async Task RebuildAsync(
        DateOnly from,
        DateOnly to,
        CancellationToken ct = default)
    {
        // Compacted days no longer have their raw events, so their stored spans are all there is.
        if (_settingsRepository is not null &&
            (await _settingsRepository.GetAsync(ct))?.CompactedThrough is { } compactedThrough &&
            from <= compactedThrough)
        {
            from = compactedThrough.AddDays(1);
        }

        if (to < from)
        {
            return;
        }

        await _spanRepository.DeleteRangeAsync(from, to, ct);

        var today = LocalDay.Today(_clock);
        var pastEnd = to < today ? to : today.AddDays(-1);

        for (var date = from; date <= pastEnd; date = date.AddDays(1))
        {
            await BuildAndStorePastDayAsync(date, ct);
        }
    }

    private async Task<IReadOnlyList<ActivitySpan>> BuildLiveDayAsync(
        DateOnly today,
        CancellationToken ct)
    {
        var now = _clock.GetUtcNow();
        var (dayStart, _) = LocalDay.Range(today, _clock.LocalTimeZone);
        var events = await _eventStore.GetByTimeRangeAsync(dayStart - LookbackWindow, now, ct);

        return SpanBuilder.BuildForDay(events, today, _clock.LocalTimeZone, _labeler, now);
    }

    private async Task<IReadOnlyList<ActivitySpan>> BuildAndStorePastDayAsync(
        DateOnly date,
        CancellationToken ct)
    {
        var (dayStart, dayEnd) = LocalDay.Range(date, _clock.LocalTimeZone);
        var now = _clock.GetUtcNow();
        var queryEnd = dayEnd + LookaheadWindow;
        if (queryEnd > now)
        {
            queryEnd = now;
        }

        var events = await _eventStore.GetByTimeRangeAsync(dayStart - LookbackWindow, queryEnd, ct);
        var built = SpanBuilder.BuildForDay(events, date, _clock.LocalTimeZone, _labeler, now: null);

        if (built.Count > 0)
        {
            await _spanRepository.ReplaceDayAsync(date, built, ct);
        }

        return built;
    }
}
