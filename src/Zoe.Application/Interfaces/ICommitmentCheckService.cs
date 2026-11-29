using Zoe.Domain.Entities;

namespace Zoe.Application.Interfaces;

public enum CommitmentVerdict
{
    Ok,
    Vague,
    Overloaded
}

public sealed record CommitmentCheck(
    CommitmentVerdict Verdict,
    string? Suggestion,
    string? IfThen);

public interface ICommitmentCheckService
{
    Task<CommitmentCheck> CheckAsync(Commitment commitment, CancellationToken ct = default);
}
