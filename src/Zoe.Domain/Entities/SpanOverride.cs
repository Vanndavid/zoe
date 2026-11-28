using Zoe.Domain.Enums;

namespace Zoe.Domain.Entities;

/// <summary>
/// A one-off classification override for a single active span, keyed by
/// (<see cref="SpanStart"/>, <see cref="Application"/>) so it survives span rebuilds.
/// </summary>
public sealed class SpanOverride
{
    public DateTimeOffset SpanStart { get; init; }

    public string Application { get; init; } = string.Empty;

    public ActivityCategory Category { get; init; }

    public Guid? GoalId { get; init; }

    public DateTimeOffset UpdatedAt { get; init; }
}
