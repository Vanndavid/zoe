using System.Globalization;
using Zoe.Application.Interfaces;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Application.Services.Spans;

public static class SpanBuilder
{
    public static readonly TimeSpan DefaultIdleBackdate = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan CrashCap = TimeSpan.FromHours(4);

    /// <summary>
    /// Builds all local-day-split, labelled spans from a sequence of raw events.
    /// Pass <paramref name="now"/> when the sequence represents the live day; pass <see langword="null"/> for past history.
    /// </summary>
    public static IReadOnlyList<ActivitySpan> Build(
        IReadOnlyList<ActivityEvent> events,
        TimeZoneInfo timeZone,
        ISpanLabeler? labeler = null,
        DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(timeZone);

        var resolvedLabeler = labeler ?? NullSpanLabeler.Instance;
        var rawSpans = BuildRawSpans(events, now);
        if (rawSpans.Count == 0)
        {
            return Array.Empty<ActivitySpan>();
        }

        var result = new List<ActivitySpan>(rawSpans.Count);
        foreach (var raw in rawSpans)
        {
            var currentDate = LocalDay.Of(raw.Start, timeZone);
            var endDate = LocalDay.Of(raw.End, timeZone);

            while (currentDate <= endDate)
            {
                var (dayStart, dayEnd) = LocalDay.Range(currentDate, timeZone);
                var clippedStart = raw.Start > dayStart ? raw.Start : dayStart;
                var clippedEnd = raw.End < dayEnd ? raw.End : dayEnd;

                if (clippedEnd > clippedStart)
                {
                    result.Add(CreateSpan(raw, currentDate, clippedStart, clippedEnd, resolvedLabeler));
                }

                currentDate = currentDate.AddDays(1);
            }
        }

        return result;
    }

    /// <summary>
    /// Builds clipped, labelled spans for a single local day.
    /// Pass <paramref name="now"/> when building the live day (today); pass <see langword="null"/> for a past day.
    /// </summary>
    public static IReadOnlyList<ActivitySpan> BuildForDay(
        IReadOnlyList<ActivityEvent> events,
        DateOnly localDate,
        TimeZoneInfo timeZone,
        ISpanLabeler? labeler = null,
        DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(timeZone);

        var resolvedLabeler = labeler ?? NullSpanLabeler.Instance;
        var (dayStart, dayEnd) = LocalDay.Range(localDate, timeZone);
        var effectiveDayEnd = now.HasValue && now.Value < dayEnd ? now.Value : dayEnd;

        if (effectiveDayEnd <= dayStart)
        {
            return Array.Empty<ActivitySpan>();
        }

        var rawSpans = BuildRawSpans(events, now);
        if (rawSpans.Count == 0)
        {
            return Array.Empty<ActivitySpan>();
        }

        var result = new List<ActivitySpan>();
        foreach (var raw in rawSpans)
        {
            var clippedStart = raw.Start > dayStart ? raw.Start : dayStart;
            var clippedEnd = raw.End < effectiveDayEnd ? raw.End : effectiveDayEnd;

            if (clippedEnd > clippedStart)
            {
                result.Add(CreateSpan(raw, localDate, clippedStart, clippedEnd, resolvedLabeler));
            }
        }

        return result;
    }

