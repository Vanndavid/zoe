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

    private static readonly HashSet<string> ProductiveApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "devenv", "Code", "cursor", "WindowsTerminal", "powershell", "cmd", "notepad++"
    };

    private static readonly HashSet<string> DistractionApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "Discord", "Steam", "Spotify"
    };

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

        var focusLevel = DetermineFocusLevel(activeApp, isIdle, liveSpan);
        var goalAlignment = CalculateGoalAlignment(activeApp, windowTitle, activeGoals);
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
            TimeSinceLastDistraction = lastDistraction,
            Evidence = evidence
        };
    }

    private static string DetermineFocusLevel(
        string? activeApp,
        bool isIdle,
        ActivitySpan? liveSpan)
    {
        if (isIdle)
        {
            return "Low";
        }

        if (activeApp is not null && ProductiveApps.Contains(activeApp))
        {
            return liveSpan is not null && liveSpan.Duration >= HighFocusThreshold
                ? "High"
                : "Medium";
        }

        if (activeApp is not null && DistractionApps.Contains(activeApp))
        {
            return "Low";
        }

        return "Medium";
    }

    private static double CalculateGoalAlignment(
        string? activeApp,
        string? windowTitle,
        IReadOnlyList<Goal> activeGoals)
    {
        if (activeApp is null)
        {
            return 50;
        }

        if (ProductiveApps.Contains(activeApp))
        {
            return 90;
        }

        if (DistractionApps.Contains(activeApp))
        {
            var title = windowTitle ?? string.Empty;
            if (title.Contains("github", StringComparison.OrdinalIgnoreCase) ||
                title.Contains("stackoverflow", StringComparison.OrdinalIgnoreCase) ||
                title.Contains("docs", StringComparison.OrdinalIgnoreCase))
            {
                return 75;
            }

            return 30;
        }

        return activeGoals.Count > 0 ? 60 : 50;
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
                s.Application is not null &&
                DistractionApps.Contains(s.Application))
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
