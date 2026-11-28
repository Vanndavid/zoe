using Microsoft.EntityFrameworkCore;
using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;

namespace Zoe.Infrastructure.Persistence;

public sealed class SqliteOutboundLogRepository : IOutboundLogRepository
{
    private readonly IDbContextFactory<ZoeDbContext> _dbContextFactory;

    public SqliteOutboundLogRepository(IDbContextFactory<ZoeDbContext> dbContextFactory)
    {
        _dbContextFactory = dbContextFactory;
    }

    public async Task AddAsync(OutboundLogEntry entry, CancellationToken cancellationToken = default)
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        dbContext.OutboundLog.Add(entry);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task UpdateAsync(OutboundLogEntry entry, CancellationToken cancellationToken = default)
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var existing = await dbContext.OutboundLog.FirstOrDefaultAsync(e => e.Id == entry.Id, cancellationToken);
        if (existing is null)
        {
            return;
        }

        dbContext.Entry(existing).CurrentValues.SetValues(entry);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<OutboundLogEntry>> GetRecentAsync(
        int limit = 200,
        CancellationToken cancellationToken = default)
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await dbContext.OutboundLog
            .AsNoTracking()
            .OrderByDescending(entry => entry.At)
            .Take(limit)
            .ToListAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<OutboundLogEntry>> GetByTimeRangeAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken cancellationToken = default)
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await dbContext.OutboundLog
            .AsNoTracking()
            .Where(entry => entry.At >= from && entry.At < to)
            .OrderBy(entry => entry.At)
            .ToListAsync(cancellationToken);
    }

    public async Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken cancellationToken = default)
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await dbContext.OutboundLog
            .Where(entry => entry.At < cutoff)
            .ExecuteDeleteAsync(cancellationToken);
    }

    public async Task ClearAsync(CancellationToken cancellationToken = default)
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        await dbContext.OutboundLog.ExecuteDeleteAsync(cancellationToken);
    }
}
