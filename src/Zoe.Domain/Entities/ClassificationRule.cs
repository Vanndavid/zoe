using Zoe.Domain.Enums;

namespace Zoe.Domain.Entities;

/// <summary>
/// Says which category (and optionally which goal) an app or window title belongs to.
/// Rules are tried in ascending <see cref="Order"/>; the first match wins.
/// </summary>
public sealed class ClassificationRule
{
    public Guid Id { get; init; } = Guid.NewGuid();

    public int Order { get; init; }

    // Exact, case-insensitive process name. Null means any app.
    public string? AppPattern { get; init; }

    // Case-insensitive substring, or a regex when it starts with "re:".
    public string? TitlePattern { get; init; }

    public ActivityCategory Category { get; init; }

    public Guid? GoalId { get; init; }

    public RuleSource Source { get; init; }

    public DateTimeOffset CreatedAt { get; init; }
}
