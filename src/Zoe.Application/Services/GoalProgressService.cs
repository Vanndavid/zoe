using Zoe.Application.Interfaces;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Application.Services;

public sealed class GoalProgressService : IGoalProgressService
{
    private readonly ISpanService _spanService;
    private readonly IGoalRepository _goalRepository;

    public GoalProgressService(ISpanService spanService, IGoalRepository goalRepository)
    {
        _spanService = spanService ?? throw new ArgumentNullException(nameof(spanService));
        _goalRepository = goalRepository ?? throw new ArgumentNullException(nameof(goalRepository));
    }

    public async Task<DayProgress> GetDayAsync(DateOnly date, CancellationToken ct = default)
    {
        var spans = await _spanService.GetSpansAsync(date, ct);
        var goals = await _goalRepository.GetAllAsync(ct);

        var (goalProgress, categories, active, idle) = Aggregate(spans, goals);
        return new DayProgress(date, goalProgress, categories, active, idle);
    }

    public async Task<WeekProgress> GetWeekAsync(DateOnly anyDayInWeek, CancellationToken ct = default)
    {
        var weekStart = LocalDay.WeekStart(anyDayInWeek);
        var weekEnd = weekStart.AddDays(6);

        var spans = await _spanService.GetSpansAsync(weekStart, weekEnd, ct);
        var goals = await _goalRepository.GetAllAsync(ct);

        var (goalProgress, categories, _, _) = Aggregate(spans, goals);
        return new WeekProgress(weekStart, goalProgress, categories);
    }

    private static (
        IReadOnlyList<GoalProgress> Goals,
        IReadOnlyList<CategoryTotal> Categories,
        TimeSpan Active,
        TimeSpan Idle) Aggregate(
        IReadOnlyList<ActivitySpan> spans,
        IReadOnlyList<Goal> goals)
    {
        var activeGoals = goals.Where(goal => goal.IsActive).ToList();
        var goalDurations = activeGoals.ToDictionary(goal => goal.Id, _ => TimeSpan.Zero);
        var categoryDurations = new Dictionary<ActivityCategory, TimeSpan>();
        var activeTotal = TimeSpan.Zero;
        var idleTotal = TimeSpan.Zero;

        foreach (var span in spans)
        {
            var duration = span.Duration;
            if (duration <= TimeSpan.Zero)
            {
                continue;
            }

            if (span.Kind == SpanKind.Idle)
            {
                idleTotal += duration;
                continue;
            }

            if (span.Kind != SpanKind.Active)
            {
                continue;
            }

            activeTotal += duration;

            if (span.GoalId is { } goalId && goalDurations.TryGetValue(goalId, out var currentGoalTime))
            {
                goalDurations[goalId] = currentGoalTime + duration;
            }

            var category = ActivityCategories.Of(span);
            categoryDurations[category] = categoryDurations.GetValueOrDefault(category) + duration;
        }

        var goalProgress = activeGoals
            .Select(goal => new GoalProgress(
                goal.Id,
                goal.Name,
                goalDurations[goal.Id],
                goal.WeeklyHoursTarget))
            .ToList();

        var categories = categoryDurations
            .Where(pair => pair.Value > TimeSpan.Zero)
            .OrderByDescending(pair => pair.Value)
            .ThenBy(pair => pair.Key)
            .Select(pair => new CategoryTotal(pair.Key, pair.Value))
            .ToList();

        return (goalProgress, categories, activeTotal, idleTotal);
    }
}
