using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.UI.Services;

namespace Zoe.UI.ViewModels;

public partial class MainViewModel : ObservableObject
{
    private readonly MonitoringController _monitoringController;
    private readonly ISettingsRepository _settingsRepository;
    private readonly TimelineViewModel _timelineViewModel;
    private readonly SettingsViewModel _settingsViewModel;
    private readonly DispatcherTimer _timelineRefreshTimer;

    public MainViewModel(
        MonitoringController monitoringController,
        ISettingsRepository settingsRepository,
        TimelineViewModel timelineViewModel,
        GoalsViewModel goalsViewModel,
        SettingsViewModel settingsViewModel)
    {
        _monitoringController = monitoringController;
        _settingsRepository = settingsRepository;
        _timelineViewModel = timelineViewModel;
        _settingsViewModel = settingsViewModel;

        TimelineItems = _timelineViewModel.Items;
        Goals = goalsViewModel;
        Goals.PropertyChanged += OnGoalsPropertyChanged;
        MonitoringEnabled = true;
        AutoStart = true;

        // Shows new activity as the monitors record it.
        _timelineRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _timelineRefreshTimer.Tick += async (_, _) => await _timelineViewModel.LoadTodayAsync();

        _monitoringController.StateChanged += OnMonitoringStateChanged;
        ApplyMonitoringState(_monitoringController.IsRunning);

        _ = LoadAsync();
    }

    public ObservableCollection<TimelineItemViewModel> TimelineItems { get; }

    public GoalsViewModel Goals { get; }

    [ObservableProperty]
    private string _monitoringButtonText = "Start Monitoring";

    [ObservableProperty]
    private string _statusText = "Ready";

    [ObservableProperty]
    private bool _monitoringEnabled;

    [ObservableProperty]
    private bool _autoStart;

    [ObservableProperty]
    private string _lifeProfile = string.Empty;

    [ObservableProperty]
    private bool _checkInsEnabled = true;

    [ObservableProperty]
    private string _morningCheckInTime = "09:00";

    [ObservableProperty]
    private string _eveningCheckInTime = "18:00";

    [ObservableProperty]
    private bool _checkInMonday = true;

    [ObservableProperty]
    private bool _checkInTuesday = true;

    [ObservableProperty]
    private bool _checkInWednesday = true;

    [ObservableProperty]
    private bool _checkInThursday = true;

    [ObservableProperty]
    private bool _checkInFriday = true;

    [ObservableProperty]
    private bool _checkInSaturday;

    [ObservableProperty]
    private bool _checkInSunday;

    [ObservableProperty]
    private string _settingsValidationError = string.Empty;

    [RelayCommand]
    private async Task ToggleMonitoringAsync()
    {
        await _monitoringController.ToggleAsync();
        await RefreshTimelineAsync();
    }

    [RelayCommand]
    private async Task SaveSettingsAsync()
    {
        if (!SettingsViewModel.TryParseTime(MorningCheckInTime, out var morningTime))
        {
            SettingsValidationError = "Morning check-in time must be in HH:mm format (00:00–23:59).";
            StatusText = SettingsValidationError;
            return;
        }

        if (!SettingsViewModel.TryParseTime(EveningCheckInTime, out var eveningTime))
        {
            SettingsValidationError = "Evening check-in time must be in HH:mm format (00:00–23:59).";
            StatusText = SettingsValidationError;
            return;
        }

        SettingsValidationError = string.Empty;
        MorningCheckInTime = morningTime.ToString("HH:mm", CultureInfo.InvariantCulture);
        EveningCheckInTime = eveningTime.ToString("HH:mm", CultureInfo.InvariantCulture);

        await _settingsViewModel.SaveAsync(
            MonitoringEnabled,
            AutoStart,
            LifeProfile,
            CheckInsEnabled,
            morningTime,
            eveningTime,
            BuildCheckInDays());
        StatusText = "Settings saved";
    }

    private async Task LoadAsync()
    {
        var settings = await _settingsRepository.GetAsync();
        if (settings is not null)
        {
            MonitoringEnabled = settings.MonitoringEnabled;
            AutoStart = settings.AutoStartWithWindows;
            LifeProfile = settings.LifeProfile;
            CheckInsEnabled = settings.CheckInsEnabled;
            MorningCheckInTime = settings.MorningCheckInTime.ToString("HH:mm", CultureInfo.InvariantCulture);
            EveningCheckInTime = settings.EveningCheckInTime.ToString("HH:mm", CultureInfo.InvariantCulture);
            ApplyCheckInDays(settings.CheckInDays);
        }

        await Goals.LoadAsync();

        ApplyMonitoringState(_monitoringController.IsRunning);
        await RefreshTimelineAsync();
    }

    private void OnGoalsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(GoalsViewModel.StatusText) && !string.IsNullOrEmpty(Goals.StatusText))
        {
            StatusText = Goals.StatusText;
        }
    }

    private CheckInDays BuildCheckInDays()
    {
        var days = CheckInDays.None;
        if (CheckInMonday) days |= CheckInDays.Monday;
        if (CheckInTuesday) days |= CheckInDays.Tuesday;
        if (CheckInWednesday) days |= CheckInDays.Wednesday;
        if (CheckInThursday) days |= CheckInDays.Thursday;
        if (CheckInFriday) days |= CheckInDays.Friday;
        if (CheckInSaturday) days |= CheckInDays.Saturday;
        if (CheckInSunday) days |= CheckInDays.Sunday;
        return days;
    }

    private void ApplyCheckInDays(CheckInDays days)
    {
        CheckInMonday = days.HasFlag(CheckInDays.Monday);
        CheckInTuesday = days.HasFlag(CheckInDays.Tuesday);
        CheckInWednesday = days.HasFlag(CheckInDays.Wednesday);
        CheckInThursday = days.HasFlag(CheckInDays.Thursday);
        CheckInFriday = days.HasFlag(CheckInDays.Friday);
        CheckInSaturday = days.HasFlag(CheckInDays.Saturday);
        CheckInSunday = days.HasFlag(CheckInDays.Sunday);
    }

    private void OnMonitoringStateChanged(bool isRunning)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            ApplyMonitoringState(isRunning);
        }
        else
        {
            dispatcher.BeginInvoke(() => ApplyMonitoringState(isRunning));
        }
    }

    private void ApplyMonitoringState(bool isRunning)
    {
        if (isRunning)
        {
            _timelineRefreshTimer.Start();
            MonitoringButtonText = "Stop Monitoring";
            StatusText = "Monitoring active";
        }
        else
        {
            _timelineRefreshTimer.Stop();
            MonitoringButtonText = "Start Monitoring";
            StatusText = "Monitoring paused";
        }
    }

    private async Task RefreshTimelineAsync()
    {
        await _timelineViewModel.LoadTodayAsync();
        StatusText = $"Timeline updated — {TimelineItems.Count} events today";
    }
}
