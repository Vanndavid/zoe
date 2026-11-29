namespace Zoe.Domain.Entities;

/// <summary>
/// Records the hash of a normalized statement from a user-deleted memory so weekly distillation
/// does not re-create it.
/// </summary>
public sealed class MemoryTombstone
{
    public Guid Id { get; init; } = Guid.NewGuid();

    public string StatementHash { get; init; } = string.Empty;

    public DateTimeOffset DeletedAt { get; init; }
}
