using Microsoft.EntityFrameworkCore;
using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;

namespace Zoe.Infrastructure.Persistence;

public sealed class SqliteCommitmentSuggestionRepository : ICommitmentSuggestionRepository
{
    private readonly IDbContextFactory<ZoeDbContext> _dbContextFactory;

    public SqliteCommitmentSuggestionRepository(IDbContextFactory<ZoeDbContext> dbContextFactory)
    {
        _dbContextFactory = dbContextFactory;
    }

    public async Task<CommitmentSuggestion?> GetByCommitmentIdAsync(
        Guid commitmentId,
        CancellationToken ct = default)
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(ct);
        return await dbContext.CommitmentSuggestions
            .AsNoTracking()
            .FirstOrDefaultAsync(item => item.CommitmentId == commitmentId, ct);
    }

    public async Task UpsertAsync(CommitmentSuggestion suggestion, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(suggestion);

        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(ct);
        var existing = await dbContext.CommitmentSuggestions
            .FirstOrDefaultAsync(item => item.CommitmentId == suggestion.CommitmentId, ct);

        if (existing is null)
        {
            dbContext.CommitmentSuggestions.Add(suggestion);
        }
        else
        {
            dbContext.Entry(existing).Property(item => item.Suggestion).CurrentValue = suggestion.Suggestion;
            dbContext.Entry(existing).Property(item => item.IfThen).CurrentValue = suggestion.IfThen;
            dbContext.Entry(existing).Property(item => item.CreatedAt).CurrentValue = suggestion.CreatedAt;
        }

        await dbContext.SaveChangesAsync(ct);
    }

    public async Task DeleteAsync(Guid commitmentId, CancellationToken ct = default)
    {
        await using var dbContext = await _dbContextFactory.CreateDbContextAsync(ct);
        await dbContext.CommitmentSuggestions
            .Where(item => item.CommitmentId == commitmentId)
            .ExecuteDeleteAsync(ct);
    }
}
