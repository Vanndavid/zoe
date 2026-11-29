using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Zoe.Application.Interfaces;
using Zoe.Application.Services;
using Zoe.Application.Services.Spans;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.UI.Services;

namespace Zoe.UI.ViewModels;

/// <summary>
/// The Today tab: a date-navigable timeline bar, merged span list, commitments with observed time,
/// category totals for the selected day, and weekly progress bars for active goals.
/// </summary>
public sealed partial class TodayViewModel : ObservableObject
{
    private static readonly SolidColorBrush WorkBrush = Freeze(Color.FromRgb(0x2B, 0x7B, 0xBB));
    private static readonly SolidColorBrush LearningBrush = Freeze(Color.FromRgb(0x2E, 0x9E, 0x5B));
    private static readonly SolidColorBrush AdminBrush = Freeze(Color.FromRgb(0x60, 0x7D, 0x8B));
    private static readonly SolidColorBrush CommunicationBrush = Freeze(Color.FromRgb(0x8E, 0x5C, 0xC5));
    private static readonly SolidColorBrush LeisureBrush = Freeze(Color.FromRgb(0xE6, 0x8A, 0x2E));
    private static readonly SolidColorBrush DistractionBrush = Freeze(Color.FromRgb(0xD6, 0x45, 0x45));
    private static readonly SolidColorBrush UnclassifiedBrush = Freeze(Color.FromRgb(0xB0, 0xBE, 0xC5));
    private static readonly SolidColorBrush IdleBrush = Freeze(Color.FromRgb(0xD5, 0xD8, 0xDC));
    private static readonly SolidColorBrush MeetingBrush = Freeze(Color.FromRgb(0x00, 0x89, 0x7B));

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IGoalRepository _goalRepository;
    private readonly ICommitmentRepository _commitmentRepository;
    private readonly ICommitmentLinkDialogService _linkDialogService;
    private readonly ISpanCorrectionDialogService _correctionDialogService;
    private readonly TimeProvider _clock;
    private readonly ICalendarService? _calendarService;
    private readonly DispatcherTimer _refreshTimer;
    private int _loadVersion;

    public TodayViewModel(
        IServiceScopeFactory scopeFactory,
        IGoalRepository goalRepository,
        ICommitmentRepository commitmentRepository,
        ICommitmentLinkDialogService linkDialogService,
        ISpanCorrectionDialogService correctionDialogService,
        TimeProvider clock,
        ICalendarService? calendarService = null)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _goalRepository = goalRepository ?? throw new ArgumentNullException(nameof(goalRepository));
        _commitmentRepository = commitmentRepository ?? throw new ArgumentNullException(nameof(commitmentRepository));
        _linkDialogService = linkDialogService ?? throw new ArgumentNullException(nameof(linkDialogService));
        _correctionDialogService = correctionDialogService ?? throw new ArgumentNullException(nameof(correctionDialogService));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _calendarService = calendarService;

