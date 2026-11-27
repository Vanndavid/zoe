using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Application.Services;

public sealed class StatisticsService : IStatisticsService
{
    private readonly ISpanService _spanService;

    private static readonly HashSet<string> ProductiveApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "devenv", "Code", "cursor", "WindowsTerminal", "powershell", "cmd"
    };

    public StatisticsService(ISpanService spanService)
    {
        _spanService = spanService;
    }

    public async Task<DailySummary> GetDailySummaryAsync(
        DateOnly date,
        CancellationToken cancellationToken = default)
    {
        var spans = await _spanService.GetSpansAsync(date, cancellationToken);
        return BuildDailySummary(date, spans);
    }

    public async Task<WeeklySummary> GetWeeklySummaryAsync(
        DateOnly weekStart,
        CancellationToken cancellationToken = default)
    {
        var weekEnd = weekStart.AddDays(6);
        var spans = await _spanService.GetSpansAsync(weekStart, weekEnd, cancellationToken);
        var spansByDate = spans
            .GroupBy(span => span.LocalDate)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<ActivitySpan>)group.ToList());

        var dailySummaries = new List<DailySummary>(7);
        for (var i = 0; i < 7; i++)
        {
            var date = weekStart.AddDays(i);
            var daySpans = spansByDate.GetValueOrDefault(date, Array.Empty<ActivitySpan>());
            dailySummaries.Add(BuildDailySummary(date, daySpans));
        }

        var totalFocus = dailySummaries.Aggregate(TimeSpan.Zero, (t, d) => t + d.FocusTime);
        var avgAlignment = dailySummaries.Average(d => d.GoalAlignmentPercent);

        return new WeeklySummary
        {
            WeekStart = weekStart,
            WeekEnd = weekEnd,
            TotalFocusTime = totalFocus,
            AverageGoalAlignmentPercent = Math.Round(avgAlignment, 1),
            DailySummaries = dailySummaries,
            Patterns = ExtractPatterns(dailySummaries),
            NarrativeSummary = BuildWeeklyNarrative(weekStart, totalFocus, avgAlignment, dailySummaries)
        };
    }

    private static DailySummary BuildDailySummary(DateOnly date, IReadOnlyList<ActivitySpan> spans)
    {
        var appDurations = new Dictionary<string, TimeSpan>(StringComparer.OrdinalIgnoreCase);
        var appSpanCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var idleTime = TimeSpan.Zero;

        foreach (var span in spans)
        {
            if (span.Duration <= TimeSpan.Zero)
            {
                continue;
            }

            if (span.Kind == SpanKind.Idle)
            {
                idleTime += span.Duration;
                continue;
            }

            var app = string.IsNullOrWhiteSpace(span.Application) ? "Unknown" : span.Application;
            appDurations[app] = appDurations.GetValueOrDefault(app) + span.Duration;
            appSpanCounts[app] = appSpanCounts.GetValueOrDefault(app) + 1;
        }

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
                EventCount = appSpanCounts.GetValueOrDefault(pair.Key)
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
