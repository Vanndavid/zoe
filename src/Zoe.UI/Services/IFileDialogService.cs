namespace Zoe.UI.Services;

public interface IFileDialogService
{
    string? ChooseSaveFile(string title, string filter, string defaultFileName);

    string? ChooseOpenFile(string title, string filter);

    bool Confirm(string title, string message);
}
