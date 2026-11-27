using Zoe.Domain.Enums;

namespace Zoe.Domain.Entities;

public sealed class ActivitySpan
{
    public Guid Id { get; init; } = Guid.NewGuid();

    public DateOnly LocalDate { get; init; }

    public DateTimeOffset Start { get; init; }

    public DateTimeOffset End { get; init; }

    public SpanKind Kind { get; init; }

    public string? Application { get; init; }

    public string? WindowTitle { get; init; }

    public string? Category { get; init; }

    public Guid? GoalId { get; init; }

    public Guid? SessionId { get; init; }

    public TimeSpan Duration => End - Start;
}
