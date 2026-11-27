using Microsoft.EntityFrameworkCore;
using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;

namespace Zoe.Infrastructure.Persistence;

public sealed class SqliteSpanRepository : ISpanRepository
{
    private readonly IDbContextFactory<ZoeDbContext> _dbContextFactory;

    public SqliteSpanRepository(IDbContextFactory<ZoeDbContext> dbContextFactory)
    {
        _dbContextFactory = dbContextFactory;
    }

    public async Task<IReadOnlyList<ActivitySpan>> GetByDateAsync(
        DateOnly localDate,
        CancellationToken ct = default)
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(ct);
        return await dbContext.ActivitySpans
            .AsNoTracking()
            .Where(span => span.LocalDate == localDate)
            .OrderBy(span => span.Start)
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<ActivitySpan>> GetByDateRangeAsync(
        DateOnly from,
        DateOnly to,
        CancellationToken ct = default)
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(ct);
        return await dbContext.ActivitySpans
            .AsNoTracking()
            .Where(span => span.LocalDate >= from && span.LocalDate <= to)
            .OrderBy(span => span.Start)
            .ToListAsync(ct);
    }

    public async Task ReplaceDayAsync(
        DateOnly localDate,
        IReadOnlyList<ActivitySpan> spans,
        CancellationToken ct = default)
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(ct);
        await using var transaction = await dbContext.Database.BeginTransactionAsync(ct);

        await dbContext.ActivitySpans
            .Where(span => span.LocalDate == localDate)
            .ExecuteDeleteAsync(ct);

        if (spans.Count > 0)
        {
            dbContext.ActivitySpans.AddRange(spans);
            await dbContext.SaveChangesAsync(ct);
        }

        await transaction.CommitAsync(ct);
    }

    public async Task DeleteRangeAsync(
        DateOnly from,
        DateOnly to,
        CancellationToken ct = default)
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(ct);
        await dbContext.ActivitySpans
            .Where(span => span.LocalDate >= from && span.LocalDate <= to)
            .ExecuteDeleteAsync(ct);
    }
}
