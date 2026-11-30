using Zoe.Application.Interfaces;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Application.Services.Reviews;

/// <summary>
/// Deterministically aggregates facts for a completed month or quarter:
/// weekly hours per goal, weekly kept-rate trend, hours per <see cref="LifeArea"/>,
/// goal changes from <see cref="EventType.GoalUpdated"/> / <see cref="EventType.GoalCompleted"/>,
/// weekly review changes and how they turned out, and the top 10 memories.
/// </summary>
public sealed class PeriodReviewService : IPeriodReviewService
{
    public const int TopMemoriesLimit = 10;

    private readonly ISpanService _spanService;
    private readonly IGoalRepository _goalRepository;
    private readonly ICommitmentRepository _commitmentRepository;
    private readonly IReflectionRepository _reflectionRepository;
    private readonly IEventStore _eventStore;
    private readonly IMemoryRepository _memoryRepository;
    private readonly TimeProvider _clock;

    public PeriodReviewService(
        ISpanService spanService,
        IGoalRepository goalRepository,
        ICommitmentRepository commitmentRepository,
        IReflectionRepository reflectionRepository,
        IEventStore eventStore,
        IMemoryRepository memoryRepository,
        TimeProvider clock)
    {
        _spanService = spanService ?? throw new ArgumentNullException(nameof(spanService));
        _goalRepository = goalRepository ?? throw new ArgumentNullException(nameof(goalRepository));
        _commitmentRepository = commitmentRepository ?? throw new ArgumentNullException(nameof(commitmentRepository));
        _reflectionRepository = reflectionRepository ?? throw new ArgumentNullException(nameof(reflectionRepository));
        _eventStore = eventStore ?? throw new ArgumentNullException(nameof(eventStore));
        _memoryRepository = memoryRepository ?? throw new ArgumentNullException(nameof(memoryRepository));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    public static DateOnly NormalizePeriodStart(PeriodKind kind, DateOnly date) =>
        kind == PeriodKind.Quarterly
            ? new DateOnly(date.Year, (((date.Month - 1) / 3) * 3) + 1, 1)
            : new DateOnly(date.Year, date.Month, 1);

    public static (DateOnly Start, DateOnly End) GetPeriodRange(PeriodKind kind, DateOnly periodStart)
    {
        var start = NormalizePeriodStart(kind, periodStart);
        var end = kind == PeriodKind.Quarterly
            ? start.AddMonths(3).AddDays(-1)
            : start.AddMonths(1).AddDays(-1);
        return (start, end);
    }

    public static DateOnly PreviousPeriodStart(PeriodKind kind, DateOnly triggerDate)
    {
        var currentStart = NormalizePeriodStart(kind, triggerDate);
        return kind == PeriodKind.Quarterly
            ? currentStart.AddMonths(-3)
            : currentStart.AddMonths(-1);
    }

    public async Task<PeriodFacts> BuildFactsAsync(
        PeriodKind kind,
        DateOnly periodStart,
        CancellationToken ct = default)
    {
        var (start, end) = GetPeriodRange(kind, periodStart);
        var zone = _clock.LocalTimeZone;

        var goals = await _goalRepository.GetAllAsync(ct);
        var goalsById = goals.ToDictionary(g => g.Id);
        var activeGoals = goals.Where(g => g.IsActive).ToList();

        var allSpans = await _spanService.GetSpansAsync(start, end, ct);
        var activeSpans = allSpans
            .Where(s => s.Kind == SpanKind.Active && s.Duration > TimeSpan.Zero && s.LocalDate >= start && s.LocalDate <= end)
            .ToList();

        var allCommitments = await _commitmentRepository.GetRangeAsync(start, end, ct);
        var periodCommitments = allCommitments
            .Where(c => c.LocalDate >= start && c.LocalDate <= end)
            .OrderBy(c => c.LocalDate)
            .ThenBy(c => c.CreatedAt)
            .ToList();

        // 1 & 2. Weekly goal hours and weekly kept-rate trend across slices of [start, end].
        var weeks = BuildWeeklySummaries(start, end, activeGoals, goalsById, activeSpans, periodCommitments);

        // 3. Hours per LifeArea (across all goal-linked active spans in the period, including goals later archived).
        var lifeAreaTotals = new Dictionary<LifeArea, TimeSpan>();
        foreach (var span in activeSpans)
        {
            if (span.GoalId is { } goalId && goalsById.TryGetValue(goalId, out var goal))
            {
                lifeAreaTotals[goal.LifeArea] = lifeAreaTotals.GetValueOrDefault(goal.LifeArea) + span.Duration;
            }
        }

        var lifeAreas = lifeAreaTotals
            .Where(pair => pair.Value > TimeSpan.Zero)
            .OrderByDescending(pair => pair.Value)
            .ThenBy(pair => pair.Key)
            .Select(pair => new LifeAreaTotal(pair.Key, pair.Value))
            .ToList();

        // 4. Goals created, archived, completed, or changed during the period.
        var periodFromInstant = LocalDay.Range(start, zone).Start;
        var periodToInstant = LocalDay.Range(end, zone).End;
        var goalChanges = await CollectGoalChangesAsync(periodFromInstant, periodToInstant, goalsById, ct);

        // 5. Each weekly review's one change and how it turned out.
        var weeklyChanges = await CollectWeeklyChangesAsync(start, end, periodCommitments, ct);

        // 6. Top 10 memories.
        var topMemories = await _memoryRepository.GetRelevantAsync(TopMemoriesLimit, ct);

        return new PeriodFacts(
            Kind: kind,
            PeriodStart: start,
            PeriodEnd: end,
            Weeks: weeks,
            LifeAreas: lifeAreas,
            GoalChanges: goalChanges,
            WeeklyChanges: weeklyChanges,
            TopMemories: topMemories);
    }

    private static IReadOnlyList<PeriodWeekSummary> BuildWeeklySummaries(
        DateOnly start,
        DateOnly end,
        IReadOnlyList<Goal> activeGoals,
        IReadOnlyDictionary<Guid, Goal> goalsById,
        IReadOnlyList<ActivitySpan> activeSpans,
        IReadOnlyList<Commitment> periodCommitments)
    {
        var summaries = new List<PeriodWeekSummary>();
        var cursor = start;

        while (cursor <= end)
        {
            var weekSunday = LocalDay.WeekStart(cursor).AddDays(6);
            var sliceEnd = weekSunday < end ? weekSunday : end;

            var goalDurations = activeGoals.ToDictionary(g => g.Id, _ => TimeSpan.Zero);
            foreach (var span in activeSpans)
            {
                if (span.LocalDate < cursor || span.LocalDate > sliceEnd)
                {
                    continue;
                }

                if (span.GoalId is { } goalId && goalsById.ContainsKey(goalId))
                {
                    goalDurations[goalId] = goalDurations.GetValueOrDefault(goalId) + span.Duration;
                }
            }

            var weekGoals = goalDurations
                .Where(pair => goalsById.ContainsKey(pair.Key))
                .Select(pair =>
                {
                    var goal = goalsById[pair.Key];
                    return new GoalProgress(goal.Id, goal.Name, pair.Value, goal.WeeklyHoursTarget);
                })
                .OrderByDescending(g => g.Time)
                .ThenBy(g => g.GoalName, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var kept = 0;
            var partial = 0;
            var missed = 0;
            foreach (var commitment in periodCommitments)
            {
                if (commitment.LocalDate < cursor || commitment.LocalDate > sliceEnd)
                {
                    continue;
                }

                switch (commitment.Status)
                {
                    case CommitmentStatus.Kept:
                        kept++;
                        break;
                    case CommitmentStatus.Partial:
                        partial++;
                        break;
                    case CommitmentStatus.Missed:
                        missed++;
                        break;
                }
            }

            var resolved = kept + partial + missed;
            var rate = resolved > 0 ? (kept + (0.5 * partial)) / resolved : 0d;

            summaries.Add(new PeriodWeekSummary(
                WeekStart: cursor,
                WeekEnd: sliceEnd,
                Goals: weekGoals,
                KeptRate: new KeptRate(resolved, kept, partial, rate)));

            cursor = sliceEnd.AddDays(1);
        }

        return summaries;
    }

    private async Task<IReadOnlyList<GoalChangeSummary>> CollectGoalChangesAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        IReadOnlyDictionary<Guid, Goal> goalsById,
        CancellationToken ct)
    {
        var updatedEvents = await _eventStore.GetByTypeAsync(EventType.GoalUpdated, from, to, ct);
        var completedEvents = await _eventStore.GetByTypeAsync(EventType.GoalCompleted, from, to, ct);

        var combined = updatedEvents
            .Concat(completedEvents)
            .Where(e => e.Timestamp >= from && e.Timestamp < to)
            .OrderBy(e => e.Timestamp)
            .ToList();

        var results = new List<GoalChangeSummary>();
        var seen = new HashSet<(Guid GoalId, string ChangeKind)>();

        foreach (var ev in combined)
        {
            if (!Guid.TryParse(ev.Payload.Get("goalId"), out var goalId))
            {
                continue;
            }

            goalsById.TryGetValue(goalId, out var goal);
            var goalName = goal?.Name ?? goalId.ToString();

            string changeKind;
            if (ev.Type == EventType.GoalCompleted)
            {
                changeKind = "completed";
            }
            else if (goal is not null && Math.Abs((ev.Timestamp - goal.CreatedAt).TotalSeconds) <= 2)
            {
                changeKind = "created";
            }
            else if (goal is not null && !goal.IsActive && goal.CompletedAt is null)
            {
                changeKind = "archived";
            }
            else
            {
                changeKind = "changed";
            }

            if (seen.Add((goalId, changeKind)))
            {
                results.Add(new GoalChangeSummary(goalId, goalName, changeKind, ev.Timestamp));
            }
        }

        return results;
    }

    private async Task<IReadOnlyList<WeeklyChangeOutcome>> CollectWeeklyChangesAsync(
        DateOnly start,
        DateOnly end,
        IReadOnlyList<Commitment> periodCommitments,
        CancellationToken ct)
    {
        var outcomes = new List<WeeklyChangeOutcome>();
        var seenTexts = new HashSet<(DateOnly WeekStart, string Text)>();

        foreach (var commitment in periodCommitments.Where(c => c.Source == CommitmentSource.Review))
        {
            var weekStart = LocalDay.WeekStart(commitment.LocalDate);
            var text = commitment.Text.Trim();
            if (text.Length > 0 && seenTexts.Add((weekStart, text)))
            {
                outcomes.Add(new WeeklyChangeOutcome(
                    WeekStart: weekStart,
                    ChangeText: text,
                    OutcomeStatus: commitment.Status,
                    OutcomeReason: commitment.OutcomeReason));
            }
        }

        // Also surface any weekly review drafts that noted a "One change for next week:" even if not added as a commitment.
        var weeklyReflections = await _reflectionRepository.GetRangeAsync(start, end, ReflectionKind.Weekly, ct);
        foreach (var reflection in weeklyReflections.OrderBy(r => r.LocalDate))
        {
            var extracted = ExtractOneChangeFromDraft(reflection.Draft);
            if (string.IsNullOrWhiteSpace(extracted))
            {
                continue;
            }

            var weekStart = LocalDay.WeekStart(reflection.LocalDate);
            if (seenTexts.Add((weekStart, extracted)))
            {
                outcomes.Add(new WeeklyChangeOutcome(
                    WeekStart: weekStart,
                    ChangeText: extracted,
                    OutcomeStatus: null,
                    OutcomeReason: null));
            }
        }

        return outcomes
            .OrderBy(o => o.WeekStart)
            .ToList();
    }

    internal static string? ExtractOneChangeFromDraft(string? draft)
    {
        if (string.IsNullOrWhiteSpace(draft))
        {
            return null;
        }

        const string marker = "One change for next week:";
        var index = draft.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
        {
            return null;
        }

        var after = draft[(index + marker.Length)..].TrimStart('\r', '\n', ' ');
        var lineEnd = after.IndexOfAny(['\r', '\n']);
        var line = (lineEnd >= 0 ? after[..lineEnd] : after).Trim();
        return line.Length > 0 ? line : null;
    }
}
