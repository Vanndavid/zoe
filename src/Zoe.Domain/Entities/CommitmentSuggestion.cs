namespace Zoe.Domain.Entities;

public sealed class CommitmentSuggestion
{
    public Guid CommitmentId { get; init; }

    public string Suggestion { get; init; } = string.Empty;

    public string? IfThen { get; init; }

    public DateTimeOffset CreatedAt { get; init; }
}
