using System.Globalization;
using Zoe.Application.Interfaces;
using Zoe.Application.Services.CheckIns;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Application.Services;

/// <summary>
/// Applies user-confirmed chat proposals through <see cref="IGoalService"/> and
/// <see cref="ICommitmentService"/> and formats confirmation/decline notes for the next user turn.
/// </summary>
public sealed class ChatProposalApplier
{
    private readonly IGoalRepository _goalRepository;
    private readonly IGoalService _goalService;
    private readonly ICommitmentService _commitmentService;
    private readonly ISettingsRepository _settingsRepository;
    private readonly TimeProvider _clock;

    public ChatProposalApplier(
        IGoalRepository goalRepository,
        IGoalService goalService,
        ICommitmentService commitmentService,
        ISettingsRepository settingsRepository,
        TimeProvider clock)
    {
        _goalRepository = goalRepository ?? throw new ArgumentNullException(nameof(goalRepository));
        _goalService = goalService ?? throw new ArgumentNullException(nameof(goalService));
        _commitmentService = commitmentService ?? throw new ArgumentNullException(nameof(commitmentService));
        _settingsRepository = settingsRepository ?? throw new ArgumentNullException(nameof(settingsRepository));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    public async Task<string> ApplyAsync(ChatProposal proposal, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(proposal);

        switch (proposal.Kind)
        {
            case ChatProposalKind.GoalUpdate:
                return await ApplyGoalUpdateAsync(proposal, ct);
            case ChatProposalKind.Commitment:
                return await ApplyCommitmentAsync(proposal, ct);
            case ChatProposalKind.Renegotiation:
                return await ApplyRenegotiationAsync(proposal, ct);
            default:
                throw new ArgumentOutOfRangeException(nameof(proposal), proposal.Kind, "Unknown proposal kind.");
        }
    }

    public static string FormatDeclinedNote(ChatProposal proposal)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        return $"[The user declined: {proposal.Summary}]";
    }

    private async Task<string> ApplyGoalUpdateAsync(ChatProposal proposal, CancellationToken ct)
    {
        if (proposal.GoalId is not { } goalId)
        {
            throw new InvalidOperationException("Goal update proposal is missing a goalId.");
        }

        var existing = await _goalRepository.GetByIdAsync(goalId, ct)
            ?? throw new KeyNotFoundException($"Goal '{goalId}' was not found.");

        if (proposal.Archive == true)
        {
            await _goalService.ArchiveAsync(existing.Id, ct);
            return $"[The user confirmed archiving goal \"{existing.Name}\".]";
        }

        var updated = new Goal
        {
            Id = existing.Id,
            Name = existing.Name,
            Description = existing.Description,
            Why = proposal.Why ?? existing.Why,
            LifeArea = existing.LifeArea,
            Horizon = proposal.Horizon ?? existing.Horizon,
            WeeklyHoursTarget = proposal.WeeklyHoursTarget ?? existing.WeeklyHoursTarget,
            Priority = existing.Priority,
            IsActive = existing.IsActive,
            CreatedAt = existing.CreatedAt,
            CompletedAt = existing.CompletedAt
        };

        await _goalService.UpdateAsync(updated, ct);
        return $"[The user confirmed: {proposal.Summary}]";
    }

    private async Task<string> ApplyCommitmentAsync(ChatProposal proposal, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(proposal.CommitmentText) || proposal.CommitmentDate is not { } date)
        {
            throw new InvalidOperationException("Commitment proposal is missing text or date.");
        }

        Guid? goalId = null;
        if (!string.IsNullOrWhiteSpace(proposal.GoalName))
        {
            var goals = await _goalRepository.GetAllAsync(ct);
            var match = goals.FirstOrDefault(g =>
                g.IsActive && string.Equals(g.Name, proposal.GoalName.Trim(), StringComparison.OrdinalIgnoreCase));
            goalId = match?.Id;
        }

        var settings = await _settingsRepository.GetAsync(ct) ?? new UserSettings();
        var dueAt = CheckInSchedule.ScheduledAt(settings, CheckInKind.Evening, date, _clock.LocalTimeZone);

        await _commitmentService.CreateAsync(
            text: proposal.CommitmentText.Trim(),
            localDate: date,
            dueAt: dueAt,
            source: CommitmentSource.Manual,
            goalId: goalId,
            ct: ct);

        return string.Format(
            CultureInfo.InvariantCulture,
            "[The user confirmed adding commitment \"{0}\" for {1:yyyy-MM-dd}.]",
            proposal.CommitmentText.Trim(),
            date);
    }

    private async Task<string> ApplyRenegotiationAsync(ChatProposal proposal, CancellationToken ct)
    {
        if (proposal.CommitmentId is not { } commitmentId || proposal.NewDate is not { } newDate)
        {
            throw new InvalidOperationException("Renegotiation proposal is missing commitmentId or newDate.");
        }

        var settings = await _settingsRepository.GetAsync(ct) ?? new UserSettings();
        var dueAt = CheckInSchedule.ScheduledAt(settings, CheckInKind.Evening, newDate, _clock.LocalTimeZone);

        await _commitmentService.RenegotiateAsync(
            id: commitmentId,
            newLocalDate: newDate,
            newDueAt: dueAt,
            reason: proposal.Reason,
            ct: ct);

        return string.Format(
            CultureInfo.InvariantCulture,
            "[The user confirmed moving commitment {0} to {1:yyyy-MM-dd}.]",
            commitmentId,
            newDate);
    }
}
