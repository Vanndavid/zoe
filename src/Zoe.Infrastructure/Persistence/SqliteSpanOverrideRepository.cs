using Microsoft.EntityFrameworkCore;
using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;

namespace Zoe.Infrastructure.Persistence;

public sealed class SqliteSpanOverrideRepository : ISpanOverrideRepository
{
    private readonly IDbContextFactory<ZoeDbContext> _dbContextFactory;

    public SqliteSpanOverrideRepository(IDbContextFactory<ZoeDbContext> dbContextFactory)
    {
        _dbContextFactory = dbContextFactory;
    }

    public async Task UpsertAsync(SpanOverride spanOverride, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(spanOverride);

        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(ct);

        var sameStart = await dbContext.SpanOverrides
            .Where(existing => existing.SpanStart == spanOverride.SpanStart)
            .ToListAsync(ct);

        var match = sameStart.FirstOrDefault(existing =>
            string.Equals(existing.Application, spanOverride.Application, StringComparison.OrdinalIgnoreCase));

        if (match is null)
        {
            dbContext.SpanOverrides.Add(spanOverride);
        }
        else if (string.Equals(match.Application, spanOverride.Application, StringComparison.Ordinal))
        {
            dbContext.Entry(match).Property(item => item.Category).CurrentValue = spanOverride.Category;
            dbContext.Entry(match).Property(item => item.GoalId).CurrentValue = spanOverride.GoalId;
            dbContext.Entry(match).Property(item => item.UpdatedAt).CurrentValue = spanOverride.UpdatedAt;
        }
        else
        {
            dbContext.SpanOverrides.Remove(match);
            dbContext.SpanOverrides.Add(spanOverride);
        }

        await dbContext.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<SpanOverride>> GetByTimeRangeAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken ct = default)
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(ct);
        return await dbContext.SpanOverrides
            .AsNoTracking()
            .Where(item => item.SpanStart >= from && item.SpanStart < to)
            .OrderBy(item => item.SpanStart)
            .ToListAsync(ct);
    }
}
