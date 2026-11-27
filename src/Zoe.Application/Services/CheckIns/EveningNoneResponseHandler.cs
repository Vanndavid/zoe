using Microsoft.Extensions.Logging;
using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Application.Services.CheckIns;

/// <summary>
/// Answer to "Anything you want to commit to for tomorrow?": a commitment for the next check-in day,
/// created at most once however often the answer arrives.
/// </summary>
public sealed class EveningNoneResponseHandler : IPromptResponseHandler
{
    private readonly ICommitmentService _commitmentService;
    private readonly ICommitmentRepository _commitments;
    private readonly ISettingsRepository _settingsRepository;
    private readonly TimeProvider _clock;
    private readonly ILogger<EveningNoneResponseHandler> _logger;

    public EveningNoneResponseHandler(
        ICommitmentService commitmentService,
        ICommitmentRepository commitments,
        ISettingsRepository settingsRepository,
        TimeProvider clock,
        ILogger<EveningNoneResponseHandler> logger)
    {
        _commitmentService = commitmentService;
        _commitments = commitments;
        _settingsRepository = settingsRepository;
        _clock = clock;
        _logger = logger;
    }

    public string Kind => CheckInPrompts.EveningNoneKind;

    public async Task HandleAsync(PromptResponse response, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(response);

        if (response.ButtonId != CheckInPrompts.CommitButton)
        {
            return;
        }

        if (!CheckInPrompts.TryParseDate(response.ReferenceId, out var date))
        {
            _logger.LogWarning("Ignoring a \"nothing today\" answer with reference {ReferenceId}", response.ReferenceId);
            return;
        }

        var text = response.Text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            _logger.LogInformation("\"Nothing today\" answer for {Date} had no text; nothing to commit to", response.ReferenceId);
            return;
        }

        var settings = await _settingsRepository.GetAsync(ct) ?? new UserSettings();
        var nextDay = CheckInSchedule.NextCheckInDay(settings, date);

        var existing = await _commitments.GetForDateAsync(nextDay, ct);
        if (existing.Any(commitment =>
                commitment.Source == CommitmentSource.EveningCheckIn &&
                string.Equals(commitment.Text, text, StringComparison.OrdinalIgnoreCase)))
        {
            _logger.LogInformation("Ignoring a duplicate \"nothing today\" answer for {Date}", response.ReferenceId);
            return;
        }

        var dueAt = CheckInSchedule.ScheduledAt(settings, CheckInKind.Evening, nextDay, _clock.LocalTimeZone);

        try
        {
            await _commitmentService.CreateAsync(text, nextDay, dueAt, CommitmentSource.EveningCheckIn, ct: ct);
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning("Couldn't save the commitment for {Date}: {Reason}", CheckInPrompts.FormatDate(nextDay), ex.Message);
        }
    }
}
