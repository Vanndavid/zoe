using Zoe.Domain.Entities;

namespace Zoe.Application.Interfaces;

public interface IOutboundLogRepository
{
    Task AddAsync(OutboundLogEntry entry, CancellationToken cancellationToken = default);

    Task UpdateAsync(OutboundLogEntry entry, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<OutboundLogEntry>> GetRecentAsync(int limit = 200, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<OutboundLogEntry>> GetByTimeRangeAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default);

    Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default);

    Task ClearAsync(CancellationToken cancellationToken = default);
}
