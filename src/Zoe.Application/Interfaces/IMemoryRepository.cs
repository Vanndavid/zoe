using Zoe.Domain.Entities;

namespace Zoe.Application.Interfaces;

public interface IMemoryRepository
{
    Task<IReadOnlyList<Memory>> GetRelevantAsync(
        int limit = 10,
        CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Memory>> GetAllAsync(CancellationToken cancellationToken = default);

    Task<Memory?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default);

    Task AddAsync(Memory memory, CancellationToken cancellationToken = default);

    Task UpdateAsync(Memory memory, CancellationToken cancellationToken = default);

    Task DeleteAsync(Guid id, CancellationToken cancellationToken = default);

    Task RecordReferencedAsync(
        IReadOnlyCollection<Guid> memoryIds,
        DateTimeOffset referencedAt,
        CancellationToken cancellationToken = default);

    Task AddTombstoneAsync(MemoryTombstone tombstone, CancellationToken cancellationToken = default);

    Task<IReadOnlySet<string>> GetTombstoneHashesAsync(CancellationToken cancellationToken = default);
}
