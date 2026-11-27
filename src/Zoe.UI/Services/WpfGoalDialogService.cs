using System.Windows;
using Zoe.Domain.Entities;
using Zoe.UI.ViewModels;

namespace Zoe.UI.Services;

public sealed class WpfGoalDialogService : IGoalDialogService
{
    public Goal? ShowEditDialog(Goal? existingGoal)
    {
        var viewModel = new GoalEditViewModel(existingGoal);
        var dialog = new GoalEditDialog
        {
            DataContext = viewModel,
            Owner = GetOwnerWindow()
        };

        return dialog.ShowDialog() == true ? viewModel.BuildGoal() : null;
    }

    public bool ConfirmDelete(Goal goal)
    {
        var owner = GetOwnerWindow();
        var message = $"Delete goal \"{goal.Name}\"? This cannot be undone.";
        var result = owner is not null
            ? MessageBox.Show(owner, message, "Delete Goal", MessageBoxButton.YesNo, MessageBoxImage.Warning)
            : MessageBox.Show(message, "Delete Goal", MessageBoxButton.YesNo, MessageBoxImage.Warning);

        return result == MessageBoxResult.Yes;
    }

    public void ShowError(string message)
    {
        var owner = GetOwnerWindow();
        if (owner is not null)
        {
            MessageBox.Show(owner, message, "Goal Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        else
        {
            MessageBox.Show(message, "Goal Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static Window? GetOwnerWindow()
    {
        var mainWindow = System.Windows.Application.Current?.MainWindow;
        return mainWindow is { IsVisible: true } ? mainWindow : null;
    }
}
