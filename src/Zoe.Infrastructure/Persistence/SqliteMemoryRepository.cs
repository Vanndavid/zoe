using Microsoft.EntityFrameworkCore;
using Zoe.Application.Interfaces;
using Zoe.Application.Services;
using Zoe.Domain.Entities;

namespace Zoe.Infrastructure.Persistence;

public sealed class SqliteMemoryRepository : IMemoryRepository
{
    private readonly IDbContextFactory<ZoeDbContext> _dbContextFactory;
    private readonly TimeProvider _clock;

    public SqliteMemoryRepository(
        IDbContextFactory<ZoeDbContext> dbContextFactory,
        TimeProvider? clock = null)
    {
        _dbContextFactory = dbContextFactory ?? throw new ArgumentNullException(nameof(dbContextFactory));
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<IReadOnlyList<Memory>> GetRelevantAsync(
        int limit = 10,
        CancellationToken cancellationToken = default)
    {
        if (limit <= 0)
        {
            return [];
        }

        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var memories = await dbContext.Memories
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        var now = _clock.GetUtcNow();
        return memories
            .Select(memory => (Memory: memory, Score: MemoryRelevance.EffectiveRelevance(memory, now)))
            .Where(item => item.Score >= MemoryRelevance.MinimumPromptRelevance)
            .OrderByDescending(item => item.Score)
            .ThenByDescending(item => item.Memory.LastConfirmedAt)
            .ThenByDescending(item => item.Memory.CreatedAt)
            .ThenBy(item => item.Memory.Id)
            .Take(limit)
            .Select(item => item.Memory)
            .ToList();
    }

    public async Task<IReadOnlyList<Memory>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await dbContext.Memories
            .AsNoTracking()
            .OrderByDescending(memory => memory.LastConfirmedAt)
            .ThenByDescending(memory => memory.CreatedAt)
            .ToListAsync(cancellationToken);
    }

    public async Task<Memory?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await dbContext.Memories
            .AsNoTracking()
            .FirstOrDefaultAsync(memory => memory.Id == id, cancellationToken);
    }

    public async Task AddAsync(Memory memory, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(memory);

        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        dbContext.Memories.Add(memory);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task UpdateAsync(Memory memory, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(memory);

        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var existing = await dbContext.Memories
            .FirstOrDefaultAsync(row => row.Id == memory.Id, cancellationToken);
        if (existing is null)
        {
            return;
        }

        dbContext.Entry(existing).CurrentValues.SetValues(memory);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var existing = await dbContext.Memories
            .FirstOrDefaultAsync(row => row.Id == id, cancellationToken);
        if (existing is null)
        {
            return;
        }

        dbContext.Memories.Remove(existing);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task RecordReferencedAsync(
        IReadOnlyCollection<Guid> memoryIds,
        DateTimeOffset referencedAt,
        CancellationToken cancellationToken = default)
    {
        if (memoryIds.Count == 0)
        {
            return;
        }

        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var rows = await dbContext.Memories
            .Where(memory => memoryIds.Contains(memory.Id))
            .ToListAsync(cancellationToken);

        if (rows.Count == 0)
        {
            return;
        }

        foreach (var row in rows)
        {
            dbContext.Entry(row).Property(memory => memory.LastReferencedAt).CurrentValue = referencedAt;
            dbContext.Entry(row).Property(memory => memory.ReferenceCount).CurrentValue = row.ReferenceCount + 1;
        }

        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task AddTombstoneAsync(MemoryTombstone tombstone, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tombstone);
        if (string.IsNullOrWhiteSpace(tombstone.StatementHash))
        {
            return;
        }

        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var exists = await dbContext.MemoryTombstones
            .AsNoTracking()
            .AnyAsync(row => row.StatementHash == tombstone.StatementHash, cancellationToken);
        if (exists)
        {
            return;
        }

        dbContext.MemoryTombstones.Add(tombstone);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task<IReadOnlySet<string>> GetTombstoneHashesAsync(CancellationToken cancellationToken = default)
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var hashes = await dbContext.MemoryTombstones
            .AsNoTracking()
            .Select(row => row.StatementHash)
            .ToListAsync(cancellationToken);

        return new HashSet<string>(hashes, StringComparer.Ordinal);
    }
}
