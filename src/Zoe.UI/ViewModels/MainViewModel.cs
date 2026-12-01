using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Zoe.Application.Services;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.UI.Services;

namespace Zoe.UI.ViewModels;

public partial class MainViewModel : ObservableObject
{
    private const string TimeFormat = "HH:mm";

    private readonly MonitoringController _monitoringController;
    private readonly TimelineViewModel _timelineViewModel;
    private readonly SettingsViewModel _settingsViewModel;
    private readonly DispatcherTimer _timelineRefreshTimer;

    public MainViewModel(
        MonitoringController monitoringController,
        TodayViewModel todayViewModel,
        CheckInsViewModel checkInsViewModel,
        JournalViewModel journalViewModel,
        ChatViewModel chatViewModel,
        TimelineViewModel timelineViewModel,
        GoalsViewModel goalsViewModel,
        MemoriesViewModel memoriesViewModel,
        SettingsViewModel settingsViewModel,
        ActivityRulesViewModel activityRulesViewModel,
        TodayCommitmentViewModel todayCommitmentViewModel,
        DataViewModel dataViewModel)
    {
        TodayView = todayViewModel;
        CheckIns = checkInsViewModel;
        Journal = journalViewModel;
        Chat = chatViewModel;
        ActivityRules = activityRulesViewModel;
        TodayView.ClassificationRulesChanged += () => _ = ActivityRules.LoadAsync();
        Today = todayCommitmentViewModel;
        CheckIns.OutcomeChanged += () =>
        {
            _ = Today.LoadAsync();
            _ = Journal.LoadAsync();
        };
        Data = dataViewModel;
        Data.DataReplaced += () => _ = LoadAsync();
        Today.CommitmentsChanged += () =>
        {
            _ = TodayView.LoadAsync();
            _ = Journal.LoadAsync();
        };
        TodayView.CommitmentsChanged += () =>
        {
            _ = Today.LoadAsync();
            _ = Journal.LoadAsync();
        };
        _monitoringController = monitoringController;
        _timelineViewModel = timelineViewModel;
        _settingsViewModel = settingsViewModel;
        _settingsViewModel.CalendarChanged += () => _ = TodayView.LoadAsync();

        TimelineItems = _timelineViewModel.Items;
        Goals = goalsViewModel;
        Goals.PropertyChanged += OnGoalsPropertyChanged;
        Chat.DataChanged += () =>
        {
            _ = Goals.LoadAsync();
            _ = Today.LoadAsync();
            _ = TodayView.LoadAsync();
            _ = Journal.LoadAsync();
        };
        Memories = memoriesViewModel;
        Memories.PropertyChanged += OnMemoriesPropertyChanged;

        ApplySettingsToFields(new UserSettings());

        // Shows new activity as the monitors record it.
        _timelineRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _timelineRefreshTimer.Tick += async (_, _) => await _timelineViewModel.LoadTodayAsync();

        _monitoringController.StateChanged += OnMonitoringStateChanged;
        ApplyMonitoringState(_monitoringController.IsRunning);

        _ = LoadAsync();
    }

    public TodayViewModel TodayView { get; }

    public CheckInsViewModel CheckIns { get; }

    public JournalViewModel Journal { get; }

    public ChatViewModel Chat { get; }

    public ObservableCollection<TimelineItemViewModel> TimelineItems { get; }

    public GoalsViewModel Goals { get; }

    public MemoriesViewModel Memories { get; }

    public SettingsViewModel Settings => _settingsViewModel;

    public ActivityRulesViewModel ActivityRules { get; }

    public TodayCommitmentViewModel Today { get; }

    public DataViewModel Data { get; }

    public IReadOnlyList<CoachTone> CoachTones { get; } =
    [
        CoachTone.Gentle,
        CoachTone.Straight,
        CoachTone.Blunt
    ];

    public IReadOnlyList<DayOfWeek> WeeklyReviewDays { get; } =
    [
        DayOfWeek.Monday,
        DayOfWeek.Tuesday,
        DayOfWeek.Wednesday,
        DayOfWeek.Thursday,
        DayOfWeek.Friday,
        DayOfWeek.Saturday,
        DayOfWeek.Sunday
    ];

    [ObservableProperty]
    private int _selectedTabIndex;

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
    private CoachTone _coachTone = CoachTone.Straight;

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
    private bool _weeklyReviewEnabled = true;

    [ObservableProperty]
    private DayOfWeek _weeklyReviewDay = DayOfWeek.Sunday;

    [ObservableProperty]
    private string _weeklyReviewTime = "17:00";

    [ObservableProperty]
    private bool _monthlyReviewEnabled = true;

    [ObservableProperty]
    private bool _quarterlyReviewEnabled = true;

    [ObservableProperty]
    private string _workDayStartText = "09:00";

    [ObservableProperty]
    private string _workDayEndText = "17:00";

    [ObservableProperty]
    private string _interventionCooldownMinutesText = "15";

    [ObservableProperty]
    private string _maxInterventionsPerHourText = "3";

    [ObservableProperty]
    private string _quietHoursStartText = string.Empty;

    [ObservableProperty]
    private string _quietHoursEndText = string.Empty;

    [ObservableProperty]
    private string _rawEventRetentionDaysText = "180";

    [ObservableProperty]
    private string _monthlyBudgetUsdText = "15.00";

    [ObservableProperty]
    private string _monthlyBudgetError = string.Empty;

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

        if (!SettingsViewModel.TryParseTime(WeeklyReviewTime, out var weeklyTime))
        {
            SettingsValidationError = "Weekly review time must be in HH:mm format (00:00–23:59).";
            StatusText = SettingsValidationError;
            return;
        }

