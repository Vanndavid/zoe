using Microsoft.EntityFrameworkCore;
using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Infrastructure.Persistence;

public sealed class SqliteCommitmentRepository : ICommitmentRepository
{
    private const string LikeEscapeCharacter = "\\";

    private readonly IDbContextFactory<ZoeDbContext> _dbContextFactory;

    public SqliteCommitmentRepository(IDbContextFactory<ZoeDbContext> dbContextFactory)
    {
        _dbContextFactory = dbContextFactory;
    }

    public async Task<Commitment?> GetByIdAsync(Guid id, CancellationToken ct = default)
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(ct);
        return await dbContext.Commitments
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == id, ct);
    }

    public async Task<IReadOnlyList<Commitment>> GetForDateAsync(DateOnly localDate, CancellationToken ct = default)
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(ct);
        return await dbContext.Commitments
            .AsNoTracking()
            .Where(c => c.LocalDate == localDate)
            .OrderBy(c => c.DueAt)
            .ThenBy(c => c.CreatedAt)
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<Commitment>> GetRangeAsync(
        DateOnly from,
        DateOnly to,
        CancellationToken ct = default)
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(ct);
        return await dbContext.Commitments
            .AsNoTracking()
            .Where(c => c.LocalDate >= from && c.LocalDate <= to)
            .OrderBy(c => c.LocalDate)
            .ThenBy(c => c.DueAt)
            .ThenBy(c => c.CreatedAt)
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<Commitment>> GetOpenAsync(
        DateOnly? onOrBefore = null,
        CancellationToken ct = default)
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(ct);
        var query = dbContext.Commitments
            .AsNoTracking()
            .Where(c => c.Status == CommitmentStatus.Open);

        if (onOrBefore.HasValue)
        {
            var cutoff = onOrBefore.Value;
            query = query.Where(c => c.LocalDate <= cutoff);
        }

        return await query
            .OrderBy(c => c.LocalDate)
            .ThenBy(c => c.DueAt)
            .ThenBy(c => c.CreatedAt)
            .ToListAsync(ct);
    }

    public async Task AddAsync(Commitment commitment, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(commitment);

        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(ct);
        dbContext.Commitments.Add(commitment);
        await dbContext.SaveChangesAsync(ct);
    }

    public async Task UpdateAsync(Commitment commitment, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(commitment);

        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(ct);
        var existing = await dbContext.Commitments.FirstOrDefaultAsync(c => c.Id == commitment.Id, ct);
        if (existing is null)
        {
            throw new InvalidOperationException($"Commitment {commitment.Id} was not found.");
        }

        dbContext.Entry(existing).CurrentValues.SetValues(commitment);
        await dbContext.SaveChangesAsync(ct);
    }

    public async Task ReplaceAsync(Commitment updatedOld, Commitment successor, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(updatedOld);
        ArgumentNullException.ThrowIfNull(successor);

        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(ct);
        await using var transaction = await dbContext.Database.BeginTransactionAsync(ct);

        var existing = await dbContext.Commitments.FirstOrDefaultAsync(c => c.Id == updatedOld.Id, ct);
        if (existing is null)
        {
            throw new InvalidOperationException($"Commitment {updatedOld.Id} was not found.");
        }

        dbContext.Entry(existing).CurrentValues.SetValues(updatedOld);
        dbContext.Commitments.Add(successor);
        await dbContext.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<Commitment>> SearchAsync(
        string text,
        int limit = 50,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text) || limit <= 0)
        {
            return [];
        }

        var escaped = text
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);
        var pattern = $"%{escaped}%";

        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(ct);
        return await dbContext.Commitments
            .AsNoTracking()
            .Where(c =>
                EF.Functions.Like(c.Text, pattern, LikeEscapeCharacter) ||
                (c.OutcomeReason != null && EF.Functions.Like(c.OutcomeReason, pattern, LikeEscapeCharacter)))
            .OrderByDescending(c => c.LocalDate)
            .ThenByDescending(c => c.CreatedAt)
            .Take(limit)
            .ToListAsync(ct);
    }
}
