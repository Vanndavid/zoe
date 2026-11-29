using Zoe.Domain.Enums;

namespace Zoe.Application.Interfaces;

public sealed record WeeklyFacts(
    DateOnly WeekStart,
    IReadOnlyList<GoalProgress> Goals,
    IReadOnlyDictionary<CommitmentStatus, int> Outcomes,
    KeptRate KeptRate,
    StreakInfo Streak,
    int SilentDays,
    IReadOnlyDictionary<DayOfWeek, int> MissesByWeekday,
    IReadOnlyDictionary<string, int> MissesByTimeOfDay,
    IReadOnlyDictionary<Guid, int> MissesByGoal,
    IReadOnlyList<string> Reasons,
    IReadOnlyList<(string Name, string Text)> Sections)
{
    public DateOnly? BestDay { get; init; }
}

public interface IWeeklyReviewSection
{
    string Name { get; }

    Task<string?> BuildAsync(DateOnly weekStart, CancellationToken ct = default); // null = nothing to add this week
}

public interface IWeeklyReviewService
{
    Task<WeeklyFacts> BuildFactsAsync(DateOnly weekStart, CancellationToken ct = default);
}

public sealed record WeeklyReviewChange(string Text, string Why);

public sealed record WeeklyReviewDraft(
    string Review,
    IReadOnlyList<string> Wins,
    WeeklyReviewChange? OneChange,
    IReadOnlyList<string> Questions,
    bool IsFallback);

public interface IWeeklyReviewDraftService
{
    Task<WeeklyReviewDraft> DraftAsync(DateOnly weekStart, CancellationToken ct = default);
}
