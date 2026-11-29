namespace Zoe.Domain.Entities;

public sealed class Memory
{
    public Guid Id { get; init; } = Guid.NewGuid();

    public string Category { get; init; } = string.Empty;

    public string Statement { get; init; } = string.Empty;

    public IReadOnlyList<string> Evidence { get; init; } = [];

    public double Confidence { get; init; } = 0.5;

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset LastConfirmedAt { get; init; }

    public DateTimeOffset? LastReferencedAt { get; init; }

    public int ReferenceCount { get; init; }

    public bool IsUserEdited { get; init; }
}
