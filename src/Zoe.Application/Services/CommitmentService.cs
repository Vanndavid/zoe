using System.Globalization;
using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Domain.ValueObjects;

namespace Zoe.Application.Services;

public sealed class CommitmentService : ICommitmentService
{
    private const string EventSource = "CommitmentService";
    private const int MaxTextLength = 500;
    private const int MaxReasonLength = 1000;
    private const int MaxIfThenPlanLength = 1000;

    private readonly ICommitmentRepository _repository;
    private readonly IEventBus _eventBus;
    private readonly TimeProvider _clock;

    public CommitmentService(
        ICommitmentRepository repository,
        IEventBus eventBus,
        TimeProvider clock)
    {
        _repository = repository;
        _eventBus = eventBus;
        _clock = clock;
    }

    public async Task<Commitment> CreateAsync(
        string text,
        DateOnly localDate,
        DateTimeOffset dueAt,
        CommitmentSource source,
        Guid? goalId = null,
        int? targetMinutes = null,
        string? ifThenPlan = null,
        CancellationToken ct = default)
    {
        var normalizedText = ValidateAndNormalizeText(text, nameof(text));
        ValidateTargetMinutes(targetMinutes);
        var normalizedIfThenPlan = NormalizeOptionalText(ifThenPlan, MaxIfThenPlanLength, nameof(ifThenPlan));

        var now = _clock.GetUtcNow();
        var commitment = new Commitment
        {
            Text = normalizedText,
            LocalDate = localDate,
            DueAt = dueAt,
            Source = source,
            GoalId = goalId,
            TargetMinutes = targetMinutes,
            Verification = ComputeVerification(goalId),
            IfThenPlan = normalizedIfThenPlan,
            Status = CommitmentStatus.Open,
            CreatedAt = now
        };

        await _repository.AddAsync(commitment, ct);
        await PublishCreatedAsync(commitment, now, ct);

        return commitment;
    }

    public async Task<Commitment> RecordOutcomeAsync(
        Guid id,
        CommitmentStatus outcome,
        string? reason = null,
        CancellationToken ct = default)
    {
        if (!IsTerminalOutcome(outcome))
        {
            throw new InvalidOperationException(
                $"Cannot record outcome {outcome}. Allowed outcomes are Kept, Partial, Missed, and NoAnswer.");
        }

        var existing = await GetRequiredAsync(id, ct);
        if (existing.Status != CommitmentStatus.Open)
        {
            throw new InvalidOperationException(
                $"Cannot record outcome for commitment {id} because its status is {existing.Status}, not Open.");
        }

        var normalizedReason = NormalizeOptionalText(reason, MaxReasonLength, nameof(reason));
        var now = _clock.GetUtcNow();

        var updated = new Commitment
        {
            Id = existing.Id,
            Text = existing.Text,
            LocalDate = existing.LocalDate,
            DueAt = existing.DueAt,
            Source = existing.Source,
            GoalId = existing.GoalId,
            TargetMinutes = existing.TargetMinutes,
            Verification = existing.Verification,
            IfThenPlan = existing.IfThenPlan,
            Status = outcome,
            CreatedAt = existing.CreatedAt,
            OutcomeAt = now,
            OutcomeReason = normalizedReason,
            RenegotiatedFromId = existing.RenegotiatedFromId,
            RenegotiatedToId = existing.RenegotiatedToId
        };

        await _repository.UpdateAsync(updated, ct);
        await PublishResolvedAsync(updated, now, ct);

        return updated;
    }

