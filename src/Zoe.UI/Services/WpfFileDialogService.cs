using System.Windows;
using Microsoft.Win32;

namespace Zoe.UI.Services;

public sealed class WpfFileDialogService : IFileDialogService
{
    public string? ChooseSaveFile(string title, string filter, string defaultFileName)
    {
        var dialog = new SaveFileDialog { Title = title, Filter = filter, FileName = defaultFileName, AddExtension = true };
        return dialog.ShowDialog(GetOwnerWindow()) == true ? dialog.FileName : null;
    }

    public string? ChooseOpenFile(string title, string filter)
    {
        var dialog = new OpenFileDialog { Title = title, Filter = filter, CheckFileExists = true };
        return dialog.ShowDialog(GetOwnerWindow()) == true ? dialog.FileName : null;
    }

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