    private static List<RawSpan> BuildRawSpans(
        IReadOnlyList<ActivityEvent> events,
        DateTimeOffset? now)
    {
        var ordered = events
            .Where(e => !now.HasValue || e.Timestamp <= now.Value)
            .OrderBy(e => e.Timestamp)
            .ToList();

        var rawSpans = new List<RawSpan>();
        OpenSpan? open = null;
        WindowInfo? lastWindow = null;
        Guid? lastWindowSessionId = null;
        DateTimeOffset? hardBoundary = null;

        void CloseOpen(DateTimeOffset end)
        {
            if (open is null)
            {
                return;
            }

            if (end > open.Start)
            {
                rawSpans.Add(new RawSpan(
                    open.Start,
                    end,
                    open.Kind,
                    open.Application,
                    open.WindowTitle,
                    open.SessionId));
            }

            open = null;
        }

        void CloseOpenWithCrashCap(DateTimeOffset eventTimestamp)
        {
            if (open is null)
            {
                return;
            }

            var capEnd = open.Start + CrashCap;
            var end = eventTimestamp < capEnd ? eventTimestamp : capEnd;
            CloseOpen(end);
        }

        void TruncateActiveBackTo(DateTimeOffset cutoff)
        {
            if (open is not null)
            {
                if (open.Start < cutoff)
                {
                    CloseOpen(cutoff);
                }
                else
                {
                    open = null;
                }
            }

            while (rawSpans.Count > 0)
            {
                var prev = rawSpans[^1];
                if (prev.Kind != SpanKind.Active || prev.End <= cutoff)
                {
                    break;
                }

                if (hardBoundary.HasValue && prev.Start < hardBoundary.Value)
                {
                    break;
                }

                if (prev.Start >= cutoff)
                {
                    rawSpans.RemoveAt(rawSpans.Count - 1);
                }
                else
                {
                    rawSpans[^1] = prev with { End = cutoff };
                    break;
                }
            }
        }

        void AdvanceHardBoundary(DateTimeOffset timestamp)
        {
            if (!hardBoundary.HasValue || timestamp > hardBoundary.Value)
            {
                hardBoundary = timestamp;
            }
        }

        foreach (var activityEvent in ordered)
        {
            var eventSessionId = GetEffectiveSessionId(activityEvent);

            if (open is not null && IsDifferentSession(open.SessionId, eventSessionId))
            {
                CloseOpenWithCrashCap(activityEvent.Timestamp);
                lastWindow = null;
                lastWindowSessionId = null;
                AdvanceHardBoundary(activityEvent.Timestamp);
            }
            else if (lastWindow.HasValue && IsDifferentSession(lastWindowSessionId, eventSessionId))
            {
                lastWindow = null;
                lastWindowSessionId = null;
                AdvanceHardBoundary(activityEvent.Timestamp);
            }

            switch (activityEvent.Type)
            {
                case EventType.MonitoringStarted:
                    if (open is not null)
                    {
                        CloseOpenWithCrashCap(activityEvent.Timestamp);
                    }

                    lastWindow = null;
                    lastWindowSessionId = null;
                    AdvanceHardBoundary(activityEvent.Timestamp);
                    break;

                case EventType.MonitoringStopped:
                    CloseOpen(activityEvent.Timestamp);
                    lastWindow = null;
                    lastWindowSessionId = null;
                    AdvanceHardBoundary(activityEvent.Timestamp);
                    break;

                case EventType.SystemSuspended:
                    CloseOpen(activityEvent.Timestamp);
                    AdvanceHardBoundary(activityEvent.Timestamp);
                    break;

                case EventType.SystemResumed:
                    CloseOpen(activityEvent.Timestamp);
                    AdvanceHardBoundary(activityEvent.Timestamp);
                    if (lastWindow.HasValue)
                    {
                        open = new OpenSpan
                        {
                            Start = activityEvent.Timestamp,
                            Kind = SpanKind.Active,
                            Application = lastWindow.Value.Application,
                            WindowTitle = lastWindow.Value.WindowTitle,
                            SessionId = eventSessionId ?? lastWindowSessionId
                        };
                    }

                    break;

                case EventType.WindowChanged:
                    CloseOpen(activityEvent.Timestamp);
                    var rawApp = activityEvent.Payload.Get("application");
                    var application = string.IsNullOrWhiteSpace(rawApp) ? "Unknown" : rawApp;
                    var windowTitle = activityEvent.Payload.Get("windowTitle");
                    lastWindow = new WindowInfo(application, windowTitle);
                    lastWindowSessionId = eventSessionId;
                    open = new OpenSpan
                    {
                        Start = activityEvent.Timestamp,
                        Kind = SpanKind.Active,
                        Application = application,
                        WindowTitle = windowTitle,
                        SessionId = eventSessionId
                    };
                    break;

                case EventType.IdleStarted:
                    if (open is { Kind: SpanKind.Idle })
                    {
                        break;
                    }

                    var idleStart = ResolveIdleStart(activityEvent);
                    if (idleStart > activityEvent.Timestamp)
                    {
                        idleStart = activityEvent.Timestamp;
                    }

                    if (hardBoundary.HasValue && idleStart < hardBoundary.Value)
                    {
                        idleStart = hardBoundary.Value;
                    }

                    TruncateActiveBackTo(idleStart);
                    open = new OpenSpan
                    {
                        Start = idleStart,
                        Kind = SpanKind.Idle,
                        SessionId = eventSessionId ?? lastWindowSessionId
                    };
                    break;

                case EventType.IdleEnded:
                    CloseOpen(activityEvent.Timestamp);
                    AdvanceHardBoundary(activityEvent.Timestamp);
                    if (lastWindow.HasValue)
                    {
                        open = new OpenSpan
                        {
                            Start = activityEvent.Timestamp,
                            Kind = SpanKind.Active,
                            Application = lastWindow.Value.Application,
                            WindowTitle = lastWindow.Value.WindowTitle,
                            SessionId = eventSessionId ?? lastWindowSessionId
                        };
                    }

                    break;

                default:
                    if (open is not null &&
                        !open.FirstFollowingEvent.HasValue &&
                        activityEvent.Timestamp > open.Start)
                    {
                        open.FirstFollowingEvent = activityEvent.Timestamp;
                    }

                    break;
            }
        }

        if (open is not null)
        {
            if (now.HasValue)
            {
                CloseOpen(now.Value);
            }
            else
            {
                var capEnd = open.Start + CrashCap;
                var end = open.FirstFollowingEvent.HasValue && open.FirstFollowingEvent.Value < capEnd
                    ? open.FirstFollowingEvent.Value
                    : capEnd;
                CloseOpen(end);
            }
        }

        return rawSpans;
    }

