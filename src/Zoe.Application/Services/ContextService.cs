using System.Globalization;
using Zoe.Application.Interfaces;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Application.Services;

public sealed class ContextService : IContextService
{
    private static readonly TimeSpan HighFocusThreshold = TimeSpan.FromMinutes(20);
    private static readonly TimeSpan RecentDistractionWindow = TimeSpan.FromHours(2);
    private static readonly TimeSpan RecentActivityWindow = TimeSpan.FromMinutes(15);

    private readonly ISpanService _spanService;
    private readonly IGoalRepository _goalRepository;
    private readonly ICommitmentRepository? _commitmentRepository;
    private readonly IPrivacyFilter _privacyFilter;
    private readonly TimeProvider _clock;
    private readonly IEventStore? _eventStore;

    public ContextService(
        ISpanService spanService,
        IGoalRepository goalRepository,
        ICommitmentRepository? commitmentRepository = null,
        IPrivacyFilter? privacyFilter = null,
        TimeProvider? clock = null,
        IEventStore? eventStore = null)
    {
        _spanService = spanService;
        _goalRepository = goalRepository;
        _commitmentRepository = commitmentRepository;
        _privacyFilter = privacyFilter ?? PrivacyFilter.CreateDefault();
        _clock = clock ?? TimeProvider.System;
        _eventStore = eventStore;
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

        var todayOpenCommitments = _commitmentRepository is not null
            ? (await _commitmentRepository.GetForDateAsync(today, cancellationToken))
                .Where(commitment => commitment.Status == CommitmentStatus.Open)
                .ToList()
            : [];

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
        var recentAlignedShare = CalculateRecentAlignedShare(spans, todayOpenCommitments, today, lookbackStart, now);
        var nudgesSnoozedUntil = await FindActiveSnoozeUntilAsync(now, cancellationToken);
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
            TodayOpenCommitments = todayOpenCommitments,
            CurrentSpan = liveSpan,
            RecentAlignedShare = recentAlignedShare,
            NudgesSnoozedUntil = nudgesSnoozedUntil,
            Evidence = evidence
        };
    }

    private async Task<DateTimeOffset?> FindActiveSnoozeUntilAsync(
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (_eventStore is null)
        {
            return null;
        }

        var snoozeEvents = await _eventStore.GetByTypeAsync(
            EventType.NudgeSnoozed,
            cancellationToken: cancellationToken);

        DateTimeOffset? latestUntil = null;
        foreach (var snoozeEvent in snoozeEvents)
        {
            if (snoozeEvent.Timestamp > now)
            {
                continue;
            }

            var rawUntil = snoozeEvent.Payload.Get("until");
            if (!string.IsNullOrWhiteSpace(rawUntil) &&
                DateTimeOffset.TryParse(
                    rawUntil,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind,
                    out var until) &&
                until > now &&
                (!latestUntil.HasValue || until > latestUntil.Value))
            {
                latestUntil = until;
            }
        }

        return latestUntil;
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

    private static double CalculateRecentAlignedShare(
        IReadOnlyList<ActivitySpan> spans,
        IReadOnlyList<Commitment> todayOpenCommitments,
        DateOnly today,
        DateTimeOffset lookbackStart,
        DateTimeOffset now)
    {
        var commitmentGoalIds = todayOpenCommitments
            .Where(commitment => commitment.GoalId.HasValue)
            .Select(commitment => commitment.GoalId!.Value)
            .ToList();

        var remaining = RecentActivityWindow;
        var unaligned = TimeSpan.Zero;

        for (var i = spans.Count - 1; i >= 0 && remaining > TimeSpan.Zero; i--)
        {
            var span = spans[i];
            if (span.Kind != SpanKind.Active)
            {
                continue;
            }

            if (span.LocalDate != today && span.End < lookbackStart)
            {
                continue;
            }

            var end = span.End > now ? now : span.End;
            if (end <= span.Start)
            {
                continue;
            }

            var duration = end - span.Start;
            var take = duration < remaining ? duration : remaining;
            remaining -= take;

            if (!IsAlignedForCommitments(span, commitmentGoalIds))
            {
                unaligned += take;
            }
        }

        var alignedShare = 1.0 - (unaligned.TotalSeconds / RecentActivityWindow.TotalSeconds);
        return Math.Clamp(alignedShare, 0.0, 1.0);
    }

    private static bool IsAlignedForCommitments(
        ActivitySpan span,
        IReadOnlyList<Guid> commitmentGoalIds) =>
        ActivityCategories.IsAligned(ActivityCategories.Of(span)) ||
        (span.GoalId is { } goalId && commitmentGoalIds.Contains(goalId));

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
