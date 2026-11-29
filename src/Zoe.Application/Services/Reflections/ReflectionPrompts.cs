using Zoe.Application.Interfaces;
using Zoe.Application.Services.CheckIns;

namespace Zoe.Application.Services.Reflections;

/// <summary>
/// Prompt kind, button ids, and copy for the evening reflection prompt (see CONTRIBUTING.md → Prompt kinds).
/// </summary>
public static class ReflectionPrompts
{
    public const string ReadyKind = "reflection.ready";
    public const string OpenButton = "open";
    public const string LaterButton = "later";

    public const string ReadyTitle = "Evening reflection";
    public const string ReadyBody = "Your evening reflection is ready.";
    public const string OpenLabel = "Reflect now";
    public const string LaterLabel = "Not tonight";

    public static PromptRequest BuildReadyPrompt(DateOnly localDate) =>
        new(
            Kind: ReadyKind,
            ReferenceId: CheckInPrompts.FormatDate(localDate),
            Title: ReadyTitle,
            BodyLines: [ReadyBody],
            Buttons:
            [
                new PromptButton(OpenButton, OpenLabel),
                new PromptButton(LaterButton, LaterLabel)
            ]);
}
