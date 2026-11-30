using System.Globalization;
using Zoe.Application.Interfaces;
using Zoe.Application.Time;
using Zoe.Domain.Enums;

namespace Zoe.Application.Services.Reviews;

/// <summary>
/// Deterministically detects active goals that have been repeatedly slipping across commitments
/// or weekly hour targets, while respecting the 3-week "Keep" dismissal cooldown.
/// </summary>
public sealed class GoalStrugglingDetector : IGoalStrugglingDetector
{
    public const int CommitmentLookbackDays = 14;
    public const int StrugglingCommitmentThreshold = 3;
    public const int ConsecutiveLowTargetWeeks = 3;
    public const double LowTargetRatio = 0.5;
    public const int KeepCooldownDays = 21;

    private readonly IGoalRepository _goalRepository;
    private readonly ICommitmentRepository _commitmentRepository;
    private readonly IGoalProgressService _goalProgressService;
    private readonly IEventStore _eventStore;
    private readonly TimeProvider _clock;

    public GoalStrugglingDetector(
        IGoalRepository goalRepository,
        ICommitmentRepository commitmentRepository,
        IGoalProgressService goalProgressService,
        IEventStore eventStore,
        TimeProvider clock)
    {
        _goalRepository = goalRepository ?? throw new ArgumentNullException(nameof(goalRepository));
        _commitmentRepository = commitmentRepository ?? throw new ArgumentNullException(nameof(commitmentRepository));
        _goalProgressService = goalProgressService ?? throw new ArgumentNullException(nameof(goalProgressService));
        _eventStore = eventStore ?? throw new ArgumentNullException(nameof(eventStore));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    public async Task<IReadOnlyList<GoalStruggle>> DetectAsync(DateOnly weekStart, CancellationToken ct = default)
    {
        var monday = LocalDay.WeekStart(weekStart);
        var sunday = monday.AddDays(6);
        var zone = _clock.LocalTimeZone;

        var allGoals = await _goalRepository.GetAllAsync(ct);
        var activeGoals = allGoals
            .Where(g => g.IsActive && g.CompletedAt is null)
            .OrderBy(g => g.Priority)
            .ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(g => g.Id)
            .ToList();

        if (activeGoals.Count == 0)
        {
            return [];
        }

        // Skip goals the user chose to "Keep" within the last 3 weeks (21 local days ending on sunday).
        var dismissCutoff = LocalDay.Range(sunday.AddDays(-(KeepCooldownDays - 1)), zone).Start;
        var dismissEvents = await _eventStore.GetByTypeAsync(
            EventType.GoalStruggleDismissed,
            from: dismissCutoff,
            to: null,
            cancellationToken: ct);

        var dismissedGoalIds = new HashSet<Guid>();
        foreach (var ev in dismissEvents)
        {
            if (ev.Timestamp >= dismissCutoff
                && Guid.TryParse(ev.Payload.Get("goalId"), out var goalId))
            {
                dismissedGoalIds.Add(goalId);
            }
        }

        var candidateGoals = activeGoals
            .Where(g => !dismissedGoalIds.Contains(g.Id))
            .ToList();

        if (candidateGoals.Count == 0)
        {
            return [];
        }

        // Rule 1: at least 3 commitments with that GoalId in the last 14 days ended Missed, Renegotiated, or NoAnswer.
        var fourteenDayStart = sunday.AddDays(-(CommitmentLookbackDays - 1));
        var recentCommitments = await _commitmentRepository.GetRangeAsync(fourteenDayStart, sunday, ct);
        var slippedByGoal = new Dictionary<Guid, (int Missed, int Renegotiated, int NoAnswer)>();

        foreach (var commitment in recentCommitments)
        {
            if (commitment.GoalId is not { } goalId
                || commitment.LocalDate < fourteenDayStart
                || commitment.LocalDate > sunday)
            {
                continue;
            }

            var current = slippedByGoal.GetValueOrDefault(goalId);
            switch (commitment.Status)
            {
                case CommitmentStatus.Missed:
                    slippedByGoal[goalId] = (current.Missed + 1, current.Renegotiated, current.NoAnswer);
                    break;
                case CommitmentStatus.Renegotiated:
                    slippedByGoal[goalId] = (current.Missed, current.Renegotiated + 1, current.NoAnswer);
                    break;
                case CommitmentStatus.NoAnswer:
                    slippedByGoal[goalId] = (current.Missed, current.Renegotiated, current.NoAnswer + 1);
                    break;
            }
        }

        // Rule 2: WeeklyHoursTarget is set and actual hours were under 50% of it for 3 completed weeks in a row.
        var goalsWithTargets = candidateGoals.Where(g => g.WeeklyHoursTarget is > 0).ToList();
        var weeklyHoursByGoal = new Dictionary<Guid, double[]>();

        if (goalsWithTargets.Count > 0)
        {
            var weekStarts = new DateOnly[ConsecutiveLowTargetWeeks];
            for (var i = 0; i < ConsecutiveLowTargetWeeks; i++)
            {
                // Oldest to newest: week-2, week-1, week0.
                weekStarts[i] = monday.AddDays(-7 * (ConsecutiveLowTargetWeeks - 1 - i));
            }

            var weekProgresses = new WeekProgress[ConsecutiveLowTargetWeeks];
            for (var i = 0; i < ConsecutiveLowTargetWeeks; i++)
            {
                weekProgresses[i] = await _goalProgressService.GetWeekAsync(weekStarts[i], ct);
            }

            foreach (var goal in goalsWithTargets)
            {
                var hours = new double[ConsecutiveLowTargetWeeks];
                for (var i = 0; i < ConsecutiveLowTargetWeeks; i++)
                {
                    var match = weekProgresses[i].Goals.FirstOrDefault(p => p.GoalId == goal.Id);
                    hours[i] = match?.Time.TotalHours ?? 0d;
                }

                weeklyHoursByGoal[goal.Id] = hours;
            }
        }

        var results = new List<GoalStruggle>();
        foreach (var goal in candidateGoals)
        {
            var reasons = new List<string>(2);

            if (slippedByGoal.TryGetValue(goal.Id, out var counts))
            {
                var totalSlipped = counts.Missed + counts.Renegotiated + counts.NoAnswer;
                if (totalSlipped >= StrugglingCommitmentThreshold)
                {
                    reasons.Add(FormatCommitmentReason(totalSlipped, counts));
                }
            }

            if (goal.WeeklyHoursTarget is > 0
                && weeklyHoursByGoal.TryGetValue(goal.Id, out var weekHours))
            {
                var halfTarget = goal.WeeklyHoursTarget.Value * LowTargetRatio;
                if (weekHours.All(h => h < halfTarget))
                {
                    var hoursSummary = string.Join(
                        ", ",
                        weekHours.Select(h => $"{h.ToString("0.#", CultureInfo.InvariantCulture)}h"));
                    var targetText = goal.WeeklyHoursTarget.Value.ToString("0.#", CultureInfo.InvariantCulture);
                    reasons.Add($"Under 50% of the {targetText}h/week target for {ConsecutiveLowTargetWeeks} weeks in a row ({hoursSummary}).");
                }
            }

            if (reasons.Count > 0)
            {
                results.Add(new GoalStruggle(goal.Id, string.Join(" ", reasons)));
            }
        }

        return results;
    }

    private static string FormatCommitmentReason(int total, (int Missed, int Renegotiated, int NoAnswer) counts)
    {
        var parts = new List<string>(3);
        if (counts.Missed > 0)
        {
            parts.Add($"{counts.Missed} missed");
        }

        if (counts.Renegotiated > 0)
        {
            parts.Add($"{counts.Renegotiated} moved");
        }

        if (counts.NoAnswer > 0)
        {
            parts.Add($"{counts.NoAnswer} unanswered");
        }

        return $"{total} commitments in the last {CommitmentLookbackDays} days didn't land ({string.Join(", ", parts)}).";
    }
}
