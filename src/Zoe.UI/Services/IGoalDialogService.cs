using Zoe.Domain.Entities;

namespace Zoe.UI.Services;

public interface IGoalDialogService
{
    Goal? ShowEditDialog(Goal? existingGoal);

    bool ConfirmDelete(Goal goal);

    void ShowError(string message);
}
