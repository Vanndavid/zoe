using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Application.Interfaces;

public interface ICommitmentService
{
    Task<Commitment> CreateAsync(
        string text,
        DateOnly localDate,
        DateTimeOffset dueAt,
        CommitmentSource source,
        Guid? goalId = null,
        int? targetMinutes = null,
        string? ifThenPlan = null,
        CancellationToken ct = default);

    Task<Commitment> RecordOutcomeAsync(
        Guid id,
        CommitmentStatus outcome,
        string? reason = null,
        CancellationToken ct = default);

    // Returns the successor.
    Task<Commitment> RenegotiateAsync(
        Guid id,
        DateOnly newLocalDate,
        DateTimeOffset newDueAt,
        string? newText = null,
        string? reason = null,
        CancellationToken ct = default);

    Task<Commitment> CorrectOutcomeAsync(
        Guid id,
        CommitmentStatus outcome,
        string? reason = null,
        CancellationToken ct = default);

    // Only while Open. Null leaves a field unchanged, except clearGoal, which removes the goal link.
    Task<Commitment> UpdateDetailsAsync(
        Guid id,
        string? text = null,
        Guid? goalId = null,
        bool clearGoal = false,
        int? targetMinutes = null,
        string? ifThenPlan = null,
        CancellationToken ct = default);
}
