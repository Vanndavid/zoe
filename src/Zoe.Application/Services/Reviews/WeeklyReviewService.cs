using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Zoe.Application.Interfaces;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Application.Services.Reviews;

/// <summary>
/// Deterministically collects the weekly facts for a Monday-to-Sunday week, including goal progress,
/// commitment outcomes, kept rate, streak, silent days, miss patterns, best day, user reasons, and
/// any registered <see cref="IWeeklyReviewSection"/> contributions.
/// </summary>
public sealed class WeeklyReviewService : IWeeklyReviewService
{
    public const int MaxReasons = 10;

    public const string MorningBucket = "before 12:00";
    public const string AfternoonBucket = "12:00–17:00";
    public const string EveningBucket = "after 17:00";

    private static readonly TimeOnly Noon = new(12, 0);
    private static readonly TimeOnly FivePm = new(17, 0);

    private readonly IGoalProgressService _goalProgressService;
    private readonly ICommitmentRepository _commitmentRepository;
    private readonly ICheckInStatsService _statsService;
    private readonly ICheckInDayService _checkInDayService;
    private readonly IReadOnlyList<IWeeklyReviewSection> _sections;
    private readonly TimeProvider _clock;
    private readonly ILogger<WeeklyReviewService> _logger;

    public WeeklyReviewService(
        IGoalProgressService goalProgressService,
        ICommitmentRepository commitmentRepository,
        ICheckInStatsService statsService,
        ICheckInDayService checkInDayService,
        TimeProvider clock,
        IEnumerable<IWeeklyReviewSection>? sections = null,
        ILogger<WeeklyReviewService>? logger = null)
    {
        _goalProgressService = goalProgressService ?? throw new ArgumentNullException(nameof(goalProgressService));
        _commitmentRepository = commitmentRepository ?? throw new ArgumentNullException(nameof(commitmentRepository));
        _statsService = statsService ?? throw new ArgumentNullException(nameof(statsService));
        _checkInDayService = checkInDayService ?? throw new ArgumentNullException(nameof(checkInDayService));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _sections = sections?.ToList() ?? [];
        _logger = logger ?? NullLogger<WeeklyReviewService>.Instance;
    }

    public async Task<WeeklyFacts> BuildFactsAsync(DateOnly weekStart, CancellationToken ct = default)
    {
        var monday = LocalDay.WeekStart(weekStart);
        var sunday = monday.AddDays(6);
        var zone = _clock.LocalTimeZone;

        var weekProgress = await _goalProgressService.GetWeekAsync(monday, ct);
        var rawCommitments = await _commitmentRepository.GetRangeAsync(monday, sunday, ct);
        var commitments = rawCommitments
            .Where(c => c.LocalDate >= monday && c.LocalDate <= sunday)
            .OrderBy(c => c.LocalDate)
            .ThenBy(c => c.CreatedAt)
            .ThenBy(c => c.Id)
            .ToList();

        var keptRate = await _statsService.GetKeptRateAsync(sunday, days: 7, ct);
        var streak = await _statsService.GetStreakAsync(sunday, ct);
        var dayStatuses = await _checkInDayService.GetRangeAsync(monday, sunday, ct);
        var silentDays = dayStatuses.Count(day => day.Status == CheckInDayStatus.Silent);

        var outcomes = new Dictionary<CommitmentStatus, int>
        {
            [CommitmentStatus.Kept] = 0,
            [CommitmentStatus.Partial] = 0,
            [CommitmentStatus.Missed] = 0,
            [CommitmentStatus.Renegotiated] = 0,
            [CommitmentStatus.NoAnswer] = 0
        };

        var missesByWeekday = new Dictionary<DayOfWeek, int>();
        var missesByTimeOfDay = new Dictionary<string, int>(StringComparer.Ordinal);
        var missesByGoal = new Dictionary<Guid, int>();
        var reasons = new List<string>(MaxReasons);

        foreach (var commitment in commitments)
        {
            outcomes[commitment.Status] = outcomes.GetValueOrDefault(commitment.Status) + 1;

            if (commitment.Status == CommitmentStatus.Missed)
            {
                var weekday = commitment.LocalDate.DayOfWeek;
                missesByWeekday[weekday] = missesByWeekday.GetValueOrDefault(weekday) + 1;

                var bucket = BucketDueTime(commitment.DueAt, zone);
                missesByTimeOfDay[bucket] = missesByTimeOfDay.GetValueOrDefault(bucket) + 1;

                if (commitment.GoalId is { } goalId)
                {
                    missesByGoal[goalId] = missesByGoal.GetValueOrDefault(goalId) + 1;
                }
            }

            if (reasons.Count < MaxReasons && !string.IsNullOrWhiteSpace(commitment.OutcomeReason))
            {
                reasons.Add(commitment.OutcomeReason.Trim());
            }
        }

        var bestDay = await ComputeBestDayAsync(monday, commitments, ct);
        var sections = await BuildSectionsAsync(monday, ct);

        return new WeeklyFacts(
            WeekStart: monday,
            Goals: weekProgress.Goals,
            Outcomes: outcomes,
            KeptRate: keptRate,
            Streak: streak,
            SilentDays: silentDays,
            MissesByWeekday: missesByWeekday,
            MissesByTimeOfDay: missesByTimeOfDay,
            MissesByGoal: missesByGoal,
            Reasons: reasons,
            Sections: sections)
        {
            BestDay = bestDay
        };
    }

