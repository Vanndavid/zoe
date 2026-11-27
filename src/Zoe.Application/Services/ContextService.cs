using Zoe.Application.Interfaces;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Application.Services;

public sealed class ContextService : IContextService
{
    private static readonly TimeSpan HighFocusThreshold = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan RecentDistractionWindow = TimeSpan.FromHours(2);

    private readonly ISpanService _spanService;
    private readonly IGoalRepository _goalRepository;
    private readonly IPrivacyFilter _privacyFilter;
    private readonly TimeProvider _clock;

    public ContextService(
        ISpanService spanService,
        IGoalRepository goalRepository,
        IPrivacyFilter? privacyFilter = null,
        TimeProvider? clock = null)
    {
        _spanService = spanService;
        _goalRepository = goalRepository;
        _privacyFilter = privacyFilter ?? PrivacyFilter.CreateDefault();
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<Context> GetCurrentContextAsync(CancellationToken cancellationToken = default)
    {
        var now = _clock.GetUtcNow();
        var today = LocalDay.Today(_clock);
        var (dayStart, _) = LocalDay.Range(today, _clock.LocalTimeZone);
        var lookbackStart = now - RecentDistractionWindow;

        var spans = lookbackStart < dayStart
            ? await _spanService.GetSpansAsync(today.AddDays(-1), today, cancellationToken)
            : await _spanService.GetSpansAsync(today, cancellationToken);

        var goals = await _goalRepository.GetAllAsync(cancellationToken);
        var activeGoals = goals.Where(goal => goal.IsActive).ToList();

        var latestSpan = spans.LastOrDefault();
        var liveSpan = latestSpan is not null && latestSpan.End >= now ? latestSpan : null;

        var isIdle = liveSpan?.Kind == SpanKind.Idle;
        var activeApp = liveSpan?.Kind == SpanKind.Active ? liveSpan.Application : null;
        var windowTitle = liveSpan?.Kind == SpanKind.Active ? liveSpan.WindowTitle : null;

        // Spans carry the activity classifier's category, so this agrees with stats and the timeline.
        ActivityCategory? category = liveSpan?.Kind == SpanKind.Active ? ActivityCategories.Of(liveSpan) : null;

        var focusLevel = DetermineFocusLevel(category, isIdle, liveSpan);
        var goalAlignment = CalculateGoalAlignment(activeApp, category, activeGoals);
        var risk = goalAlignment < 50 ? "High" : goalAlignment < 75 ? "Medium" : "Low";
        var state = isIdle ? "Idle" : focusLevel == "High" ? "Deep Work" : "Active";

        var lastDistraction = FindLastDistractionTime(spans, lookbackStart, now);
        var evidence = BuildEvidence(activeApp, windowTitle, activeGoals, lastDistraction);
        var currentActivity = isIdle
            ? "Idle"
            : activeApp is null
                ? "Unknown"
                : _privacyFilter.IsExcluded(activeApp, windowTitle)
                    ? PrivacyFilter.PrivatePlaceholder
                    : activeApp;

        return new Context
        {
            GeneratedAt = now,
            CurrentActivity = currentActivity,
            FocusLevel = focusLevel,
            GoalAlignmentPercent = goalAlignment,
            RiskLevel = risk,
            EstimatedState = state,
            ActiveApplication = activeApp,
            ActiveWindowTitle = windowTitle,
            ActiveCategory = category,
            TimeSinceLastDistraction = lastDistraction,
            Evidence = evidence
        };
    }

    private static string DetermineFocusLevel(
        ActivityCategory? category,
        bool isIdle,
        ActivitySpan? liveSpan)
    {
        if (isIdle)
        {
            return "Low";
        }

        if (category is { } aligned && ActivityCategories.IsAligned(aligned))
        {
            return liveSpan is not null && liveSpan.Duration >= HighFocusThreshold
                ? "High"
                : "Medium";
        }

        return category is ActivityCategory.Distraction or ActivityCategory.Leisure
            ? "Low"
            : "Medium";
    }

    private static double CalculateGoalAlignment(
        string? activeApp,
        ActivityCategory? category,
        IReadOnlyList<Goal> activeGoals)
    {
        if (activeApp is null || category is null)
        {
            return 50;
        }

        return category.Value switch
        {
            ActivityCategory.Work or ActivityCategory.Learning => 90,
            ActivityCategory.Admin or ActivityCategory.Communication => 60,
            ActivityCategory.Leisure => 40,
            ActivityCategory.Distraction => 30,
            // Unknown activity (for example an unrecognised web page) doesn't count against the user.
            _ => activeGoals.Count > 0 ? 60 : 50
        };
    }

    private static TimeSpan? FindLastDistractionTime(
        IReadOnlyList<ActivitySpan> spans,
        DateTimeOffset lookbackStart,
        DateTimeOffset now)
    {
        var lastDistraction = spans
            .Where(s =>
                s.Kind == SpanKind.Active &&
                s.End >= lookbackStart &&
                ActivityCategories.Of(s) == ActivityCategory.Distraction)
            .OrderBy(s => s.End)
            .LastOrDefault();

        if (lastDistraction is null)
        {
            return null;
        }

        var elapsed = now - lastDistraction.End;
        return elapsed < TimeSpan.Zero ? TimeSpan.Zero : elapsed;
    }

    private IReadOnlyList<string> BuildEvidence(
        string? activeApp,
        string? windowTitle,
        IReadOnlyList<Goal> activeGoals,
        TimeSpan? lastDistraction)
    {
        var evidence = new List<string>();

        if (activeApp is not null || !string.IsNullOrWhiteSpace(windowTitle))
        {
            var described = _privacyFilter.Describe(activeApp ?? string.Empty, windowTitle);
            evidence.Add($"Active window: {described}");
        }

        if (activeGoals.Count > 0)
        {
            evidence.Add($"Active goals: {string.Join(", ", activeGoals.Select(g => g.Name))}");
        }

        if (lastDistraction.HasValue)
        {
            evidence.Add($"Last distraction: {lastDistraction.Value.TotalMinutes:F0} minutes ago");
        }

        return evidence;
    }
}