    private static ActivitySpan CreateSpan(
        RawSpan raw,
        DateOnly localDate,
        DateTimeOffset start,
        DateTimeOffset end,
        ISpanLabeler labeler)
    {
        SpanLabel? label = raw.Kind == SpanKind.Active && raw.Application is not null
            ? labeler.Label(raw.Application, raw.WindowTitle)
            : null;

        return new ActivitySpan
        {
            LocalDate = localDate,
            Start = start,
            End = end,
            Kind = raw.Kind,
            Application = raw.Kind == SpanKind.Active ? raw.Application : null,
            WindowTitle = raw.Kind == SpanKind.Active ? raw.WindowTitle : null,
            Category = label?.Category,
            GoalId = label?.GoalId,
            SessionId = raw.SessionId
        };
    }

    private static DateTimeOffset ResolveIdleStart(ActivityEvent idleStartedEvent)
    {
        var rawIdleSince = idleStartedEvent.Payload.Get("idleSince");
        if (!string.IsNullOrWhiteSpace(rawIdleSince) &&
            DateTimeOffset.TryParse(
                rawIdleSince,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var parsed))
        {
            return parsed;
        }

        return idleStartedEvent.Timestamp - DefaultIdleBackdate;
    }

    private static Guid? GetEffectiveSessionId(ActivityEvent activityEvent)
    {
        if (activityEvent.SessionId.HasValue)
        {
            return activityEvent.SessionId;
        }

        var payloadSession = activityEvent.Payload.Get("sessionId");
        return Guid.TryParse(payloadSession, out var parsed) ? parsed : null;
    }

    private static bool IsDifferentSession(Guid? currentSessionId, Guid? nextSessionId) =>
        currentSessionId.HasValue &&
        nextSessionId.HasValue &&
        currentSessionId.Value != nextSessionId.Value;

    private sealed class OpenSpan
    {
        public DateTimeOffset Start { get; init; }

        public SpanKind Kind { get; init; }

        public string? Application { get; init; }

        public string? WindowTitle { get; init; }

        public Guid? SessionId { get; init; }

        public DateTimeOffset? FirstFollowingEvent { get; set; }
    }

    private readonly record struct RawSpan(
        DateTimeOffset Start,
        DateTimeOffset End,
        SpanKind Kind,
        string? Application,
        string? WindowTitle,
        Guid? SessionId);

    private readonly record struct WindowInfo(string Application, string? WindowTitle);
}
