using Microsoft.Extensions.Logging;
using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Application.Services.CheckIns;

/// <summary>
/// Saves the response to the lowered-ask "Just one line?" prompt as a OneLine reflection for
/// the previous check-in day. Duplicate deliveries are ignored.
/// </summary>
public sealed class OneLineResponseHandler : IPromptResponseHandler
{
    private readonly IReflectionService _reflectionService;
    private readonly IReflectionRepository _reflections;
    private readonly ISettingsRepository _settingsRepository;
    private readonly ILogger<OneLineResponseHandler> _logger;

    public OneLineResponseHandler(
        IReflectionService reflectionService,
        IReflectionRepository reflections,
        ISettingsRepository settingsRepository,
        ILogger<OneLineResponseHandler> logger)
    {
        _reflectionService = reflectionService;
        _reflections = reflections;
        _settingsRepository = settingsRepository;
        _logger = logger;
    }

    public string Kind => CheckInPrompts.OneLineKind;

    public async Task HandleAsync(PromptResponse response, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(response);

        if (response.ButtonId != CheckInPrompts.SendButton)
        {
            return;
        }

        if (!CheckInPrompts.TryParseDate(response.ReferenceId, out var localDate))
        {
            _logger.LogWarning("Ignoring a one-line answer with reference {ReferenceId}", response.ReferenceId);
            return;
        }

        var text = response.Text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            _logger.LogInformation("One-line prompt for {Date} was sent with no text; nothing saved", response.ReferenceId);
            return;
        }

        var settings = await _settingsRepository.GetAsync(ct) ?? new UserSettings();
        var targetDate = CheckInSchedule.PreviousCheckInDay(settings, localDate) ?? localDate.AddDays(-1);

        var existing = await _reflections.GetRangeAsync(targetDate, targetDate, ReflectionKind.OneLine, ct);
        if (existing.Any(reflection => string.Equals(reflection.Text, text, StringComparison.OrdinalIgnoreCase)))
        {
            _logger.LogInformation("Ignoring a duplicate one-line answer for {Date}", response.ReferenceId);
            return;
        }

        try
        {
            await _reflectionService.SaveAsync(
                targetDate,
                ReflectionKind.OneLine,
                text,
                prompt: CheckInPrompts.OneLinePromptText,
                ct: ct);
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning(
                "Couldn't save the one-line reflection for {Date}: {Reason}",
                CheckInPrompts.FormatDate(targetDate),
                ex.Message);
        }
    }
}
