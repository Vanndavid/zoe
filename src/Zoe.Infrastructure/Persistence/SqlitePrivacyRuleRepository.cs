using Microsoft.EntityFrameworkCore;
using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;

namespace Zoe.Infrastructure.Persistence;

public sealed class SqlitePrivacyRuleRepository : IPrivacyRuleRepository
{
    private readonly IDbContextFactory<ZoeDbContext> _dbContextFactory;

    public SqlitePrivacyRuleRepository(IDbContextFactory<ZoeDbContext> dbContextFactory)
    {
        _dbContextFactory = dbContextFactory;
    }

    public IReadOnlyList<PrivacyRule> GetAll()
    {
        using var dbContext = _dbContextFactory.CreateDbContext();
        return dbContext.PrivacyRules
            .AsNoTracking()
            .OrderBy(rule => rule.Kind)
            .ThenBy(rule => rule.Pattern)
            .ToList();
    }

    public async Task<IReadOnlyList<PrivacyRule>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await dbContext.PrivacyRules
            .AsNoTracking()
            .OrderBy(rule => rule.Kind)
            .ThenBy(rule => rule.Pattern)
            .ToListAsync(cancellationToken);
    }

    public async Task AddAsync(PrivacyRule rule, CancellationToken cancellationToken = default)
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        dbContext.PrivacyRules.Add(rule);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var existing = await dbContext.PrivacyRules.FirstOrDefaultAsync(rule => rule.Id == id, cancellationToken);
        if (existing is null)
        {
            return;
        }

        dbContext.PrivacyRules.Remove(existing);
        await dbContext.SaveChangesAsync(cancellationToken);
    }
}
