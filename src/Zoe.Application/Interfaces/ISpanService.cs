using Zoe.Domain.Entities;

namespace Zoe.Application.Interfaces;

public sealed record SpanLabel(string? Category, Guid? GoalId);

public interface ISpanLabeler
{
    SpanLabel Label(string application, string? windowTitle);
}

public interface ISpanService
{
    Task<IReadOnlyList<ActivitySpan>> GetSpansAsync(DateOnly localDate, CancellationToken ct = default);

    Task<IReadOnlyList<ActivitySpan>> GetSpansAsync(DateOnly from, DateOnly to, CancellationToken ct = default);

    Task RebuildAsync(DateOnly from, DateOnly to, CancellationToken ct = default);
}
