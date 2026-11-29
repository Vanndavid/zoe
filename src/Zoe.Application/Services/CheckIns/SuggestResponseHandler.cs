using Microsoft.Extensions.Logging;
using Zoe.Application.Interfaces;
using Zoe.Domain.Enums;

namespace Zoe.Application.Services.CheckIns;

/// <summary>
/// Applies the user's answer to a morning commitment pushback prompt (<c>checkin.morning.suggest</c>):
/// typed text wins (keeping the suggested if-then plan when present), <c>use</c> adopts the
/// suggestion and its if-then plan, and <c>keep</c> leaves the commitment unchanged.
/// Stale answers (when the commitment is no longer Open) are ignored.
/// </summary>
public sealed class SuggestResponseHandler : IPromptResponseHandler
{
    private readonly ICommitmentService _commitmentService;
    private readonly ICommitmentRepository _commitments;
    private readonly ICommitmentSuggestionRepository _suggestions;
    private readonly ILogger<SuggestResponseHandler> _logger;

    public SuggestResponseHandler(
        ICommitmentService commitmentService,
        ICommitmentRepository commitments,
        ICommitmentSuggestionRepository suggestions,
        ILogger<SuggestResponseHandler> logger)
    {
        _commitmentService = commitmentService;
        _commitments = commitments;
        _suggestions = suggestions;
        _logger = logger;
    }

    public string Kind => CheckInPrompts.MorningSuggestKind;

    public async Task HandleAsync(PromptResponse response, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(response);

        if (response.ButtonId is not (CheckInPrompts.UseButton or CheckInPrompts.KeepButton))
        {
            return;
        }

        if (!Guid.TryParse(response.ReferenceId, out var commitmentId))
        {
            _logger.LogWarning("Ignoring a morning suggestion answer with reference {ReferenceId}", response.ReferenceId);
            return;
        }

        var commitment = await _commitments.GetByIdAsync(commitmentId, ct);
        if (commitment is null || commitment.Status != CommitmentStatus.Open)
        {
            _logger.LogInformation(
                "Ignoring a stale morning suggestion answer for commitment {CommitmentId}",
                commitmentId);
            return;
        }

        if (response.ButtonId == CheckInPrompts.KeepButton)
        {
            await _suggestions.DeleteAsync(commitmentId, ct);
            return;
        }

        var stored = await _suggestions.GetByCommitmentIdAsync(commitmentId, ct);
        var typed = string.IsNullOrWhiteSpace(response.Text) ? null : response.Text.Trim();

        string? nextText;
        string? nextIfThen;

        if (typed is not null)
        {
            nextText = typed;
            nextIfThen = stored?.IfThen;
        }
        else if (stored is not null && !string.IsNullOrWhiteSpace(stored.Suggestion))
        {
            nextText = stored.Suggestion;
            nextIfThen = stored.IfThen;
        }
        else
        {
            _logger.LogInformation(
                "Ignoring a morning suggestion answer for commitment {CommitmentId} because no suggestion was found",
                commitmentId);
            return;
        }

        try
        {
            await _commitmentService.UpdateDetailsAsync(
                commitmentId,
                text: nextText,
                ifThenPlan: nextIfThen,
                ct: ct);
            await _suggestions.DeleteAsync(commitmentId, ct);
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning(
                "Couldn't update commitment {CommitmentId} from morning suggestion: {Reason}",
                commitmentId,
                ex.Message);
        }
        catch (InvalidOperationException ex)
        {
            _logger.LogInformation(
                "Ignoring a stale morning suggestion answer for commitment {CommitmentId}: {Reason}",
                commitmentId,
                ex.Message);
        }
    }
}
