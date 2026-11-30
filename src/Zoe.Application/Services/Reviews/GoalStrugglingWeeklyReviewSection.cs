using Zoe.Application.Interfaces;

namespace Zoe.Application.Services.Reviews;

/// <summary>
/// Weekly review section listing active goals flagged by <see cref="IGoalStrugglingDetector"/>
/// along with the deterministic reason each was flagged.
/// </summary>
public sealed class GoalStrugglingWeeklyReviewSection : IWeeklyReviewSection
{
    public const string SectionName = "Goals that may need rethinking";

    private readonly IGoalStrugglingDetector _detector;
    private readonly IGoalRepository _goalRepository;

    public GoalStrugglingWeeklyReviewSection(
        IGoalStrugglingDetector detector,
        IGoalRepository goalRepository)
    {
        _detector = detector ?? throw new ArgumentNullException(nameof(detector));
        _goalRepository = goalRepository ?? throw new ArgumentNullException(nameof(goalRepository));
    }

    public string Name => SectionName;

    public async Task<string?> BuildAsync(DateOnly weekStart, CancellationToken ct = default)
    {
        var struggles = await _detector.DetectAsync(weekStart, ct);
        if (struggles.Count == 0)
        {
            return null;
        }

        var goals = await _goalRepository.GetAllAsync(ct);
        var namesById = goals.ToDictionary(g => g.Id, g => g.Name);

        var lines = new List<string>(struggles.Count);
        foreach (var struggle in struggles)
        {
            var goalName = namesById.TryGetValue(struggle.GoalId, out var name) && !string.IsNullOrWhiteSpace(name)
                ? name
                : struggle.GoalId.ToString();
            lines.Add($"- {goalName}: {struggle.Reason}");
        }

        return string.Join("\n", lines);
    }
}
