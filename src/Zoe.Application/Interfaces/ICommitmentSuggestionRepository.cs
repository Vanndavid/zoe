using Zoe.Domain.Entities;

namespace Zoe.Application.Interfaces;

public interface ICommitmentSuggestionRepository
{
    Task<CommitmentSuggestion?> GetByCommitmentIdAsync(Guid commitmentId, CancellationToken ct = default);

    Task UpsertAsync(CommitmentSuggestion suggestion, CancellationToken ct = default);

    Task DeleteAsync(Guid commitmentId, CancellationToken ct = default);
}
