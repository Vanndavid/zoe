using Microsoft.EntityFrameworkCore;
using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;

namespace Zoe.Infrastructure.Persistence;

public sealed class SqliteClassificationRuleRepository : IClassificationRuleRepository
{
    private readonly IDbContextFactory<ZoeDbContext> _dbContextFactory;

    public SqliteClassificationRuleRepository(IDbContextFactory<ZoeDbContext> dbContextFactory)
    {
        _dbContextFactory = dbContextFactory;
    }

    public async Task<IReadOnlyList<ClassificationRule>> GetAllAsync(CancellationToken ct = default)
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(ct);
        var rules = await dbContext.ClassificationRules
            .AsNoTracking()
            .OrderBy(rule => rule.Order)
            .ToListAsync(ct);

        // CreatedAt is stored as ticks through a converter, so break ties in memory.
        return rules
            .OrderBy(rule => rule.Order)
            .ThenBy(rule => rule.CreatedAt)
            .ToList();
    }

    public async Task AddAsync(ClassificationRule rule, CancellationToken ct = default)
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(ct);
        dbContext.ClassificationRules.Add(rule);
        await dbContext.SaveChangesAsync(ct);
    }

    public async Task UpdateAsync(ClassificationRule rule, CancellationToken ct = default)
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(ct);
        var exists = await dbContext.ClassificationRules.AnyAsync(existing => existing.Id == rule.Id, ct);
        if (!exists)
        {
            throw new KeyNotFoundException($"Classification rule {rule.Id} was not found.");
        }

        dbContext.ClassificationRules.Update(rule);
        await dbContext.SaveChangesAsync(ct);
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct = default)
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(ct);
        await dbContext.ClassificationRules
            .Where(rule => rule.Id == id)
            .ExecuteDeleteAsync(ct);
    }

    public async Task ReorderAsync(IReadOnlyList<Guid> idsInOrder, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(idsInOrder);

        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(ct);
        var rules = await dbContext.ClassificationRules.ToListAsync(ct);
        var byId = rules.ToDictionary(rule => rule.Id);

        // Listed rules come first, in the given order; any others keep their relative order after them.
        var ordered = idsInOrder
            .Distinct()
            .Where(byId.ContainsKey)
            .Select(id => byId[id])
            .ToList();
        var listed = ordered.Select(rule => rule.Id).ToHashSet();
        ordered.AddRange(rules
            .Where(rule => !listed.Contains(rule.Id))
            .OrderBy(rule => rule.Order)
            .ThenBy(rule => rule.CreatedAt));

        for (var index = 0; index < ordered.Count; index++)
        {
            dbContext.Entry(ordered[index]).Property(rule => rule.Order).CurrentValue = index;
        }

        await dbContext.SaveChangesAsync(ct);
    }
}