    public async Task<Commitment> RenegotiateAsync(
        Guid id,
        DateOnly newLocalDate,
        DateTimeOffset newDueAt,
        string? newText = null,
        string? reason = null,
        CancellationToken ct = default)
    {
        var existing = await GetRequiredAsync(id, ct);
        if (existing.Status != CommitmentStatus.Open)
        {
            throw new InvalidOperationException(
                $"Cannot renegotiate commitment {id} because its status is {existing.Status}, not Open.");
        }

        var resolvedText = newText is null
            ? existing.Text
            : ValidateAndNormalizeText(newText, nameof(newText));
        var normalizedReason = NormalizeOptionalText(reason, MaxReasonLength, nameof(reason));
        var now = _clock.GetUtcNow();

        var successor = new Commitment
        {
            Text = resolvedText,
            LocalDate = newLocalDate,
            DueAt = newDueAt,
            Source = existing.Source,
            GoalId = existing.GoalId,
            TargetMinutes = existing.TargetMinutes,
            Verification = existing.Verification,
            IfThenPlan = existing.IfThenPlan,
            Status = CommitmentStatus.Open,
            CreatedAt = now,
            RenegotiatedFromId = existing.Id
        };

        var updatedOld = new Commitment
        {
            Id = existing.Id,
            Text = existing.Text,
            LocalDate = existing.LocalDate,
            DueAt = existing.DueAt,
            Source = existing.Source,
            GoalId = existing.GoalId,
            TargetMinutes = existing.TargetMinutes,
            Verification = existing.Verification,
            IfThenPlan = existing.IfThenPlan,
            Status = CommitmentStatus.Renegotiated,
            CreatedAt = existing.CreatedAt,
            OutcomeAt = now,
            OutcomeReason = normalizedReason,
            RenegotiatedFromId = existing.RenegotiatedFromId,
            RenegotiatedToId = successor.Id
        };

        await _repository.ReplaceAsync(updatedOld, successor, ct);
        await PublishResolvedAsync(updatedOld, now, ct);
        await PublishCreatedAsync(successor, now, ct);

        return successor;
    }

    public async Task<Commitment> CorrectOutcomeAsync(
        Guid id,
        CommitmentStatus outcome,
        string? reason = null,
        CancellationToken ct = default)
    {
        if (!IsTerminalOutcome(outcome))
        {
            throw new InvalidOperationException(
                $"Cannot correct outcome to {outcome}. Allowed outcomes are Kept, Partial, Missed, and NoAnswer.");
        }

        var existing = await GetRequiredAsync(id, ct);
        if (!IsTerminalOutcome(existing.Status))
        {
            throw new InvalidOperationException(
                $"Cannot correct outcome for commitment {id} because its current status is {existing.Status}.");
        }

        var normalizedReason = NormalizeOptionalText(reason, MaxReasonLength, nameof(reason));
        var now = _clock.GetUtcNow();

        var updated = new Commitment
        {
            Id = existing.Id,
            Text = existing.Text,
            LocalDate = existing.LocalDate,
            DueAt = existing.DueAt,
            Source = existing.Source,
            GoalId = existing.GoalId,
            TargetMinutes = existing.TargetMinutes,
            Verification = existing.Verification,
            IfThenPlan = existing.IfThenPlan,
            Status = outcome,
            CreatedAt = existing.CreatedAt,
            OutcomeAt = now,
            OutcomeReason = normalizedReason,
            RenegotiatedFromId = existing.RenegotiatedFromId,
            RenegotiatedToId = existing.RenegotiatedToId
        };

        await _repository.UpdateAsync(updated, ct);
        await PublishResolvedAsync(updated, now, ct);

        return updated;
    }