        _selectedDate = LocalDay.Today(_clock);

        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        _refreshTimer.Tick += OnRefreshTimerTick;
        _refreshTimer.Start();
    }

    public event Action? CommitmentsChanged;

    public event Action? ClassificationRulesChanged;

    public ObservableCollection<MeetingSegmentViewModel> MeetingSegments { get; } = [];

    public ObservableCollection<AllDayEventViewModel> AllDayEvents { get; } = [];

    public ObservableCollection<TimelineSegmentViewModel> TimelineSegments { get; } = [];

    public ObservableCollection<TodaySpanItemViewModel> Spans { get; } = [];

    public ObservableCollection<TodayCommitmentEvidenceViewModel> Commitments { get; } = [];

    public ObservableCollection<TodayCategoryTotalViewModel> CategoryTotals { get; } = [];

    public ObservableCollection<TodayGoalProgressViewModel> WeeklyGoals { get; } = [];

    public IReadOnlyList<CategoryLegendItem> LegendItems { get; } =
    [
        new("Work", WorkBrush),
        new("Learning", LearningBrush),
        new("Admin", AdminBrush),
        new("Communication", CommunicationBrush),
        new("Leisure", LeisureBrush),
        new("Distraction", DistractionBrush),
        new("Unclassified", UnclassifiedBrush),
        new("Idle", IdleBrush)
    ];

    [ObservableProperty]
    private DateOnly _selectedDate;

    [ObservableProperty]
    private string _timelineRangeStartText = string.Empty;

    [ObservableProperty]
    private string _timelineRangeEndText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTimelineAxis))]
    private bool _hasSpans;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTimelineAxis))]
    private bool _hasMeetingSegments;

    [ObservableProperty]
    private bool _hasAllDayEvents;

    public bool HasTimelineAxis => HasSpans || HasMeetingSegments;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoCommitments))]
    private bool _hasCommitments;

    public bool HasNoCommitments => !HasCommitments;

    [ObservableProperty]
    private string _summaryLineText = "Active: 0m   •   Idle: 0m";

    [ObservableProperty]
    private string _statusText = string.Empty;

    public DateTime? SelectedDateTime
    {
        get => SelectedDate.ToDateTime(TimeOnly.MinValue);
        set
        {
            if (value.HasValue)
            {
                SelectedDate = DateOnly.FromDateTime(value.Value);
            }
        }
    }

    public bool IsToday => SelectedDate == LocalDay.Today(_clock);

    public string CommitmentsHeading => IsToday
        ? "Today's commitments"
        : $"Commitments ({SelectedDate.ToString("d MMM", CultureInfo.CurrentCulture)})";

    public string WeekHeading
    {
        get
        {
            var weekStart = LocalDay.WeekStart(SelectedDate);
            var weekEnd = weekStart.AddDays(6);
            return $"Weekly goals ({weekStart.ToString("d MMM", CultureInfo.CurrentCulture)} – {weekEnd.ToString("d MMM", CultureInfo.CurrentCulture)})";
        }
    }

    partial void OnSelectedDateChanged(DateOnly value)
    {
        OnPropertyChanged(nameof(SelectedDateTime));
        OnPropertyChanged(nameof(IsToday));
        OnPropertyChanged(nameof(CommitmentsHeading));
        OnPropertyChanged(nameof(WeekHeading));
        NextDayCommand.NotifyCanExecuteChanged();
        SyncAutoRefreshTimer();
        _ = LoadAsync();
    }

    public void NavigateToDate(DateOnly localDate)
    {
        if (SelectedDate != localDate)
        {
            SelectedDate = localDate;
        }
        else
        {
            SyncAutoRefreshTimer();
            _ = LoadAsync();
        }
    }

    [RelayCommand]
    private void PreviousDay()
    {
        SelectedDate = SelectedDate.AddDays(-1);
    }

    [RelayCommand(CanExecute = nameof(CanGoNextDay))]
    private void NextDay()
    {
        SelectedDate = SelectedDate.AddDays(1);
    }

    [RelayCommand]
    private async Task GoToTodayAsync()
    {
        var today = LocalDay.Today(_clock);
        if (SelectedDate != today)
        {
            SelectedDate = today;
        }
        else
        {
            SyncAutoRefreshTimer();
            await LoadAsync();
        }
    }

    [RelayCommand]
    private Task RefreshAsync() => LoadAsync();

    [RelayCommand]
    private async Task LinkCommitmentGoalAsync(TodayCommitmentEvidenceViewModel? item)
    {
        if (item is null || !item.CanLink)
        {
            return;
        }

        try
        {
            var commitment = await _commitmentRepository.GetByIdAsync(item.Id);
            if (commitment is null || commitment.Status != CommitmentStatus.Open)
            {
                await LoadAsync();
                return;
            }

            var goals = await _goalRepository.GetAllAsync();
            var result = _linkDialogService.ShowLinkDialog(commitment, goals);
            if (result is null)
            {
                return;
            }

            using (var scope = _scopeFactory.CreateScope())
            {
                var service = scope.ServiceProvider.GetRequiredService<ICommitmentService>();
                await service.UpdateDetailsAsync(
                    commitment.Id,
                    goalId: result.GoalId,
                    clearGoal: result.ClearGoal,
                    targetMinutes: result.TargetMinutes);
            }

            await LoadAsync();
            CommitmentsChanged?.Invoke();
        }
        catch (Exception ex)
        {
            StatusText = ex.Message;
            _linkDialogService.ShowError(ex.Message);
        }
    }

    [RelayCommand]
    private async Task ChangeSpanAsync(TodaySpanItemViewModel? item)
    {
        if (item is null || !item.CanChange)
        {
            return;
        }

        var displaySpan = item.SourceDisplaySpan;
        if (string.IsNullOrWhiteSpace(displaySpan.Application))
        {
            return;
        }

        var goals = await _goalRepository.GetAllAsync();
        var result = _correctionDialogService.ShowCorrectionDialog(
            displaySpan.Application,
            displaySpan.WindowTitle,
            displaySpan.Category,
            displaySpan.GoalId,
            goals);

        if (result is null)
        {
            return;
        }

        try
        {
            using (var scope = _scopeFactory.CreateScope())
            {
                var correctionService = scope.ServiceProvider.GetRequiredService<IClassificationCorrectionService>();
                var sourceSpans = displaySpan.SourceSpans;

                if (result.Scope == CorrectionScope.ThisSpan && sourceSpans is { Count: > 0 })
                {
                    foreach (var sourceSpan in sourceSpans)
                    {
                        await correctionService.CorrectAsync(
                            sourceSpan,
                            result.Category,
                            result.GoalId,
                            CorrectionScope.ThisSpan);
                    }
                }
                else
                {
                    var targetSpan = SelectRepresentativeSpan(displaySpan);
                    await correctionService.CorrectAsync(
                        targetSpan,
                        result.Category,
                        result.GoalId,
                        result.Scope,
                        result.TitleFragment);
                }
            }

            await LoadAsync();
            if (result.Scope != CorrectionScope.ThisSpan)
            {
                ClassificationRulesChanged?.Invoke();
            }
        }
        catch (Exception ex)
        {
            StatusText = $"Couldn't update classification: {ex.Message}";
            _correctionDialogService.ShowError(ex.Message);
        }
    }

    public async Task LoadAsync()
    {
        var version = ++_loadVersion;
        var date = SelectedDate;

        NextDayCommand.NotifyCanExecuteChanged();
        SyncAutoRefreshTimer();

        try
        {
            IReadOnlyList<ActivitySpan> rawSpans;
            DayProgress dayProgress;
            WeekProgress weekProgress;
            var commitments = await _commitmentRepository.GetForDateAsync(date);
            var evidenceByCommitment = new Dictionary<Guid, CommitmentEvidence?>();

            using (var scope = _scopeFactory.CreateScope())
            {
                var spanService = scope.ServiceProvider.GetRequiredService<ISpanService>();
                var progressService = scope.ServiceProvider.GetRequiredService<IGoalProgressService>();
                var evidenceService = scope.ServiceProvider.GetRequiredService<ICommitmentEvidenceService>();

                rawSpans = await spanService.GetSpansAsync(date);
                dayProgress = await progressService.GetDayAsync(date);
                weekProgress = await progressService.GetWeekAsync(date);

                foreach (var commitment in commitments)
                {
                    evidenceByCommitment[commitment.Id] = await evidenceService.GetAsync(commitment);
                }
            }

            var goals = await _goalRepository.GetAllAsync();

            IReadOnlyList<BusyBlock> busyBlocks = [];
            if (_calendarService is not null)
            {
                try
                {
                    busyBlocks = await _calendarService.GetBusyAsync(date);
                }
                catch (Exception)
                {
                    busyBlocks = [];
                }
            }

            if (version != _loadVersion)
            {
                return;
            }

            var goalNames = goals.ToDictionary(goal => goal.Id, goal => goal.Name);
            var zone = _clock.LocalTimeZone;

            UpdateTimelineAndMeetings(rawSpans, busyBlocks, date, zone);
            UpdateMergedSpans(rawSpans, goalNames, zone);
            UpdateCommitments(commitments, evidenceByCommitment, goalNames);
            UpdateCategoryTotals(dayProgress);
            UpdateWeeklyGoals(weekProgress);

            var meetingSummary = CalendarBusySummary.Summarize(busyBlocks, date, zone);
            SummaryLineText = meetingSummary.MeetingCount > 0
                ? $"Active: {FormatDuration(dayProgress.Active)}   •   Idle: {FormatDuration(dayProgress.Idle)}   •   Meetings: {FormatDuration(meetingSummary.TotalBusyTime)}"
                : $"Active: {FormatDuration(dayProgress.Active)}   •   Idle: {FormatDuration(dayProgress.Idle)}";
            StatusText = Spans.Count == 0 && !HasMeetingSegments && !HasAllDayEvents
                ? "No activity recorded on this day."
                : string.Empty;
        }
        catch (Exception ex)
        {
            if (version == _loadVersion)
            {
                StatusText = $"Couldn't load day view: {ex.Message}";
            }
        }
    }

    private bool CanGoNextDay() => SelectedDate < LocalDay.Today(_clock);

    private async void OnRefreshTimerTick(object? sender, EventArgs e)
    {
        if (SelectedDate == LocalDay.Today(_clock))
        {
            await LoadAsync();
        }
        else
        {
            _refreshTimer.Stop();
        }
    }

    private void SyncAutoRefreshTimer()
    {
        if (SelectedDate == LocalDay.Today(_clock))
        {
            if (!_refreshTimer.IsEnabled)
            {
                _refreshTimer.Start();
            }
        }
        else if (_refreshTimer.IsEnabled)
        {
            _refreshTimer.Stop();
        }
    }

    private void UpdateTimelineAndMeetings(
        IReadOnlyList<ActivitySpan> spans,
        IReadOnlyList<BusyBlock> busyBlocks,
        DateOnly date,
        TimeZoneInfo zone)
    {
        TimelineSegments.Clear();
        MeetingSegments.Clear();
        AllDayEvents.Clear();

        foreach (var block in busyBlocks)
        {
            if (block.IsAllDay)
            {
                AllDayEvents.Add(new AllDayEventViewModel(block.Title, $"{block.Title}\nAll-day event"));
            }
        }

        HasAllDayEvents = AllDayEvents.Count > 0;

        var orderedSpans = spans
            .Where(span => span.Duration > TimeSpan.Zero)
            .OrderBy(span => span.Start)
            .ToList();

        var clippedMeetings = CalendarBusySummary.ClipTimedBlocks(busyBlocks, date, zone);

        if (orderedSpans.Count == 0 && clippedMeetings.Count == 0)
        {
            TimelineRangeStartText = string.Empty;
            TimelineRangeEndText = string.Empty;
            HasSpans = false;
            HasMeetingSegments = false;
            return;
        }

        DateTimeOffset earliest;
        DateTimeOffset latest;
        if (orderedSpans.Count > 0 && clippedMeetings.Count > 0)
        {
            var spanStart = orderedSpans[0].Start;
            var spanEnd = orderedSpans.Max(span => span.End);
            var meetingStart = clippedMeetings[0].Start;
            var meetingEnd = clippedMeetings.Max(meeting => meeting.End);

            earliest = spanStart < meetingStart ? spanStart : meetingStart;
            latest = spanEnd > meetingEnd ? spanEnd : meetingEnd;
        }
        else if (orderedSpans.Count > 0)
        {
            earliest = orderedSpans[0].Start;
            latest = orderedSpans.Max(span => span.End);
        }
        else
        {
            earliest = clippedMeetings[0].Start;
            latest = clippedMeetings.Max(meeting => meeting.End);
        }

        var totalTicks = (latest - earliest).Ticks;

        TimelineRangeStartText = FormatClockTime(earliest, zone);
        TimelineRangeEndText = FormatClockTime(latest, zone);
        HasSpans = orderedSpans.Count > 0;
        HasMeetingSegments = clippedMeetings.Count > 0;

        if (totalTicks <= 0)
        {
            return;
        }

        foreach (var span in orderedSpans)
        {
            var startFraction = (double)(span.Start - earliest).Ticks / totalTicks;
            var widthFraction = (double)span.Duration.Ticks / totalTicks;
            var brush = span.Kind == SpanKind.Idle
                ? IdleBrush
                : BrushForCategory(ActivityCategories.Of(span));
            var tooltip = BuildSegmentTooltip(span, zone);

            TimelineSegments.Add(new TimelineSegmentViewModel(startFraction, widthFraction, brush, tooltip));
        }

        foreach (var meeting in clippedMeetings)
        {
            var duration = meeting.End - meeting.Start;
            var startFraction = (double)(meeting.Start - earliest).Ticks / totalTicks;
            var widthFraction = (double)duration.Ticks / totalTicks;
            var timeRange = $"{FormatClockTime(meeting.Start, zone)} – {FormatClockTime(meeting.End, zone)}";
            var tooltip = $"{meeting.Block.Title}\n{timeRange} ({FormatDuration(duration)})";

            MeetingSegments.Add(new MeetingSegmentViewModel(
                startFraction,
                widthFraction,
                meeting.Block.Title,
                MeetingBrush,
                tooltip));
        }
    }

    private void UpdateMergedSpans(
        IReadOnlyList<ActivitySpan> spans,
        IReadOnlyDictionary<Guid, string> goalNames,
        TimeZoneInfo zone)
    {
        Spans.Clear();
        var merged = DisplaySpanMerger.Merge(spans);

        foreach (var span in merged)
        {
            var isIdle = span.Kind == SpanKind.Idle;
            var timeRange = $"{FormatClockTime(span.Start, zone)} – {FormatClockTime(span.End, zone)}";
            var application = isIdle ? "Idle" : (span.Application ?? "Unknown");
            var title = isIdle ? string.Empty : (span.WindowTitle ?? string.Empty);
            var categoryLabel = isIdle ? "Idle" : span.Category.ToString();
            var brush = isIdle ? IdleBrush : BrushForCategory(span.Category);
            var goalName = !isIdle && span.GoalId is { } goalId
                ? goalNames.GetValueOrDefault(goalId, string.Empty)
                : string.Empty;

            var canChange = !isIdle && !string.IsNullOrWhiteSpace(span.Application);

            Spans.Add(new TodaySpanItemViewModel(
                timeRange,
                FormatDuration(span.Duration),
                application,
                title,
                categoryLabel,
                brush,
                goalName,
                canChange,
                span));
        }
    }

    private void UpdateCommitments(
        IReadOnlyList<Commitment> commitments,
        IReadOnlyDictionary<Guid, CommitmentEvidence?> evidenceByCommitment,
        IReadOnlyDictionary<Guid, string> goalNames)
    {
        Commitments.Clear();

        foreach (var commitment in commitments.OrderBy(c => c.CreatedAt))
        {
            var status = commitment.Status switch
            {
                CommitmentStatus.Open => "Open",
                CommitmentStatus.Kept => "Kept",
                CommitmentStatus.Partial => "Partly",
                CommitmentStatus.Missed => "Missed",
                CommitmentStatus.Renegotiated => "Moved",
                CommitmentStatus.NoAnswer => "No answer",
                _ => commitment.Status.ToString()
            };

            var goalName = commitment.GoalId is { } goalId
                ? goalNames.GetValueOrDefault(goalId, "Linked goal")
                : string.Empty;

            evidenceByCommitment.TryGetValue(commitment.Id, out var evidence);

            string evidenceText;
            var progressPercent = 0.0;
            var hasTarget = false;

            if (evidence is not null)
            {
                var observedText = FormatDuration(evidence.Observed);
                if (evidence.TargetMinutes is { } targetMinutes and > 0)
                {
                    var targetText = FormatDuration(TimeSpan.FromMinutes(targetMinutes));
                    evidenceText = $"{observedText} / {targetText}";
                    progressPercent = Math.Clamp(evidence.Observed.TotalMinutes / targetMinutes * 100.0, 0.0, 100.0);
                    hasTarget = true;
                }
                else
                {
                    evidenceText = $"{observedText} observed";
                }
            }
            else
            {
                evidenceText = string.Empty;
            }

            Commitments.Add(new TodayCommitmentEvidenceViewModel(
                commitment.Id,
                commitment.Text,
                status,
                goalName,
                !string.IsNullOrEmpty(goalName),
                evidenceText,
                !string.IsNullOrEmpty(evidenceText),
                progressPercent,
                hasTarget,
                commitment.Status == CommitmentStatus.Open));
        }

        HasCommitments = Commitments.Count > 0;
    }

    private ActivitySpan SelectRepresentativeSpan(DisplaySpan displaySpan)
    {
        if (displaySpan.SourceSpans is { Count: > 0 } sources)
        {
            if (!string.IsNullOrWhiteSpace(displaySpan.WindowTitle))
            {
                var matchingTitle = sources.LastOrDefault(source =>
                    string.Equals(source.WindowTitle?.Trim(), displaySpan.WindowTitle, StringComparison.Ordinal));
                if (matchingTitle is not null)
                {
                    return matchingTitle;
                }
            }

            return sources[^1];
        }

        return new ActivitySpan
        {
            LocalDate = LocalDay.Of(displaySpan.Start, _clock.LocalTimeZone),
            Start = displaySpan.Start,
            End = displaySpan.End,
            Kind = displaySpan.Kind,
            Application = displaySpan.Application,
            WindowTitle = displaySpan.WindowTitle,
            Category = displaySpan.Category.ToString(),
            GoalId = displaySpan.GoalId
        };
    }

    private void UpdateCategoryTotals(DayProgress dayProgress)
    {
        CategoryTotals.Clear();
        var activeSeconds = dayProgress.Active.TotalSeconds;

        foreach (var category in dayProgress.Categories)
        {
            var percent = activeSeconds > 0
                ? $"{Math.Round(category.Time.TotalSeconds / activeSeconds * 100.0):0}%"
                : "0%";

            CategoryTotals.Add(new TodayCategoryTotalViewModel(
                category.Category.ToString(),
                FormatDuration(category.Time),
                percent,
                BrushForCategory(category.Category)));
        }
    }

    private void UpdateWeeklyGoals(WeekProgress weekProgress)
    {
        WeeklyGoals.Clear();

        foreach (var goal in weekProgress.Goals)
        {
            var hours = goal.Time.TotalHours;
            var hasTarget = goal.WeeklyHoursTarget is > 0;
            var progressText = goal.WeeklyHoursTarget is { } target
                ? $"{hours:0.#}h / {target:0.#}h"
                : $"{hours:0.#}h";
            var progressPercent = goal.WeeklyHoursTarget is { } targetHours and > 0
                ? Math.Clamp(hours / targetHours * 100.0, 0.0, 100.0)
                : 0.0;
            var percentLabel = goal.WeeklyHoursTarget is { } targetForPercent and > 0
                ? $"{Math.Round(hours / targetForPercent * 100.0):0}%"
                : "No target";

            WeeklyGoals.Add(new TodayGoalProgressViewModel(
                goal.GoalName,
                progressText,
                percentLabel,
                progressPercent,
                hasTarget));
        }
    }

    private static string BuildSegmentTooltip(ActivitySpan span, TimeZoneInfo zone)
    {
        var timeRange = $"{FormatClockTime(span.Start, zone)} – {FormatClockTime(span.End, zone)}";
        var duration = FormatDuration(span.Duration);

        if (span.Kind == SpanKind.Idle)
        {
            return $"Idle\n{timeRange} ({duration})";
        }

        var app = string.IsNullOrWhiteSpace(span.Application) ? "Unknown" : span.Application;
        var category = ActivityCategories.Of(span);
        var title = string.IsNullOrWhiteSpace(span.WindowTitle) ? null : span.WindowTitle.Trim();

        return title is null
            ? $"{app}\n{category} • {timeRange} ({duration})"
            : $"{app}\n{title}\n{category} • {timeRange} ({duration})";
    }

    private static string FormatClockTime(DateTimeOffset instant, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(instant, zone).ToString("HH:mm", CultureInfo.InvariantCulture);

    private static string FormatDuration(TimeSpan duration) =>
        CommitmentEvidenceService.FormatDuration(duration);

    private static Brush BrushForCategory(ActivityCategory category) => category switch
    {
        ActivityCategory.Work => WorkBrush,
        ActivityCategory.Learning => LearningBrush,
        ActivityCategory.Admin => AdminBrush,
        ActivityCategory.Communication => CommunicationBrush,
        ActivityCategory.Leisure => LeisureBrush,
        ActivityCategory.Distraction => DistractionBrush,
        _ => UnclassifiedBrush
    };

    private static SolidColorBrush Freeze(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}

public sealed record MeetingSegmentViewModel(
    double StartFraction,
    double WidthFraction,
    string Title,
    Brush Brush,
    string ToolTipText);

public sealed record AllDayEventViewModel(
    string Title,
    string ToolTipText);

public sealed record TimelineSegmentViewModel(
    double StartFraction,
    double WidthFraction,
    Brush Brush,
    string ToolTipText);

public sealed record CategoryLegendItem(string Label, Brush Brush);

public sealed record TodaySpanItemViewModel(
    string TimeRange,
    string DurationText,
    string Application,
    string WindowTitle,
    string Category,
    Brush CategoryBrush,
    string GoalName,
    bool CanChange,
    DisplaySpan SourceDisplaySpan);

public sealed record TodayCategoryTotalViewModel(
    string CategoryName,
    string DurationText,
    string PercentText,
    Brush Brush);

public sealed record TodayCommitmentEvidenceViewModel(
    Guid Id,
    string Text,
    string Status,
    string GoalName,
    bool HasGoal,
    string EvidenceText,
    bool HasEvidence,
    double ProgressPercent,
    bool HasTarget,
    bool CanLink);

public sealed record TodayGoalProgressViewModel(
    string GoalName,
    string ProgressText,
    string PercentLabel,
    double ProgressPercent,
    bool HasTarget);
