using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Application.Services.CheckIns;

/// <summary>
/// Evening check-in: asks whether each of today's open commitments happened, or, when today had
/// none, whether there is something to commit to for the next check-in day.
/// </summary>
public sealed class EveningCheckInHandler : ICheckInHandler
{
    private readonly ICommitmentRepository _commitments;
    private readonly IPromptService _prompts;
    private readonly ICommitmentEvidenceService? _evidenceService;
    private readonly IGoalRepository? _goalRepository;

    public EveningCheckInHandler(
        ICommitmentRepository commitments,
        IPromptService prompts,
        ICommitmentEvidenceService? evidenceService = null,
        IGoalRepository? goalRepository = null)
    {
        _commitments = commitments;
        _prompts = prompts;
        _evidenceService = evidenceService;
        _goalRepository = goalRepository;
    }

    public CheckInKind Kind => CheckInKind.Evening;

    public async Task RunAsync(DateOnly localDate, CancellationToken ct = default)
    {
        var today = await _commitments.GetForDateAsync(localDate, ct);

        if (today.Count == 0)
        {
            await _prompts.ShowAsync(BuildNothingTodayPrompt(localDate), ct);
            return;
        }

        foreach (var commitment in today.Where(commitment => commitment.Status == CommitmentStatus.Open))
        {
            var evidenceLine = await BuildEvidenceLineAsync(commitment, ct);
            await _prompts.ShowAsync(BuildOutcomePrompt(commitment, evidenceLine: evidenceLine), ct);
        }
    }

    // #16 reuses this prompt the next morning; when evidenceLine is provided (#22), adds it before the
    // question along with a "That's wrong" button.
    public static PromptRequest BuildOutcomePrompt(
        Commitment commitment,
        string title = "Evening check-in",
        string question = "Did you do it?",
        string? evidenceLine = null)
    {
        var bodyLines = new List<string> { commitment.Text };
        var hasEvidence = !string.IsNullOrWhiteSpace(evidenceLine);
        if (hasEvidence)
        {
            bodyLines.Add(evidenceLine!);
        }

        bodyLines.Add(question);

        var buttons = new List<PromptButton>
        {
            new(CheckInPrompts.KeptButton, "Yes"),
            new(CheckInPrompts.PartialButton, "Partly"),
            new(CheckInPrompts.MissedButton, "No"),
            new(CheckInPrompts.MovedButton, "Move it")
        };

        if (hasEvidence)
        {
            buttons.Add(new PromptButton(CheckInPrompts.WrongButton, "That's wrong"));
        }

        return new PromptRequest(
            Kind: CheckInPrompts.EveningKind,
            ReferenceId: commitment.Id.ToString(),
            Title: title,
            BodyLines: bodyLines,
            Buttons: buttons,
            TextBoxPlaceholder: "What got in the way? (optional)");
    }

    public static string FormatEvidenceLine(CommitmentEvidence evidence, string goalName)
    {
        var observed = CommitmentEvidenceService.FormatDuration(evidence.Observed);
        if (evidence.TargetMinutes is { } targetMinutes)
        {
            var target = CommitmentEvidenceService.FormatDuration(TimeSpan.FromMinutes(targetMinutes));
            return $"Zoe saw {observed} on {goalName} today (target {target}).";
        }

        return $"Zoe saw {observed} on {goalName} today.";
    }

    private async Task<string?> BuildEvidenceLineAsync(Commitment commitment, CancellationToken ct)
    {
        if (commitment.GoalId is not { } goalId || _evidenceService is null)
        {
            return null;
        }

        var evidence = await _evidenceService.GetAsync(commitment, ct);
        if (evidence is null)
        {
            return null;
        }

        var goal = _goalRepository is not null
            ? await _goalRepository.GetByIdAsync(goalId, ct)
            : null;
        var goalName = string.IsNullOrWhiteSpace(goal?.Name) ? "that goal" : goal.Name;

        return FormatEvidenceLine(evidence, goalName);
    }

    public static PromptRequest BuildNothingTodayPrompt(DateOnly localDate) =>
        new(
            Kind: CheckInPrompts.EveningNoneKind,
            ReferenceId: CheckInPrompts.FormatDate(localDate),
            Title: "Evening check-in",
            BodyLines: ["Anything you want to commit to for tomorrow?"],
            Buttons:
            [
                new PromptButton(CheckInPrompts.CommitButton, "Commit"),
                new PromptButton(CheckInPrompts.NotNowButton, "Not now")
            ],
            TextBoxPlaceholder: "One thing, in a few words");
}
