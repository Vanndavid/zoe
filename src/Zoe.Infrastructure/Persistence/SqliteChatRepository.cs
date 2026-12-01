using Microsoft.EntityFrameworkCore;
using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;

namespace Zoe.Infrastructure.Persistence;

public sealed class SqliteChatRepository : IChatRepository
{
    private readonly IDbContextFactory<ZoeDbContext> _dbContextFactory;

    public SqliteChatRepository(IDbContextFactory<ZoeDbContext> dbContextFactory)
    {
        _dbContextFactory = dbContextFactory ?? throw new ArgumentNullException(nameof(dbContextFactory));
    }

    public async Task<ChatConversation> CreateConversationAsync(
        ChatConversation conversation,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(conversation);

        await using var db = await _dbContextFactory.CreateDbContextAsync(ct);
        db.ChatConversations.Add(conversation);
        await db.SaveChangesAsync(ct);
        return conversation;
    }

    public async Task UpdateConversationAsync(ChatConversation conversation, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(conversation);

        await using var db = await _dbContextFactory.CreateDbContextAsync(ct);
        db.ChatConversations.Update(conversation);
        await db.SaveChangesAsync(ct);
    }

    public async Task<ChatConversation?> GetConversationAsync(Guid conversationId, CancellationToken ct = default)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync(ct);
        return await db.ChatConversations
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.Id == conversationId, ct);
    }

    public async Task<ChatConversation?> GetLatestConversationAsync(CancellationToken ct = default)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync(ct);
        return await db.ChatConversations
            .AsNoTracking()
            .OrderByDescending(c => c.UpdatedAt)
            .FirstOrDefaultAsync(ct);
    }

    public async Task<IReadOnlyList<ChatConversation>> GetConversationsAsync(
        int limit = 50,
        CancellationToken ct = default)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync(ct);
        return await db.ChatConversations
            .AsNoTracking()
            .OrderByDescending(c => c.UpdatedAt)
            .Take(limit)
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<ChatMessage>> GetMessagesAsync(
        Guid conversationId,
        CancellationToken ct = default)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync(ct);
        return await db.ChatMessages
            .AsNoTracking()
            .Where(m => m.ConversationId == conversationId)
            .OrderBy(m => m.CreatedAt)
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<ChatMessage>> GetMessagesInRangeAsync(
        DateTimeOffset from,
        DateTimeOffset to,
        CancellationToken ct = default)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync(ct);
        return await db.ChatMessages
            .AsNoTracking()
            .Where(m => m.CreatedAt >= from && m.CreatedAt < to)
            .OrderBy(m => m.CreatedAt)
            .ToListAsync(ct);
    }

    public async Task AddMessageAsync(ChatMessage message, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(message);

        await using var db = await _dbContextFactory.CreateDbContextAsync(ct);
        db.ChatMessages.Add(message);
        await db.SaveChangesAsync(ct);
    }
}
