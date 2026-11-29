using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;

namespace Zoe.Application.Services;

public sealed class MemoryService : IMemoryService
{
    public const string DefaultCategory = "pattern";

    private const int MaxStatementLength = 2000;
    private const int MaxCategoryLength = 128;

    private readonly IMemoryRepository _memoryRepository;
    private readonly TimeProvider _clock;

    public MemoryService(
        IMemoryRepository memoryRepository,
        TimeProvider? clock = null)
    {
        _memoryRepository = memoryRepository ?? throw new ArgumentNullException(nameof(memoryRepository));
        _clock = clock ?? TimeProvider.System;
    }

    public Task<IReadOnlyList<Memory>> GetRelevantMemoriesAsync(
        int limit = 10,
        CancellationToken cancellationToken = default) =>
        _memoryRepository.GetRelevantAsync(limit, cancellationToken);

    public async Task<IReadOnlyList<Memory>> GetAllMemoriesAsync(CancellationToken cancellationToken = default)
    {
        var now = _clock.GetUtcNow();
        var memories = await _memoryRepository.GetAllAsync(cancellationToken);
        return memories
            .OrderByDescending(memory => MemoryRelevance.EffectiveRelevance(memory, now))
            .ThenByDescending(memory => memory.LastConfirmedAt)
            .ThenByDescending(memory => memory.CreatedAt)
            .ThenBy(memory => memory.Id)
            .ToList();
    }

    public async Task<Memory> EditMemoryAsync(
        Guid id,
        string statement,
        string category,
        CancellationToken cancellationToken = default)
    {
        var trimmedStatement = TrimAndBound(statement, MaxStatementLength);
        if (string.IsNullOrEmpty(trimmedStatement))
        {
            throw new ArgumentException("Memory statement cannot be empty.", nameof(statement));
        }

        var existing = await _memoryRepository.GetByIdAsync(id, cancellationToken)
            ?? throw new KeyNotFoundException($"Memory {id} was not found.");

        var trimmedCategory = TrimAndBound(category, MaxCategoryLength);
        var effectiveCategory = string.IsNullOrEmpty(trimmedCategory)
            ? (string.IsNullOrWhiteSpace(existing.Category) ? DefaultCategory : existing.Category)
            : trimmedCategory;

        var now = _clock.GetUtcNow();
        var updated = new Memory
        {
            Id = existing.Id,
            Category = effectiveCategory,
            Statement = trimmedStatement,
            Evidence = existing.Evidence,
            Confidence = existing.Confidence,
            CreatedAt = existing.CreatedAt,
            LastConfirmedAt = now,
            LastReferencedAt = existing.LastReferencedAt,
            ReferenceCount = existing.ReferenceCount,
            IsUserEdited = true
        };

        await _memoryRepository.UpdateAsync(updated, cancellationToken);
        return updated;
    }

    public async Task DeleteMemoryAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var existing = await _memoryRepository.GetByIdAsync(id, cancellationToken);
        if (existing is null)
        {
            return;
        }

        var hash = MemoryStatementNormalizer.ComputeHash(existing.Statement);
        if (!string.IsNullOrEmpty(existing.Statement))
        {
            await _memoryRepository.AddTombstoneAsync(
                new MemoryTombstone
                {
                    StatementHash = hash,
                    DeletedAt = _clock.GetUtcNow()
                },
                cancellationToken);
        }

