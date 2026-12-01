using Zoe.Domain.Entities;

namespace Zoe.Application.Interfaces;

public interface IChatRepository
{
    Task<ChatConversation> CreateConversationAsync(ChatConversation conversation, CancellationToken ct = default);

    Task UpdateConversationAsync(ChatConversation conversation, CancellationToken ct = default);

    Task<ChatConversation?> GetConversationAsync(Guid conversationId, CancellationToken ct = default);

    Task<ChatConversation?> GetLatestConversationAsync(CancellationToken ct = default);

    Task<IReadOnlyList<ChatConversation>> GetConversationsAsync(int limit = 50, CancellationToken ct = default);

    Task<IReadOnlyList<ChatMessage>> GetMessagesAsync(Guid conversationId, CancellationToken ct = default);

    Task<IReadOnlyList<ChatMessage>> GetMessagesInRangeAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default);

    Task AddMessageAsync(ChatMessage message, CancellationToken ct = default);
}
