using Zoe.Domain.Enums;

namespace Zoe.Domain.Entities;

public sealed class Commitment
{
    public Guid Id { get; init; } = Guid.NewGuid();

    public string Text { get; init; } = string.Empty;

    public DateOnly LocalDate { get; init; }

    public DateTimeOffset DueAt { get; init; }

    public CommitmentSource Source { get; init; }

    public Guid? GoalId { get; init; }

    public int? TargetMinutes { get; init; }

    public VerificationMode Verification { get; init; } = VerificationMode.SelfReport;

    public string? IfThenPlan { get; init; }

    public CommitmentStatus Status { get; init; } = CommitmentStatus.Open;

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset? OutcomeAt { get; init; }

    public string? OutcomeReason { get; init; }

    public Guid? RenegotiatedFromId { get; init; }

    public Guid? RenegotiatedToId { get; init; }
}
