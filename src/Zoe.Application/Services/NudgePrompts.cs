using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Application.Services;

/// <summary>
/// Prompt kind, button ids, and prompt builder for nudges (see CONTRIBUTING.md → Prompt kinds).
/// </summary>
public static class NudgePrompts
{
    public const string Kind = "nudge";

    public const string BackButton = "back";
    public const string ThisIsWorkButton = "thisiswork";
    public const string MoveItButton = "moveit";
    public const string SnoozeButton = "snooze";

    public const string BackLabel = "Back to it";
    public const string ThisIsWorkLabel = "This is work";
    public const string MoveItLabel = "Move it to tomorrow";
    public const string SnoozeLabel = "Snooze 1h";

    public static PromptRequest BuildPrompt(Intervention intervention)
    {
        ArgumentNullException.ThrowIfNull(intervention);

        return new PromptRequest(
            Kind: Kind,
            ReferenceId: intervention.Id.ToString(),
            Title: GetTitle(intervention.Action),
            BodyLines: [intervention.Message],
            Buttons:
            [
                new PromptButton(BackButton, BackLabel),
                new PromptButton(ThisIsWorkButton, ThisIsWorkLabel),
                new PromptButton(MoveItButton, MoveItLabel),
                new PromptButton(SnoozeButton, SnoozeLabel)
            ]);
    }

    private static string GetTitle(InterventionAction action) => action switch
    {
        InterventionAction.Escalate => "Time to refocus",
        InterventionAction.Warn => "Heads up",
        _ => "Nudge"
    };
}
