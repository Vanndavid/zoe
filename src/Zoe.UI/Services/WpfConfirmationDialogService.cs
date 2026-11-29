using System.Windows;

namespace Zoe.UI.Services;

public sealed class WpfConfirmationDialogService : IConfirmationDialogService
{
    public bool Confirm(string title, string message)
    {
        var owner = GetOwnerWindow();
        var result = owner is not null
            ? MessageBox.Show(owner, message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning)
            : MessageBox.Show(message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning);

        return result == MessageBoxResult.Yes;
    }

    private static Window? GetOwnerWindow() =>
        System.Windows.Application.Current?.Windows.OfType<Window>().FirstOrDefault(window => window.IsActive)
        ?? System.Windows.Application.Current?.MainWindow;
}
