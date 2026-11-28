using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.AI.Prompts;

public sealed record GoalSummary(
    string Name,
    string Why,
    GoalHorizon Horizon,
    double? WeeklyHoursTarget,
    double HoursThisWeek);

public sealed record CoachingContext(
    DateOnly From,
    DateOnly To,
    IReadOnlyList<GoalSummary> Goals,
    IReadOnlyList<CategoryTotal> Categories,
    IReadOnlyList<(string Activity, TimeSpan Time)> TopActivities,
    IReadOnlyList<Commitment> Commitments,
    string LifeProfile);

public interface ICoachingContextBuilder
{
    Task<CoachingContext> ForDayAsync(DateOnly date, CancellationToken ct = default);

    Task<CoachingContext> ForWeekAsync(DateOnly weekStart, CancellationToken ct = default);
}
