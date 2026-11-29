namespace Zoe.Application.Interfaces;

public sealed record ReflectionDraft(string Draft, IReadOnlyList<string> Questions, bool IsFallback);

public sealed record ProposedCommitment(string Text, Guid? GoalId);

public interface IEveningReflectionService
{
    Task<ReflectionDraft> DraftAsync(DateOnly date, CancellationToken ct = default);

    Task<IReadOnlyList<ProposedCommitment>> ExtractCommitmentsAsync(
        DateOnly date,
        IReadOnlyList<(string Question, string Answer)> answers,
        CancellationToken ct = default);
}
