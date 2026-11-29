using Zoe.Application.Interfaces;
using Zoe.Application.Services.CheckIns;
using Zoe.Application.Time;

namespace Zoe.Application.Services.Reviews;

/// <summary>
/// Prompt kind, button ids, and copy for the weekly review prompt (see CONTRIBUTING.md → Prompt kinds).
/// </summary>
public static class WeeklyReviewPrompts
{
    public const string ReadyKind = "review.weekly.ready";
    public const string OpenButton = "open";
    public const string LaterButton = "later";

    public const string ReadyTitle = "Weekly review";
    public const string ReadyBody = "Your weekly review is ready.";
    public const string OpenLabel = "Open review";
    public const string LaterLabel = "Later";

    public static PromptRequest BuildReadyPrompt(DateOnly weekStart) =>
        new(
            Kind: ReadyKind,
            ReferenceId: CheckInPrompts.FormatDate(LocalDay.WeekStart(weekStart)),
            Title: ReadyTitle,
            BodyLines: [ReadyBody],
            Buttons:
            [
                new PromptButton(OpenButton, OpenLabel),
                new PromptButton(LaterButton, LaterLabel)
            ]);
}
