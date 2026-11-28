using System.Windows;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.UI.ViewModels;

namespace Zoe.UI.Services;

public sealed class WpfSpanCorrectionDialogService : ISpanCorrectionDialogService
{
    public SpanCorrectionResult? ShowCorrectionDialog(
        string application,
        string? windowTitle,
        ActivityCategory currentCategory,
        Guid? currentGoalId,
        IReadOnlyList<Goal> goals)
    {
        var viewModel = new SpanCorrectionViewModel(
            application,
            windowTitle,
            currentCategory,
            currentGoalId,
            goals);

        var dialog = new SpanCorrectionDialog
        {
            DataContext = viewModel,
            Owner = GetOwnerWindow()
        };

        return dialog.ShowDialog() == true ? viewModel.BuildResult() : null;
    }

    public void ShowError(string message)
    {
        var owner = GetOwnerWindow();
        if (owner is not null)
        {
            MessageBox.Show(owner, message, "Classification Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        else
        {
            MessageBox.Show(message, "Classification Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static Window? GetOwnerWindow()
    {
        var mainWindow = System.Windows.Application.Current?.MainWindow;
        return mainWindow is { IsVisible: true } ? mainWindow : null;
    }
}
