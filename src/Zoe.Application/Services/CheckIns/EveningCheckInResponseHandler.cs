using Microsoft.Extensions.Logging;
using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Application.Services.CheckIns;

/// <summary>
/// Records the answer to "Did you do it?". Moving a commitment is a first-class answer: it creates a
/// linked successor on the next check-in day. Answers to a commitment that is no longer open are stale.
/// </summary>
public sealed class EveningCheckInResponseHandler : IPromptResponseHandler
{
    private readonly ICommitmentService _commitmentService;
    private readonly ICommitmentRepository _commitments;
    private readonly ISettingsRepository _settingsRepository;
    private readonly TimeProvider _clock;
    private readonly ILogger<EveningCheckInResponseHandler> _logger;
    private readonly ITodayViewNavigator? _todayViewNavigator;

    public EveningCheckInResponseHandler(
        ICommitmentService commitmentService,
        ICommitmentRepository commitments,
        ISettingsRepository settingsRepository,
        TimeProvider clock,
        ILogger<EveningCheckInResponseHandler> logger,
        ITodayViewNavigator? todayViewNavigator = null)
    {
        _commitmentService = commitmentService;
        _commitments = commitments;
        _settingsRepository = settingsRepository;
        _clock = clock;
        _logger = logger;
        _todayViewNavigator = todayViewNavigator;
    }

    public string Kind => CheckInPrompts.EveningKind;

    public async Task HandleAsync(PromptResponse response, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(response);

        CommitmentStatus? outcome = response.ButtonId switch
        {
            CheckInPrompts.KeptButton => CommitmentStatus.Kept,
            CheckInPrompts.PartialButton => CommitmentStatus.Partial,
            CheckInPrompts.MissedButton => CommitmentStatus.Missed,
            _ => null
        };

        var isMoved = response.ButtonId == CheckInPrompts.MovedButton;
        var isWrong = response.ButtonId == CheckInPrompts.WrongButton;

        if (outcome is null && !isMoved && !isWrong)
        {
            return;
        }

        if (!Guid.TryParse(response.ReferenceId, out var commitmentId))
        {
            _logger.LogWarning("Ignoring an evening check-in answer with reference {ReferenceId}", response.ReferenceId);
            return;
        }

        var commitment = await _commitments.GetByIdAsync(commitmentId, ct);
        if (commitment is null || commitment.Status != CommitmentStatus.Open)
        {
            _logger.LogInformation(
                "Ignoring a stale or duplicate evening check-in answer for commitment {CommitmentId}",
                commitmentId);
            return;
        }

        if (isWrong)
        {
            _todayViewNavigator?.OpenTodayView(commitment.LocalDate);
            return;
        }

        var reason = string.IsNullOrWhiteSpace(response.Text) ? null : response.Text.Trim();

        try
        {
            if (outcome is { } status)
            {
                await _commitmentService.RecordOutcomeAsync(commitment.Id, status, reason, ct);
                return;
            }

            var settings = await _settingsRepository.GetAsync(ct) ?? new UserSettings();
            var nextDay = CheckInSchedule.NextCheckInDay(settings, commitment.LocalDate);
            var dueAt = CheckInSchedule.ScheduledAt(settings, CheckInKind.Evening, nextDay, _clock.LocalTimeZone);
            await _commitmentService.RenegotiateAsync(commitment.Id, nextDay, dueAt, reason: reason, ct: ct);
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning("Couldn't record the answer for commitment {CommitmentId}: {Reason}", commitmentId, ex.Message);
        }
    }
}