        await _memoryRepository.DeleteAsync(id, cancellationToken);
    }

    public async Task RecordReferencedAsync(
        IEnumerable<Guid> memoryIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(memoryIds);

        var distinctIds = memoryIds.Distinct().ToArray();
        if (distinctIds.Length == 0)
        {
            return;
        }

        await _memoryRepository.RecordReferencedAsync(distinctIds, _clock.GetUtcNow(), cancellationToken);
    }

    public async Task<MemoryDistillationApplyResult> ApplyDistillationAsync(
        MemoryDistillationResult result,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(result);

        var now = _clock.GetUtcNow();
        var existingById = (await _memoryRepository.GetAllAsync(cancellationToken))
            .ToDictionary(memory => memory.Id);
        var tombstoneHashes = await _memoryRepository.GetTombstoneHashesAsync(cancellationToken);

        var inserted = 0;
        var updated = 0;
        var retired = 0;
        var skippedTombstoned = 0;
        var touchedIds = new HashSet<Guid>();

        foreach (var upsert in result.Upserts)
        {
            var proposedStatement = TrimAndBound(upsert.Statement, MaxStatementLength);
            var proposedCategory = TrimAndBound(upsert.Category, MaxCategoryLength);
            if (string.IsNullOrEmpty(proposedCategory))
            {
                proposedCategory = DefaultCategory;
            }

            var proposedConfidence = Math.Clamp(upsert.Confidence, 0.0, 1.0);
            var proposedEvidence = NormalizeEvidence(upsert.Evidence);

            if (upsert.Id is { } targetId && existingById.TryGetValue(targetId, out var existing))
            {
                if (existing.IsUserEdited)
                {
                    // Protect user-edited wording; only raise confidence and merge any new evidence.
                    var mergedEvidence = MergeEvidence(existing.Evidence, proposedEvidence);
                    var preserved = new Memory
                    {
                        Id = existing.Id,
                        Category = existing.Category,
                        Statement = existing.Statement,
                        Evidence = mergedEvidence,
                        Confidence = Math.Max(existing.Confidence, proposedConfidence),
                        CreatedAt = existing.CreatedAt,
                        LastConfirmedAt = now,
                        LastReferencedAt = existing.LastReferencedAt,
                        ReferenceCount = existing.ReferenceCount,
                        IsUserEdited = true
                    };

                    await _memoryRepository.UpdateAsync(preserved, cancellationToken);
                    existingById[targetId] = preserved;
                    touchedIds.Add(targetId);
                    updated++;
                    continue;
                }

                if (string.IsNullOrEmpty(proposedStatement))
                {
                    continue;
                }

                var statementChanged = !string.Equals(
                    MemoryStatementNormalizer.Normalize(existing.Statement),
                    MemoryStatementNormalizer.Normalize(proposedStatement),
                    StringComparison.Ordinal);

                if (statementChanged &&
                    tombstoneHashes.Contains(MemoryStatementNormalizer.ComputeHash(proposedStatement)))
                {
                    skippedTombstoned++;
                    continue;
                }

                var refreshed = new Memory
                {
                    Id = existing.Id,
                    Category = proposedCategory,
                    Statement = proposedStatement,
                    Evidence = proposedEvidence.Count > 0 ? proposedEvidence : existing.Evidence,
                    Confidence = proposedConfidence,
                    CreatedAt = existing.CreatedAt,
                    LastConfirmedAt = now,
                    LastReferencedAt = existing.LastReferencedAt,
                    ReferenceCount = existing.ReferenceCount,
                    IsUserEdited = false
                };

                await _memoryRepository.UpdateAsync(refreshed, cancellationToken);
                existingById[targetId] = refreshed;
                touchedIds.Add(targetId);
                updated++;
                continue;
            }

            if (string.IsNullOrEmpty(proposedStatement))
            {
                continue;
            }

            var hash = MemoryStatementNormalizer.ComputeHash(proposedStatement);
            if (tombstoneHashes.Contains(hash))
            {
                skippedTombstoned++;
                continue;
            }

            var created = new Memory
            {
                Id = Guid.NewGuid(),
                Category = proposedCategory,
                Statement = proposedStatement,
                Evidence = proposedEvidence,
                Confidence = proposedConfidence,
                CreatedAt = now,
                LastConfirmedAt = now,
                LastReferencedAt = null,
                ReferenceCount = 0,
                IsUserEdited = false
            };

            await _memoryRepository.AddAsync(created, cancellationToken);
            existingById[created.Id] = created;
            touchedIds.Add(created.Id);
            inserted++;
        }

        foreach (var retireId in result.Retire.Distinct())
        {
            if (touchedIds.Contains(retireId) || !existingById.ContainsKey(retireId))
            {
                continue;
            }

            // Retiring removes the memory without creating a tombstone.
            await _memoryRepository.DeleteAsync(retireId, cancellationToken);
            existingById.Remove(retireId);
            retired++;
        }

        return new MemoryDistillationApplyResult(inserted, updated, retired, skippedTombstoned);
    }

    private static string TrimAndBound(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var trimmed = value.Trim();
        return trimmed.Length <= maxLength ? trimmed : trimmed[..maxLength].TrimEnd();
    }

    private static IReadOnlyList<string> NormalizeEvidence(IReadOnlyList<string>? evidence)
    {
        if (evidence is null || evidence.Count == 0)
        {
            return [];
        }

        return evidence
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Select(item => item.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    private static IReadOnlyList<string> MergeEvidence(
        IReadOnlyList<string> existing,
        IReadOnlyList<string> proposed)
    {
        if (proposed.Count == 0)
        {
            return existing;
        }

        if (existing.Count == 0)
        {
            return proposed;
        }

        return existing
            .Concat(proposed)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }
}
