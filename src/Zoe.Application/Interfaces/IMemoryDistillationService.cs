namespace Zoe.Application.Interfaces;

public sealed record MemoryUpsert(
    Guid? Id,
    string Statement,
    string Category,
    IReadOnlyList<string> Evidence,
    double Confidence);

public sealed record MemoryDistillationResult(
    IReadOnlyList<MemoryUpsert> Upserts,
    IReadOnlyList<Guid> Retire);

public sealed record MemoryDistillationApplyResult(
    int Inserted,
    int Updated,
    int Retired,
    int SkippedTombstoned);

public interface IMemoryDistillationService
{
    /// <summary>
    /// Runs weekly distillation for the week starting on <paramref name="weekStart"/> (Monday).
    /// Returns <see langword="null"/> when Claude is unavailable (fallback) or returns unusable output.
    /// </summary>
    Task<MemoryDistillationApplyResult?> DistillWeekAsync(
        DateOnly weekStart,
        CancellationToken cancellationToken = default);
}
