using Zoe.Domain.Enums;

namespace Zoe.Domain.Entities;

public sealed class Reflection
{
    public Guid Id { get; init; } = Guid.NewGuid();

    public DateOnly LocalDate { get; init; }

    public ReflectionKind Kind { get; init; }

    public string? Prompt { get; init; }

    public string Text { get; init; } = string.Empty;

    public string? Draft { get; init; }

    public Guid? CommitmentId { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset UpdatedAt { get; init; }
}
