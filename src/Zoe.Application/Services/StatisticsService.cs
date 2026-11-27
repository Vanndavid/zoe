using Zoe.Application.Interfaces;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Application.Services;

public sealed class StatisticsService : IStatisticsService
{
    private static readonly TimeSpan LookbackWindow = TimeSpan.FromHours(12);
    private static readonly TimeSpan TrailingWindowCap = TimeSpan.FromMinutes(5);

    private readonly IEventStore _eventStore;
    private readonly TimeProvider _clock;

    private static readonly HashSet<string> ProductiveApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "devenv", "Code", "cursor", "WindowsTerminal", "powershell", "cmd"
    };

    public StatisticsService(IEventStore eventStore, TimeProvider? clock = null)
    {
        _eventStore = eventStore;
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<DailySummary> GetDailySummaryAsync(
        DateOnly date,
        CancellationToken cancellationToken = default)
    {
        var (dayStart, dayEnd) = LocalDay.Range(date, _clock.LocalTimeZone);
        var now = _clock.GetUtcNow();
        var isToday = now >= dayStart && now < dayEnd;
        var isPastDay = now >= dayEnd;
        var effectiveDayEnd = isToday ? now : (isPastDay ? dayEnd : dayStart);

        var events = await _eventStore.GetByTimeRangeAsync(
            dayStart - LookbackWindow,
            dayEnd,
            cancellationToken);

        var ordered = events
            .Where(e => e.Timestamp <= effectiveDayEnd)
            .OrderBy(e => e.Timestamp)
            .ToList();

        var (appDurations, appEventCounts) = CalculateAppUsage(ordered, dayStart, effectiveDayEnd, isPastDay);
        var idleTime = CalculateIdleTime(ordered, dayStart, effectiveDayEnd);
        var activeTime = appDurations.Values.Aggregate(TimeSpan.Zero, (total, duration) => total + duration);

        var focusTime = appDurations
            .Where(pair => ProductiveApps.Contains(pair.Key))
            .Aggregate(TimeSpan.Zero, (total, pair) => total + pair.Value);

        var topApps = appDurations
            .OrderByDescending(pair => pair.Value)
            .Take(5)
            .Select(pair => new AppUsageSummary
            {
                Application = pair.Key,
                Duration = pair.Value,
                EventCount = appEventCounts.GetValueOrDefault(pair.Key)
            })
            .ToList();

        var goalAlignment = activeTime > TimeSpan.Zero
            ? focusTime.TotalSeconds / activeTime.TotalSeconds * 100
            : 0;

        return new DailySummary
        {
            Date = date,
            TotalActiveTime = activeTime,
            TotalIdleTime = idleTime,
            FocusTime = focusTime,
            GoalAlignmentPercent = Math.Round(goalAlignment, 1),
            TopApplications = topApps,
            Highlights = BuildHighlights(topApps, idleTime, focusTime),
            NarrativeSummary = BuildDailyNarrative(date, focusTime, idleTime, topApps, goalAlignment)
        };
    }

    public async Task<WeeklySummary> GetWeeklySummaryAsync(
        DateOnly weekStart,
        CancellationToken cancellationToken = default)
    {
        var dailySummaries = new List<DailySummary>();

        for (var i = 0; i < 7; i++)
        {
            dailySummaries.Add(await GetDailySummaryAsync(weekStart.AddDays(i), cancellationToken));
        }

        var totalFocus = dailySummaries.Aggregate(TimeSpan.Zero, (t, d) => t + d.FocusTime);
        var avgAlignment = dailySummaries.Average(d => d.GoalAlignmentPercent);

        return new WeeklySummary
        {
            WeekStart = weekStart,
            WeekEnd = weekStart.AddDays(6),
            TotalFocusTime = totalFocus,
            AverageGoalAlignmentPercent = Math.Round(avgAlignment, 1),
            DailySummaries = dailySummaries,
            Patterns = ExtractPatterns(dailySummaries),
            NarrativeSummary = BuildWeeklyNarrative(weekStart, totalFocus, avgAlignment, dailySummaries)
        };
    }

    private static (Dictionary<string, TimeSpan> Durations, Dictionary<string, int> EventCounts) CalculateAppUsage(
        IReadOnlyList<ActivityEvent> ordered,
        DateTimeOffset dayStart,
        DateTimeOffset effectiveDayEnd,
        bool isPastDay)
    {
        var durations = new Dictionary<string, TimeSpan>(StringComparer.OrdinalIgnoreCase);
        var eventCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        if (effectiveDayEnd <= dayStart)
        {
            return (durations, eventCounts);
        }

        for (var i = 0; i < ordered.Count; i++)
        {
            var current = ordered[i];
            if (current.Type != EventType.WindowChanged || current.Timestamp >= effectiveDayEnd)
            {
                continue;
            }

            var periodEnd = FindWindowPeriodEnd(ordered, i, effectiveDayEnd, isPastDay);
            var duration = ClipDuration(current.Timestamp, periodEnd, dayStart, effectiveDayEnd);
            if (duration <= TimeSpan.Zero)
            {
                continue;
            }

            var app = current.Payload.Get("application") ?? "Unknown";
            durations[app] = durations.GetValueOrDefault(app) + duration;
            eventCounts[app] = eventCounts.GetValueOrDefault(app) + 1;
        }

        return (durations, eventCounts);
    }

    private static DateTimeOffset FindWindowPeriodEnd(
        IReadOnlyList<ActivityEvent> ordered,
        int index,
        DateTimeOffset effectiveDayEnd,
        bool isPastDay)
    {
        var current = ordered[index];

        for (var j = index + 1; j < ordered.Count; j++)
        {
            var next = ordered[j];
            if (next.Type is EventType.WindowChanged or EventType.IdleStarted ||
                IsDifferentSession(current.SessionId, next.SessionId))
            {
                return next.Timestamp < effectiveDayEnd ? next.Timestamp : effectiveDayEnd;
            }
        }

        if (isPastDay)
        {
            var capped = current.Timestamp + TrailingWindowCap;
            return capped < effectiveDayEnd ? capped : effectiveDayEnd;
        }

        return effectiveDayEnd;
    }

    private static TimeSpan CalculateIdleTime(
        IReadOnlyList<ActivityEvent> ordered,
        DateTimeOffset dayStart,
        DateTimeOffset effectiveDayEnd)
    {
        if (effectiveDayEnd <= dayStart)
        {
            return TimeSpan.Zero;
        }

        var idleTime = TimeSpan.Zero;
        DateTimeOffset? idleStart = null;
        Guid? idleSessionId = null;

        foreach (var activityEvent in ordered)
        {
            if (idleStart.HasValue && IsDifferentSession(idleSessionId, activityEvent.SessionId))
            {
                idleTime += ClipDuration(idleStart.Value, activityEvent.Timestamp, dayStart, effectiveDayEnd);
                idleStart = null;
                idleSessionId = null;
            }

            if (activityEvent.Type == EventType.IdleStarted)
            {
                if (!idleStart.HasValue)
                {
                    idleStart = activityEvent.Timestamp;
                    idleSessionId = activityEvent.SessionId;
                }
            }
            else if (activityEvent.Type is EventType.IdleEnded or EventType.WindowChanged && idleStart.HasValue)
            {
                idleTime += ClipDuration(idleStart.Value, activityEvent.Timestamp, dayStart, effectiveDayEnd);
                idleStart = null;
                idleSessionId = null;
            }
        }

        if (idleStart.HasValue)
        {
            idleTime += ClipDuration(idleStart.Value, effectiveDayEnd, dayStart, effectiveDayEnd);
        }

        return idleTime;
    }

    private static bool IsDifferentSession(Guid? currentSessionId, Guid? nextSessionId) =>
        currentSessionId.HasValue &&
        nextSessionId.HasValue &&
        currentSessionId.Value != nextSessionId.Value;

    private static TimeSpan ClipDuration(
        DateTimeOffset periodStart,
        DateTimeOffset periodEnd,
        DateTimeOffset rangeStart,
        DateTimeOffset rangeEnd)
    {
        var start = periodStart > rangeStart ? periodStart : rangeStart;
        var end = periodEnd < rangeEnd ? periodEnd : rangeEnd;
        return end > start ? end - start : TimeSpan.Zero;
    }

    private static IReadOnlyList<string> BuildHighlights(
        IReadOnlyList<AppUsageSummary> topApps,
        TimeSpan idleTime,
        TimeSpan focusTime)
    {
        var highlights = new List<string>();

        if (topApps.Count > 0)
        {
            highlights.Add($"Most used app: {topApps[0].Application} ({topApps[0].Duration.TotalMinutes:F0} min)");
        }

        highlights.Add($"Focus time: {focusTime.TotalHours:F1} hours");
        highlights.Add($"Idle time: {idleTime.TotalMinutes:F0} minutes");

        return highlights;
    }

    private static string BuildDailyNarrative(
        DateOnly date,
        TimeSpan focusTime,
        TimeSpan idleTime,
        IReadOnlyList<AppUsageSummary> topApps,
        double goalAlignment)
    {
        var topApp = topApps.FirstOrDefault()?.Application ?? "unknown apps";
        return $"On {date:yyyy-MM-dd}, you spent {focusTime.TotalHours:F1}h in focus, " +
               $"{idleTime.TotalMinutes:F0}m idle. Top app: {topApp}. Goal alignment: {goalAlignment:F0}%.";
    }

    private static IReadOnlyList<string> ExtractPatterns(IReadOnlyList<DailySummary> dailySummaries)
    {
        var patterns = new List<string>();
        var bestDay = dailySummaries.MaxBy(d => d.FocusTime);

        if (bestDay is not null)
        {
            patterns.Add($"Most productive day: {bestDay.Date:dddd} ({bestDay.FocusTime.TotalHours:F1}h focus)");
        }

        var avgIdle = dailySummaries.Average(d => d.TotalIdleTime.TotalMinutes);
        patterns.Add($"Average idle time: {avgIdle:F0} minutes/day");

        return patterns;
    }

    private static string BuildWeeklyNarrative(
        DateOnly weekStart,
        TimeSpan totalFocus,
        double avgAlignment,
        IReadOnlyList<DailySummary> dailySummaries)
    {
        var bestDay = dailySummaries.MaxBy(d => d.FocusTime);
        return $"Week of {weekStart:yyyy-MM-dd}: {totalFocus.TotalHours:F1}h total focus, " +
               $"{avgAlignment:F0}% avg goal alignment. Best day: {bestDay?.Date:dddd}.";
    }
}
