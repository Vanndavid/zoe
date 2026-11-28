using System.Windows;
using Zoe.Domain.Entities;
using Zoe.UI.ViewModels;

namespace Zoe.UI.Services;

public sealed class WpfCommitmentLinkDialogService : ICommitmentLinkDialogService
{
    public CommitmentLinkResult? ShowLinkDialog(Commitment commitment, IReadOnlyList<Goal> goals)
    {
        var viewModel = new CommitmentLinkViewModel(commitment, goals);
        var dialog = new CommitmentLinkDialog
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
            MessageBox.Show(owner, message, "Commitment Link Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        else
        {
            MessageBox.Show(message, "Commitment Link Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static Window? GetOwnerWindow()
    {
        var mainWindow = System.Windows.Application.Current?.MainWindow;
        return mainWindow is { IsVisible: true } ? mainWindow : null;
    }
}
