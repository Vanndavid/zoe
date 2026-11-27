using Microsoft.EntityFrameworkCore;
using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Infrastructure.Persistence;

public sealed class SqliteReflectionRepository : IReflectionRepository
{
    private const string LikeEscapeCharacter = "\\";

    private readonly IDbContextFactory<ZoeDbContext> _dbContextFactory;

    public SqliteReflectionRepository(IDbContextFactory<ZoeDbContext> dbContextFactory)
    {
        _dbContextFactory = dbContextFactory;
    }

    public async Task AddAsync(Reflection reflection, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(reflection);

        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(ct);
        dbContext.Reflections.Add(reflection);
        await dbContext.SaveChangesAsync(ct);
    }

    public async Task UpdateAsync(Reflection reflection, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(reflection);

        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(ct);
        var existing = await dbContext.Reflections.FirstOrDefaultAsync(r => r.Id == reflection.Id, ct);
        if (existing is null)
        {
            return;
        }

        dbContext.Entry(existing).CurrentValues.SetValues(reflection);
        await dbContext.SaveChangesAsync(ct);
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct = default)
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(ct);
        var existing = await dbContext.Reflections.FirstOrDefaultAsync(r => r.Id == id, ct);
        if (existing is null)
        {
            return;
        }

        dbContext.Reflections.Remove(existing);
        await dbContext.SaveChangesAsync(ct);
    }

    public async Task<Reflection?> GetByIdAsync(Guid id, CancellationToken ct = default)
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(ct);
        return await dbContext.Reflections
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == id, ct);
    }

    public async Task<IReadOnlyList<Reflection>> GetRangeAsync(
        DateOnly from,
        DateOnly to,
        ReflectionKind? kind = null,
        CancellationToken ct = default)
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(ct);
        IQueryable<Reflection> query = dbContext.Reflections
            .AsNoTracking()
            .Where(r => r.LocalDate >= from && r.LocalDate <= to);

        if (kind.HasValue)
        {
            query = query.Where(r => r.Kind == kind.Value);
        }

        return await query
            .OrderBy(r => r.LocalDate)
            .ThenBy(r => r.CreatedAt)
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<Reflection>> SearchAsync(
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
        return await dbContext.Reflections
            .AsNoTracking()
            .Where(r =>
                (r.Prompt != null && EF.Functions.Like(r.Prompt, pattern, LikeEscapeCharacter)) ||
                EF.Functions.Like(r.Text, pattern, LikeEscapeCharacter) ||
                (r.Draft != null && EF.Functions.Like(r.Draft, pattern, LikeEscapeCharacter)))
            .OrderByDescending(r => r.CreatedAt)
            .Take(limit)
            .ToListAsync(ct);
    }
}
