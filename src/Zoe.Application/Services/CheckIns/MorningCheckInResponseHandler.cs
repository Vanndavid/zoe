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
    private readonly ICommitmentCheckService? _commitmentCheckService;
    private readonly IPromptService? _prompts;
    private readonly ICommitmentSuggestionRepository? _suggestions;

    public MorningCheckInResponseHandler(
        ICommitmentService commitmentService,
        ICommitmentRepository commitments,
        ISettingsRepository settingsRepository,
        TimeProvider clock,
        ILogger<MorningCheckInResponseHandler> logger,
        ICommitmentCheckService? commitmentCheckService = null,
        IPromptService? prompts = null,
        ICommitmentSuggestionRepository? suggestions = null)
    {
        _commitmentService = commitmentService;
        _commitments = commitments;
        _settingsRepository = settingsRepository;
        _clock = clock;
        _logger = logger;
        _commitmentCheckService = commitmentCheckService;
        _prompts = prompts;
        _suggestions = suggestions;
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

        Commitment created;
        try
        {
            created = await _commitmentService.CreateAsync(text, date, dueAt, CommitmentSource.MorningCheckIn, ct: ct);
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning("Couldn't save the morning commitment for {Date}: {Reason}", response.ReferenceId, ex.Message);
            return;
        }

        if (_commitmentCheckService is null || _prompts is null || _suggestions is null)
        {
            return;
        }

        CommitmentCheck check;
        try
        {
            check = await _commitmentCheckService.CheckAsync(created, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Commitment check failed for commitment {CommitmentId}; keeping original", created.Id);
            return;
        }

        if (check.Verdict == CommitmentVerdict.Ok || string.IsNullOrWhiteSpace(check.Suggestion))
        {
            return;
        }

        var suggestion = check.Suggestion.Trim();
        var ifThen = string.IsNullOrWhiteSpace(check.IfThen) ? null : check.IfThen.Trim();

        await _suggestions.UpsertAsync(
            new CommitmentSuggestion
            {
                CommitmentId = created.Id,
                Suggestion = suggestion,
                IfThen = ifThen,
                CreatedAt = _clock.GetUtcNow()
            },
            ct);

        await _prompts.ShowAsync(BuildSuggestionPrompt(created.Id, check.Verdict, suggestion, ifThen), ct);
    }

    public static PromptRequest BuildSuggestionPrompt(
        Guid commitmentId,
        CommitmentVerdict verdict,
        string suggestion,
        string? ifThen)
    {
        var body = new List<string> { suggestion };
        if (!string.IsNullOrWhiteSpace(ifThen))
        {
            body.Add($"If-then: {ifThen.Trim()}");
        }

        var title = verdict == CommitmentVerdict.Overloaded
            ? "That's a lot for today"
            : "Make it sharper?";

        return new PromptRequest(
            Kind: CheckInPrompts.MorningSuggestKind,
            ReferenceId: commitmentId.ToString(),
            Title: title,
            BodyLines: body,
            Buttons:
            [
                new PromptButton(CheckInPrompts.UseButton, "Use this"),
                new PromptButton(CheckInPrompts.KeepButton, "Keep mine")
            ],
            TextBoxPlaceholder: "Or type your own version");
    }
}
