namespace Zoe.Application.Interfaces;

public sealed record GoalStruggle(Guid GoalId, string Reason);

public interface IGoalStrugglingDetector
{
    Task<IReadOnlyList<GoalStruggle>> DetectAsync(DateOnly weekStart, CancellationToken ct = default);
}
