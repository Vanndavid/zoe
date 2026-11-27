using Zoe.Domain.Entities;

namespace Zoe.Application.Interfaces;

public interface ISpanRepository
{
    Task<IReadOnlyList<ActivitySpan>> GetByDateAsync(DateOnly localDate, CancellationToken ct = default);

    Task<IReadOnlyList<ActivitySpan>> GetByDateRangeAsync(DateOnly from, DateOnly to, CancellationToken ct = default);

    Task ReplaceDayAsync(DateOnly localDate, IReadOnlyList<ActivitySpan> spans, CancellationToken ct = default);

    Task DeleteRangeAsync(DateOnly from, DateOnly to, CancellationToken ct = default);
}
