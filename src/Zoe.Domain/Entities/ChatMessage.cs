namespace Zoe.Domain.Entities;

public sealed class ChatMessage
{
    public const string UserRole = "user";
    public const string AssistantRole = "assistant";

    public Guid Id { get; init; } = Guid.NewGuid();

    public Guid ConversationId { get; init; }

    public string Role { get; init; } = string.Empty;

    public string Text { get; init; } = string.Empty;

    public DateTimeOffset CreatedAt { get; init; }
}
