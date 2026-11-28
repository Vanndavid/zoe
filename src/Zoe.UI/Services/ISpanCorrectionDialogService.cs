using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.UI.Services;

public sealed record SpanCorrectionResult(
    ActivityCategory Category,
    Guid? GoalId,
    CorrectionScope Scope,
    string? TitleFragment);

public interface ISpanCorrectionDialogService
{
    SpanCorrectionResult? ShowCorrectionDialog(
        string application,
        string? windowTitle,
        ActivityCategory currentCategory,
        Guid? currentGoalId,
        IReadOnlyList<Goal> goals);

    void ShowError(string message);
}
