using Zoe.Domain.Entities;

namespace Zoe.Application.Interfaces;

public interface ISpanOverrideRepository
{
    Task UpsertAsync(SpanOverride spanOverride, CancellationToken ct = default);

    Task<IReadOnlyList<SpanOverride>> GetByTimeRangeAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken ct = default);
}
