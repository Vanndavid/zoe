using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows.Controls;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Zoe.Application.Interfaces;
using Zoe.Infrastructure.Services;
using Zoe.UI.Services;

namespace Zoe.UI.ViewModels;

/// <summary>
/// Settings → Data: export and import everything, and restore a daily backup.
/// </summary>
public sealed partial class DataViewModel : ObservableObject
{
    private const string PlainFilter = "Zoe export (*.json)|*.json";
    private const string EncryptedFilter = "Encrypted Zoe export (*.zoe-export)|*.zoe-export";
    private const string AnyExportFilter = "Zoe exports (*.zoe-export;*.json)|*.zoe-export;*.json";

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IDatabaseRestoreService _restoreService;
    private readonly IFileDialogService _dialogs;
    private readonly TimeProvider _clock;

    public DataViewModel(
        IServiceScopeFactory scopeFactory,
        IDatabaseRestoreService restoreService,
        IFileDialogService dialogs,
        TimeProvider clock)
    {
        _scopeFactory = scopeFactory;
        _restoreService = restoreService;
        _dialogs = dialogs;
        _clock = clock;
    }

    /// <summary>Raised after an import or restore replaced the data, so views can reload.</summary>
    public event Action? DataReplaced;

    public ObservableCollection<BackupItem> Backups { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RestoreBackupCommand))]
    private BackupItem? _selectedBackup;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ImportCommand))]
    private bool _canImport;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ExportCommand))]
    [NotifyCanExecuteChangedFor(nameof(ImportCommand))]
    [NotifyCanExecuteChangedFor(nameof(RestoreBackupCommand))]
    private bool _isBusy;

    [ObservableProperty]
    private string _statusText = string.Empty;

    public async Task LoadAsync()
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            CanImport = await scope.ServiceProvider.GetRequiredService<IDataExportService>().IsDatabaseEmptyAsync();
        }
        catch (Exception ex)
        {
            StatusText = $"Couldn't check the database: {ex.Message}";
        }

        RefreshBackups();
    }

    [RelayCommand(CanExecute = nameof(IsIdle))]
    private Task ExportAsync(object? passwordBox) => RunAsync(async () =>
    {
        var password = ReadPassword(passwordBox);
        var encrypted = !string.IsNullOrEmpty(password);
        var stamp = LocalDayStamp();
        var path = _dialogs.ChooseSaveFile(
            "Export Zoe's data",
            encrypted ? EncryptedFilter : PlainFilter,
            encrypted ? $"zoe-{stamp}{DataExportService.EncryptedExtension}" : $"zoe-{stamp}.json");
        if (path is null)
        {
            return;
        }

        using var scope = _scopeFactory.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IDataExportService>().ExportAsync(path, password);
        ClearPassword(passwordBox);
        StatusText = encrypted
            ? $"Exported and encrypted to {path}. Keep the password safe: without it the file can't be read."
            : $"Exported to {path}. The file isn't encrypted; add a password to encrypt it.";
    });

    [RelayCommand(CanExecute = nameof(CanRunImport))]
    private Task ImportAsync(object? passwordBox) => RunAsync(async () =>
    {
        var path = _dialogs.ChooseOpenFile("Import Zoe's data", AnyExportFilter);
        if (path is null)
        {
            return;
        }

        using (var scope = _scopeFactory.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IDataExportService>().ImportAsync(path, ReadPassword(passwordBox));
        }

        ClearPassword(passwordBox);
        StatusText = "Imported.";
        await LoadAsync();
        DataReplaced?.Invoke();
    });

    [RelayCommand(CanExecute = nameof(CanRestore))]
    private Task RestoreBackupAsync() => RunAsync(async () =>
    {
        var backup = SelectedBackup!;
        if (!_dialogs.Confirm(
                "Restore backup",
                $"Replace all of Zoe's current data with the backup from {backup.Label}? Anything recorded since then is lost."))
        {
            return;
        }

        await _restoreService.RestoreAsync(backup.Path);
        StatusText = $"Restored the backup from {backup.Label}.";
        await LoadAsync();
        DataReplaced?.Invoke();
    });

    [RelayCommand]
    private void RefreshBackups()
    {
        var selected = SelectedBackup?.Path;
        Backups.Clear();
        foreach (var backup in _restoreService.GetBackups())
        {
            Backups.Add(BackupItem.From(backup, _clock.LocalTimeZone));
        }

        SelectedBackup = Backups.FirstOrDefault(item => item.Path == selected) ?? Backups.FirstOrDefault();
    }

    private bool IsIdle() => !IsBusy;

    private bool CanRunImport() => !IsBusy && CanImport;

    private bool CanRestore() => !IsBusy && SelectedBackup is not null;

    private async Task RunAsync(Func<Task> action)
    {
        IsBusy = true;
        try
        {
            await action();
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or IOException
                                       or UnauthorizedAccessException or Win32Exception)
        {
            StatusText = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private string LocalDayStamp() =>
        TimeZoneInfo.ConvertTime(_clock.GetUtcNow(), _clock.LocalTimeZone).ToString("yyyyMMdd");

    // Passwords come from a PasswordBox passed as the command parameter, since its Password can't be bound.
    private static string? ReadPassword(object? passwordBox) =>
        passwordBox is PasswordBox box && box.Password.Length > 0 ? box.Password : null;

    private static void ClearPassword(object? passwordBox) => (passwordBox as PasswordBox)?.Clear();
}

public sealed record BackupItem(string Path, string Label)
{
    public static BackupItem From(BackupInfo backup, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(backup.CreatedAt, zone);
        var label = $"{local:ddd d MMM yyyy, HH:mm}{(backup.IsEncrypted ? " (encrypted)" : string.Empty)}";
        return new BackupItem(backup.Path, label);
    }

    public override string ToString() => Label;
}
