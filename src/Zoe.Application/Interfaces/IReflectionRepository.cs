using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Application.Interfaces;

public interface IReflectionRepository
{
    Task AddAsync(Reflection reflection, CancellationToken ct = default);

    Task UpdateAsync(Reflection reflection, CancellationToken ct = default);

    Task DeleteAsync(Guid id, CancellationToken ct = default);

    Task<Reflection?> GetByIdAsync(Guid id, CancellationToken ct = default);

    // Inclusive range, ordered by LocalDate then CreatedAt.
    Task<IReadOnlyList<Reflection>> GetRangeAsync(
        DateOnly from,
        DateOnly to,
        ReflectionKind? kind = null,
        CancellationToken ct = default);

    // Case-insensitive substring match over Prompt, Text and Draft, newest first.
    Task<IReadOnlyList<Reflection>> SearchAsync(
        string text,
        int limit = 50,
        CancellationToken ct = default);
}