    public async Task<Commitment> UpdateDetailsAsync(
        Guid id,
        string? text = null,
        Guid? goalId = null,
        bool clearGoal = false,
        int? targetMinutes = null,
        string? ifThenPlan = null,
        CancellationToken ct = default)
    {
        if (clearGoal && goalId.HasValue)
        {
            throw new ArgumentException("Cannot specify both goalId and clearGoal.", nameof(clearGoal));
        }

        var existing = await GetRequiredAsync(id, ct);
        if (existing.Status != CommitmentStatus.Open)
        {
            throw new InvalidOperationException(
                $"Cannot update details for commitment {id} because its status is {existing.Status}, not Open.");
        }

        var resolvedText = text is null
            ? existing.Text
            : ValidateAndNormalizeText(text, nameof(text));
        var resolvedGoalId = clearGoal ? null : (goalId ?? existing.GoalId);
        ValidateTargetMinutes(targetMinutes);
        var resolvedTargetMinutes = targetMinutes ?? existing.TargetMinutes;
        var resolvedIfThenPlan = ifThenPlan is null
            ? existing.IfThenPlan
            : NormalizeOptionalText(ifThenPlan, MaxIfThenPlanLength, nameof(ifThenPlan));

        var updated = new Commitment
        {
            Id = existing.Id,
            Text = resolvedText,
            LocalDate = existing.LocalDate,
            DueAt = existing.DueAt,
            Source = existing.Source,
            GoalId = resolvedGoalId,
            TargetMinutes = resolvedTargetMinutes,
            Verification = ComputeVerification(resolvedGoalId),
            IfThenPlan = resolvedIfThenPlan,
            Status = existing.Status,
            CreatedAt = existing.CreatedAt,
            OutcomeAt = existing.OutcomeAt,
            OutcomeReason = existing.OutcomeReason,
            RenegotiatedFromId = existing.RenegotiatedFromId,
            RenegotiatedToId = existing.RenegotiatedToId
        };

        await _repository.UpdateAsync(updated, ct);
        return updated;
    }

    private async Task<Commitment> GetRequiredAsync(Guid id, CancellationToken ct)
    {
        var commitment = await _repository.GetByIdAsync(id, ct);
        if (commitment is null)
        {
            throw new InvalidOperationException($"Commitment {id} was not found.");
        }

        return commitment;
    }

    private Task PublishCreatedAsync(Commitment commitment, DateTimeOffset timestamp, CancellationToken ct) =>
        _eventBus.PublishAsync(
            ActivityEvent.Create(
                EventType.CommitmentCreated,
                EventSource,
                EventPayload.FromDictionary(new Dictionary<string, string>
                {
                    ["commitmentId"] = commitment.Id.ToString(),
                    ["localDate"] = commitment.LocalDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    ["source"] = commitment.Source.ToString()
                }),
                timestamp: timestamp),
            ct);

    private Task PublishResolvedAsync(Commitment commitment, DateTimeOffset timestamp, CancellationToken ct) =>
        _eventBus.PublishAsync(
            ActivityEvent.Create(
                EventType.CommitmentResolved,
                EventSource,
                EventPayload.FromDictionary(new Dictionary<string, string>
                {
                    ["commitmentId"] = commitment.Id.ToString(),
                    ["status"] = commitment.Status.ToString()
                }),
                timestamp: timestamp),
            ct);

    private static VerificationMode ComputeVerification(Guid? goalId) =>
        goalId.HasValue ? VerificationMode.Both : VerificationMode.SelfReport;

    private static bool IsTerminalOutcome(CommitmentStatus status) =>
        status is CommitmentStatus.Kept
            or CommitmentStatus.Partial
            or CommitmentStatus.Missed
            or CommitmentStatus.NoAnswer;

    private static string ValidateAndNormalizeText(string text, string paramName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text, paramName);
        var trimmed = text.Trim();
        if (trimmed.Length > MaxTextLength)
        {
            throw new ArgumentException(
                $"Commitment text must be at most {MaxTextLength} characters.",
                paramName);
        }

        return trimmed;
    }

    private static string? NormalizeOptionalText(string? value, int maxLength, string paramName)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        if (trimmed.Length > maxLength)
        {
            throw new ArgumentException(
                $"Value must be at most {maxLength} characters.",
                paramName);
        }

        return trimmed;
    }

    private static void ValidateTargetMinutes(int? targetMinutes)
    {
        if (targetMinutes is <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(targetMinutes),
                targetMinutes,
                "Target minutes must be positive.");
        }
    }
}
