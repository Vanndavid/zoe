using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Application.Interfaces;

public enum PeriodKind
{
    Monthly,
    Quarterly
}

public sealed record PeriodWeekSummary(
    DateOnly WeekStart,
    DateOnly WeekEnd,
    IReadOnlyList<GoalProgress> Goals,
    KeptRate KeptRate);

public sealed record LifeAreaTotal(LifeArea LifeArea, TimeSpan Time);

public sealed record GoalChangeSummary(
    Guid GoalId,
    string GoalName,
    string ChangeKind,
    DateTimeOffset OccurredAt);

public sealed record WeeklyChangeOutcome(
    DateOnly WeekStart,
    string ChangeText,
    CommitmentStatus? OutcomeStatus,
    string? OutcomeReason);

public sealed record PeriodFacts(
    PeriodKind Kind,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    IReadOnlyList<PeriodWeekSummary> Weeks,
    IReadOnlyList<LifeAreaTotal> LifeAreas,
    IReadOnlyList<GoalChangeSummary> GoalChanges,
    IReadOnlyList<WeeklyChangeOutcome> WeeklyChanges,
    IReadOnlyList<Memory> TopMemories);

public sealed record PeriodReviewChange(string Text, string Why);

public sealed record PeriodReviewDraft(
    PeriodKind Kind,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    string Review,
    IReadOnlyList<string> Trends,
    IReadOnlyList<string> Questions,
    PeriodReviewChange? OneChange,
    bool IsFallback);

public interface IPeriodReviewService
{
    Task<PeriodFacts> BuildFactsAsync(PeriodKind kind, DateOnly periodStart, CancellationToken ct = default);
}

public interface IPeriodReviewDraftService
{
    Task<PeriodReviewDraft> DraftAsync(PeriodKind kind, DateOnly periodStart, CancellationToken ct = default);
}
