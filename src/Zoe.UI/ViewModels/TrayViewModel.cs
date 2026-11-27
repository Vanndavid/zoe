using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Zoe.Application.Interfaces;
using Zoe.UI.Services;

namespace Zoe.UI.ViewModels;

public sealed partial class TrayViewModel : ObservableObject, ITrayStatus
{
    private readonly MonitoringController _monitoringController;
    private readonly Action _openWindow;
    private readonly Func<Task> _quitApplication;

    public TrayViewModel(
        MonitoringController monitoringController,
        Action openWindow,
        Func<Task> quitApplication)
    {
        _monitoringController = monitoringController;
        _openWindow = openWindow;
        _quitApplication = quitApplication;

        _monitoringController.StateChanged += OnMonitoringStateChanged;
        SyncMonitoringState();
    }

    [ObservableProperty]
    private string _toolTipText = "Zoe";

    [ObservableProperty]
    private string _toggleMonitoringHeader = "Resume monitoring";

    public void SetStatusLine(string? text)
    {
        var formatted = string.IsNullOrWhiteSpace(text)
            ? "Zoe"
            : $"Zoe\n{text.Trim()}";

        RunOnUiThread(() => ToolTipText = formatted);
    }

    public void SyncMonitoringState() =>
        RunOnUiThread(() => ApplyMonitoringState(_monitoringController.IsRunning));

    [RelayCommand]
    private void Open() => _openWindow();

    [RelayCommand]
    private Task ToggleMonitoringAsync() => _monitoringController.ToggleAsync();

    [RelayCommand]
    private Task QuitAsync() => _quitApplication();

    private void OnMonitoringStateChanged(bool isRunning) =>
        RunOnUiThread(() => ApplyMonitoringState(isRunning));

    private void ApplyMonitoringState(bool isRunning) =>
        ToggleMonitoringHeader = isRunning ? "Pause monitoring" : "Resume monitoring";

    private static void RunOnUiThread(Action action)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
        }
        else
        {
            dispatcher.BeginInvoke(action);
        }
    }
}
