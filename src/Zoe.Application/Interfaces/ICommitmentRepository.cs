using Zoe.Domain.Entities;

namespace Zoe.Application.Interfaces;

public interface ICommitmentRepository
{
    Task<Commitment?> GetByIdAsync(Guid id, CancellationToken ct = default);

    Task<IReadOnlyList<Commitment>> GetForDateAsync(DateOnly localDate, CancellationToken ct = default);

    Task<IReadOnlyList<Commitment>> GetRangeAsync(DateOnly from, DateOnly to, CancellationToken ct = default);

    Task<IReadOnlyList<Commitment>> GetOpenAsync(DateOnly? onOrBefore = null, CancellationToken ct = default);

    Task AddAsync(Commitment commitment, CancellationToken ct = default);

    Task UpdateAsync(Commitment commitment, CancellationToken ct = default);

    Task ReplaceAsync(Commitment updatedOld, Commitment successor, CancellationToken ct = default);

    // Case-insensitive substring match over Text and OutcomeReason, newest first.
    Task<IReadOnlyList<Commitment>> SearchAsync(string text, int limit = 50, CancellationToken ct = default);
}
