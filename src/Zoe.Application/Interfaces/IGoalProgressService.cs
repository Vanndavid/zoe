using Zoe.Domain.Enums;

namespace Zoe.Application.Interfaces;

public sealed record GoalProgress(Guid GoalId, string GoalName, TimeSpan Time, double? WeeklyHoursTarget);

public sealed record CategoryTotal(ActivityCategory Category, TimeSpan Time);

public sealed record DayProgress(
    DateOnly Date,
    IReadOnlyList<GoalProgress> Goals,
    IReadOnlyList<CategoryTotal> Categories,
    TimeSpan Active,
    TimeSpan Idle);

public sealed record WeekProgress(
    DateOnly WeekStart,
    IReadOnlyList<GoalProgress> Goals,
    IReadOnlyList<CategoryTotal> Categories);

public interface IGoalProgressService
{
    Task<DayProgress> GetDayAsync(DateOnly date, CancellationToken ct = default);

    Task<WeekProgress> GetWeekAsync(DateOnly anyDayInWeek, CancellationToken ct = default);
}
