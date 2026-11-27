using Microsoft.Extensions.Logging;
using Zoe.Application.Interfaces;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Application.Services.CheckIns;

/// <summary>
/// Turns the answer to the morning check-in into today's commitment, due at the evening check-in.
/// Answers can arrive late or twice, so stale and duplicate answers change nothing.
/// </summary>
public sealed class MorningCheckInResponseHandler : IPromptResponseHandler
{
    private readonly ICommitmentService _commitmentService;
    private readonly ICommitmentRepository _commitments;
    private readonly ISettingsRepository _settingsRepository;
    private readonly TimeProvider _clock;
    private readonly ILogger<MorningCheckInResponseHandler> _logger;

    public MorningCheckInResponseHandler(
        ICommitmentService commitmentService,
        ICommitmentRepository commitments,
        ISettingsRepository settingsRepository,
        TimeProvider clock,
        ILogger<MorningCheckInResponseHandler> logger)
    {
        _commitmentService = commitmentService;
        _commitments = commitments;
        _settingsRepository = settingsRepository;
        _clock = clock;
        _logger = logger;
    }

    public string Kind => CheckInPrompts.MorningKind;

    public async Task HandleAsync(PromptResponse response, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(response);

        // "skip" needs nothing more: the PromptAnswered event already records the deliberate skip.
        if (response.ButtonId != CheckInPrompts.CommitButton)
        {
            return;
        }

        if (!CheckInPrompts.TryParseDate(response.ReferenceId, out var date))
        {
            _logger.LogWarning("Ignoring a morning check-in answer with reference {ReferenceId}", response.ReferenceId);
            return;
        }

        var today = LocalDay.Today(_clock);
        if (date != today)
        {
            _logger.LogInformation("Ignoring a stale morning check-in answer for {Date}", response.ReferenceId);
            return;
        }

        var text = response.Text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            _logger.LogInformation("Morning check-in for {Date} was committed with no text; treating it as no answer", response.ReferenceId);
            return;
        }

        var existing = await _commitments.GetForDateAsync(date, ct);
        if (existing.Any(commitment => CheckInPrompts.IsMorningCommitment(commitment, date)))
        {
            _logger.LogInformation("Today already has a morning commitment; ignoring a duplicate answer for {Date}", response.ReferenceId);
            return;
        }

        var settings = await _settingsRepository.GetAsync(ct) ?? new UserSettings();
        var dueAt = CheckInSchedule.ScheduledAt(settings, CheckInKind.Evening, date, _clock.LocalTimeZone);

        try
        {
            await _commitmentService.CreateAsync(text, date, dueAt, CommitmentSource.MorningCheckIn, ct: ct);
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning("Couldn't save the morning commitment for {Date}: {Reason}", response.ReferenceId, ex.Message);
        }
    }
}
