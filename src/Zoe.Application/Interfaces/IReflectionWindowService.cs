using Zoe.Domain.Enums;

namespace Zoe.Application.Interfaces;

public sealed record ReflectionSession(
    ReflectionKind Kind,
    DateOnly LocalDate,
    string Title,
    ReflectionDraft Draft,
    Func<IReadOnlyList<(string Question, string Answer)>, CancellationToken, Task<IReadOnlyList<ProposedCommitment>>>? ProposeCommitments,
    CommitmentSource ProposedSource,
    DateOnly ProposedDate)
{
    public IReadOnlyList<GoalStruggle> FlaggedGoals { get; init; } = [];
}

public interface IReflectionWindowService
{
    Task ShowAsync(ReflectionSession session, CancellationToken ct = default);
}
