using Zoe.Domain.Entities;

namespace Zoe.Application.Interfaces;

public sealed record CommitmentEvidence(TimeSpan Observed, int? TargetMinutes, IReadOnlyList<ActivitySpan> Spans);

public interface ICommitmentEvidenceService
{
    Task<CommitmentEvidence?> GetAsync(Commitment commitment, CancellationToken ct = default); // null when no goal
}