    public static string BucketDueTime(DateTimeOffset dueAt, TimeZoneInfo zone)
    {
        var localDue = TimeZoneInfo.ConvertTime(dueAt, zone);
        var time = TimeOnly.FromDateTime(localDue.DateTime);

        if (time < Noon)
        {
            return MorningBucket;
        }

        if (time <= FivePm)
        {
            return AfternoonBucket;
        }

        return EveningBucket;
    }

    private async Task<DateOnly?> ComputeBestDayAsync(
        DateOnly monday,
        IReadOnlyList<Commitment> commitments,
        CancellationToken ct)
    {
        var commitmentsByDay = commitments
            .GroupBy(c => c.LocalDate)
            .ToDictionary(g => g.Key, g => g.ToList());

        DateOnly? bestDay = null;
        var bestScore = (KeptPoints: -1, MissedPenalty: int.MinValue, GoalTicks: -1L, ActiveTicks: -1L);

        for (var offset = 0; offset < 7; offset++)
        {
            var date = monday.AddDays(offset);
            var keptPoints = 0;
            var missedCount = 0;

            if (commitmentsByDay.TryGetValue(date, out var dayCommitments))
            {
                foreach (var commitment in dayCommitments)
                {
                    switch (commitment.Status)
                    {
                        case CommitmentStatus.Kept:
                            keptPoints += 2;
                            break;
                        case CommitmentStatus.Partial:
                            keptPoints += 1;
                            break;
                        case CommitmentStatus.Missed:
                            missedCount++;
                            break;
                    }
                }
            }

            var dayProgress = await _goalProgressService.GetDayAsync(date, ct);
            var goalTicks = 0L;
            foreach (var goal in dayProgress.Goals)
            {
                if (goal.Time > TimeSpan.Zero)
                {
                    goalTicks += goal.Time.Ticks;
                }
            }

            var activeTicks = dayProgress.Active > TimeSpan.Zero ? dayProgress.Active.Ticks : 0L;
            if (keptPoints == 0 && goalTicks == 0 && activeTicks == 0)
            {
                continue;
            }

            var candidate = (KeptPoints: keptPoints, MissedPenalty: -missedCount, GoalTicks: goalTicks, ActiveTicks: activeTicks);
            if (bestDay is null || candidate.CompareTo(bestScore) > 0)
            {
                bestDay = date;
                bestScore = candidate;
            }
        }

        return bestDay;
    }

    private async Task<IReadOnlyList<(string Name, string Text)>> BuildSectionsAsync(
        DateOnly monday,
        CancellationToken ct)
    {
        if (_sections.Count == 0)
        {
            return [];
        }

        var results = new List<(string Name, string Text)>();
        foreach (var section in _sections)
        {
            if (string.IsNullOrWhiteSpace(section.Name))
            {
                continue;
            }

            try
            {
                var text = await section.BuildAsync(monday, ct);
                if (!string.IsNullOrWhiteSpace(text))
                {
                    results.Add((section.Name.Trim(), text.Trim()));
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Weekly review section {SectionName} failed for week {WeekStart}; omitting section",
                    section.Name,
                    monday);
            }
        }

        return results;
    }
}