        var input = new SettingsFormInput(
            MonitoringEnabled,
            AutoStart,
            LifeProfile,
            WorkDayStartText,
            WorkDayEndText,
            InterventionCooldownMinutesText,
            MaxInterventionsPerHourText,
            QuietHoursStartText,
            QuietHoursEndText,
            RawEventRetentionDaysText,
            MonthlyBudgetUsdText,
            CoachTone);

        if (!UserSettingsEditor.TryBuildEdits(input, out var baseEdits, out var error) || baseEdits is null)
        {
            SettingsValidationError = error ?? "Invalid settings.";
            StatusText = SettingsValidationError;
            return;
        }

        var edits = baseEdits with
        {
            CheckInsEnabled = CheckInsEnabled,
            MorningCheckInTime = morningTime,
            EveningCheckInTime = eveningTime,
            CheckInDays = BuildCheckInDays(),
            WeeklyReviewEnabled = WeeklyReviewEnabled,
            WeeklyReviewDay = WeeklyReviewDay,
            WeeklyReviewTime = weeklyTime,
            MonthlyReviewEnabled = MonthlyReviewEnabled,
            QuarterlyReviewEnabled = QuarterlyReviewEnabled,
            CoachTone = CoachTone
        };

        SettingsValidationError = string.Empty;
        MonthlyBudgetError = string.Empty;
        var saved = await _settingsViewModel.SaveAsync(edits);
        ApplySettingsToFields(saved);
        StatusText = "Settings saved";
    }

    [RelayCommand]
    private async Task SaveMonthlyBudgetAsync()
    {
        if (!UserSettingsEditor.TryParseMonthlyBudget(MonthlyBudgetUsdText, out var budget, out var error))
        {
            MonthlyBudgetError = error ?? "Invalid monthly budget.";
            StatusText = MonthlyBudgetError;
            return;
        }

        MonthlyBudgetError = string.Empty;
        var saved = await _settingsViewModel.SaveAsync(new SettingsEdits { MonthlyBudgetUsd = budget });
        MonthlyBudgetUsdText = saved.MonthlyBudgetUsd.ToString("F2", CultureInfo.InvariantCulture);
        StatusText = "Monthly budget saved";
    }

    private async Task LoadAsync()
    {
        var settings = await _settingsViewModel.LoadAsync();
        ApplySettingsToFields(settings);

        await Today.LoadAsync();
        await TodayView.LoadAsync();
        await CheckIns.LoadAsync();
        await Journal.LoadAsync();
        await Goals.LoadAsync();
        await Memories.LoadAsync();
        await Chat.LoadAsync();
        await ActivityRules.LoadAsync();
        await Data.LoadAsync();

        ApplyMonitoringState(_monitoringController.IsRunning);
        await RefreshTimelineAsync();
    }

    private void OnGoalsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(GoalsViewModel.StatusText) && !string.IsNullOrEmpty(Goals.StatusText))
        {
            StatusText = Goals.StatusText;
            _ = Today.LoadAsync();
            _ = TodayView.LoadAsync();
        }
    }

    private void OnMemoriesPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MemoriesViewModel.StatusText) && !string.IsNullOrEmpty(Memories.StatusText))
        {
            StatusText = Memories.StatusText;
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

    private void ApplySettingsToFields(UserSettings settings)
    {
        MonitoringEnabled = settings.MonitoringEnabled;
        AutoStart = settings.AutoStartWithWindows;
        LifeProfile = settings.LifeProfile;
        CoachTone = settings.CoachTone;
        CheckInsEnabled = settings.CheckInsEnabled;
        MorningCheckInTime = settings.MorningCheckInTime.ToString(TimeFormat, CultureInfo.InvariantCulture);
        EveningCheckInTime = settings.EveningCheckInTime.ToString(TimeFormat, CultureInfo.InvariantCulture);
        ApplyCheckInDays(settings.CheckInDays);
        WeeklyReviewEnabled = settings.WeeklyReviewEnabled;
        WeeklyReviewDay = settings.WeeklyReviewDay;
        WeeklyReviewTime = settings.WeeklyReviewTime.ToString(TimeFormat, CultureInfo.InvariantCulture);
        MonthlyReviewEnabled = settings.MonthlyReviewEnabled;
        QuarterlyReviewEnabled = settings.QuarterlyReviewEnabled;
        WorkDayStartText = settings.WorkDayStart.ToString(TimeFormat, CultureInfo.InvariantCulture);
        WorkDayEndText = settings.WorkDayEnd.ToString(TimeFormat, CultureInfo.InvariantCulture);
        InterventionCooldownMinutesText = settings.InterventionCooldownMinutes.ToString(CultureInfo.InvariantCulture);
        MaxInterventionsPerHourText = settings.MaxInterventionsPerHour.ToString(CultureInfo.InvariantCulture);
        QuietHoursStartText = settings.QuietHoursStart?.ToString(TimeFormat, CultureInfo.InvariantCulture) ?? string.Empty;
        QuietHoursEndText = settings.QuietHoursEnd?.ToString(TimeFormat, CultureInfo.InvariantCulture) ?? string.Empty;
        RawEventRetentionDaysText = settings.RawEventRetentionDays.ToString(CultureInfo.InvariantCulture);
        MonthlyBudgetUsdText = settings.MonthlyBudgetUsd.ToString("F2", CultureInfo.InvariantCulture);
        MonthlyBudgetError = string.Empty;
        SettingsValidationError = string.Empty;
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
