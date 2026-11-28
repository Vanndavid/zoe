using Zoe.Application.Interfaces;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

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
    private readonly ISpanOverrideRepository? _overrideRepository;

    public SpanService(
        IEventStore eventStore,
        ISpanRepository spanRepository,
        ISpanLabeler? labeler = null,
        TimeProvider? clock = null,
        ISettingsRepository? settingsRepository = null,
        ISpanOverrideRepository? overrideRepository = null)
    {
        _eventStore = eventStore;
        _spanRepository = spanRepository;
        _labeler = labeler ?? NullSpanLabeler.Instance;
        _clock = clock ?? TimeProvider.System;
        _settingsRepository = settingsRepository;
        _overrideRepository = overrideRepository;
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
        var (dayStart, dayEnd) = LocalDay.Range(today, _clock.LocalTimeZone);
        var events = await _eventStore.GetByTimeRangeAsync(dayStart - LookbackWindow, now, ct);

        var built = SpanBuilder.BuildForDay(events, today, _clock.LocalTimeZone, _labeler, now);
        return await ApplyOverridesAsync(built, dayStart, dayEnd, ct);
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
        built = await ApplyOverridesAsync(built, dayStart, dayEnd, ct);

        if (built.Count > 0)
        {
            await _spanRepository.ReplaceDayAsync(date, built, ct);
        }

        return built;
    }

    private async Task<IReadOnlyList<ActivitySpan>> ApplyOverridesAsync(
        IReadOnlyList<ActivitySpan> spans,
        DateTimeOffset dayStart,
        DateTimeOffset dayEnd,
        CancellationToken ct)
    {
        if (_overrideRepository is null || spans.Count == 0)
        {
            return spans;
        }

        var overrides = await _overrideRepository.GetByTimeRangeAsync(dayStart, dayEnd, ct);
        if (overrides.Count == 0)
        {
            return spans;
        }

        var overridesByStart = overrides
            .GroupBy(item => item.SpanStart.UtcTicks)
            .ToDictionary(group => group.Key, group => group.ToList());

        var result = new List<ActivitySpan>(spans.Count);
        foreach (var span in spans)
        {
            if (span.Kind == SpanKind.Active &&
                !string.IsNullOrWhiteSpace(span.Application) &&
                overridesByStart.TryGetValue(span.Start.UtcTicks, out var candidates))
            {
                var match = candidates.FirstOrDefault(item =>
                    string.Equals(item.Application, span.Application, StringComparison.OrdinalIgnoreCase));
                if (match is not null)
                {
                    result.Add(new ActivitySpan
                    {
                        Id = span.Id,
                        LocalDate = span.LocalDate,
                        Start = span.Start,
                        End = span.End,
                        Kind = span.Kind,
                        Application = span.Application,
                        WindowTitle = span.WindowTitle,
                        Category = match.Category.ToString(),
                        GoalId = match.GoalId,
                        SessionId = span.SessionId
                    });
                    continue;
                }
            }

            result.Add(span);
        }

        return result;
    }
}
