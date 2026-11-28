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

    public EveningCheckInHandler(ICommitmentRepository commitments, IPromptService prompts)
    {
        _commitments = commitments;
        _prompts = prompts;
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
            await _prompts.ShowAsync(BuildOutcomePrompt(commitment), ct);
        }
    }

    // #22 adds an evidence line and a "wrong" button; #16 reuses this prompt the next morning.
    public static PromptRequest BuildOutcomePrompt(
        Commitment commitment,
        string title = "Evening check-in",
        string question = "Did you do it?") =>
        new(
            Kind: CheckInPrompts.EveningKind,
            ReferenceId: commitment.Id.ToString(),
            Title: title,
            BodyLines: [commitment.Text, question],
            Buttons:
            [
                new PromptButton(CheckInPrompts.KeptButton, "Yes"),
                new PromptButton(CheckInPrompts.PartialButton, "Partly"),
                new PromptButton(CheckInPrompts.MissedButton, "No"),
                new PromptButton(CheckInPrompts.MovedButton, "Move it")
            ],
            TextBoxPlaceholder: "What got in the way? (optional)");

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
