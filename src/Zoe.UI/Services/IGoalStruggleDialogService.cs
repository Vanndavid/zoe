using Zoe.Domain.Enums;

namespace Zoe.UI.Services;

public interface IGoalStruggleDialogService
{
    double? PromptShrinkTarget(string goalName, double? currentTarget);

    GoalHorizon? PromptChangeHorizon(string goalName, GoalHorizon currentHorizon);
}
