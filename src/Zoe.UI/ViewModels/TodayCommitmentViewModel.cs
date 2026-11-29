using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Zoe.Application.Interfaces;
using Zoe.Application.Services;
using Zoe.Application.Services.CheckIns;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.UI.Services;

namespace Zoe.UI.ViewModels;

/// <summary>
/// The Today strip above the tabs: today's commitments and how they went, plus a way to set the
/// day's one thing by hand when the morning toast was missed and link commitments to goals.
/// </summary>
public sealed partial class TodayCommitmentViewModel : ObservableObject
{
    private readonly ICommitmentRepository _commitments;
    private readonly IGoalRepository _goals;
    private readonly ISettingsRepository _settingsRepository;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ICommitmentLinkDialogService _linkDialogService;
    private readonly TimeProvider _clock;
    private readonly DispatcherTimer _refreshTimer;

    public TodayCommitmentViewModel(
        ICommitmentRepository commitments,
        IGoalRepository goals,
        ISettingsRepository settingsRepository,
        IServiceScopeFactory scopeFactory,
        ICommitmentLinkDialogService linkDialogService,
        TimeProvider clock)
    {
        _commitments = commitments;
        _goals = goals;
        _settingsRepository = settingsRepository;
        _scopeFactory = scopeFactory;
        _linkDialogService = linkDialogService;
        _clock = clock;

        // Answers arrive from toasts in the background, so look again every so often.
        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(20) };
        _refreshTimer.Tick += async (_, _) => await LoadAsync();
        _refreshTimer.Start();
    }

    public event Action? CommitmentsChanged;

    public ObservableCollection<TodayCommitmentItem> Items { get; } = [];

    [ObservableProperty]
    private string _heading = "Today";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowAddInput))]
    [NotifyCanExecuteChangedFor(nameof(BeginAddCommand))]
    [NotifyCanExecuteChangedFor(nameof(CommitCommand))]
    private bool _canAddMore = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowAddInput))]
    [NotifyPropertyChangedFor(nameof(CanCancelAdd))]
    private bool _isAdding;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowAddInput))]
    [NotifyPropertyChangedFor(nameof(CanCancelAdd))]
    private bool _hasItems;

    public bool ShowAddInput => CanAddMore && (!HasItems || IsAdding);

    public bool CanCancelAdd => HasItems && IsAdding;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CommitCommand))]
    private string _newCommitmentText = string.Empty;

    [ObservableProperty]
    private string _statusText = string.Empty;

    public async Task LoadAsync()
    {
        try
        {
            var today = LocalDay.Today(_clock);
            var commitments = await _commitments.GetForDateAsync(today);
            var goals = await _goals.GetAllAsync();
            var goalNames = goals.ToDictionary(goal => goal.Id, goal => goal.Name);

            Heading = $"Today, {today.ToString("dddd d MMMM", CultureInfo.CurrentCulture)}";
            Items.Clear();
            foreach (var commitment in commitments.OrderBy(commitment => commitment.CreatedAt))
            {
                Items.Add(TodayCommitmentItem.From(commitment, goalNames));
            }

            HasItems = Items.Count > 0;
            CanAddMore = CheckInSchedule.CanAddCommitment(Items.Count);
            if (!CanAddMore)
            {
                IsAdding = false;
            }

            if (Items.Count == 0 && string.IsNullOrEmpty(StatusText))
            {
                StatusText = "No commitment yet. What's the one thing today?";
            }
        }
        catch (Exception ex)
        {
            StatusText = $"Couldn't load today's commitments: {ex.Message}";
        }
    }

    [RelayCommand(CanExecute = nameof(CanBeginAdd))]
    private void BeginAdd()
    {
        IsAdding = true;
    }

    [RelayCommand]
    private void CancelAdd()
    {
        IsAdding = false;
        NewCommitmentText = string.Empty;
    }

    [RelayCommand(CanExecute = nameof(CanSubmitCommitment))]
    private async Task CommitAsync()
    {
        var text = NewCommitmentText.Trim();
        try
        {
            var today = LocalDay.Today(_clock);
            var existing = await _commitments.GetForDateAsync(today);
            if (!CheckInSchedule.CanAddCommitment(existing.Count))
            {
                IsAdding = false;
                StatusText = $"Up to {CheckInSchedule.MaxCommitmentsPerDay} commitments a day.";
                await LoadAsync();
                return;
            }

            var settings = await _settingsRepository.GetAsync() ?? new UserSettings();
            var dueAt = CheckInSchedule.ScheduledAt(settings, CheckInKind.Evening, today, _clock.LocalTimeZone);

            using var scope = _scopeFactory.CreateScope();
            var service = scope.ServiceProvider.GetRequiredService<ICommitmentService>();
            await service.CreateAsync(text, today, dueAt, CommitmentSource.Manual);

            NewCommitmentText = string.Empty;
            IsAdding = false;
            StatusText = $"Committed. Zoe will ask how it went at {settings.EveningCheckInTime:HH:mm}.";
            await LoadAsync();
            CommitmentsChanged?.Invoke();
        }
        catch (ArgumentException ex)
        {
            StatusText = ex.Message;
        }
    }

    [RelayCommand]
    private async Task LinkGoalAsync(TodayCommitmentItem? item)
    {
        if (item is null || !item.CanLink)
        {
            return;
        }

        try
        {
            var commitment = await _commitments.GetByIdAsync(item.Id);
            if (commitment is null || commitment.Status != CommitmentStatus.Open)
            {
                await LoadAsync();
                return;
            }

            var goals = await _goals.GetAllAsync();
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

            StatusText = result.ClearGoal
                ? "Unlinked commitment from goal."
                : "Linked commitment to goal.";
            await LoadAsync();
            CommitmentsChanged?.Invoke();
        }
        catch (Exception ex)
        {
            StatusText = ex.Message;
            _linkDialogService.ShowError(ex.Message);
        }
    }

    private bool CanBeginAdd() => CanAddMore;

    private bool CanSubmitCommitment() => CanAddMore && !string.IsNullOrWhiteSpace(NewCommitmentText);
}

public sealed record TodayCommitmentItem(
    Guid Id,
    string Status,
    string Text,
    string GoalSummary,
    bool HasGoalSummary,
    string IfThenSummary,
    bool HasIfThenSummary,
    bool CanLink)
{
    public static TodayCommitmentItem From(Commitment commitment, IReadOnlyDictionary<Guid, string> goalNames)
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

        var goalSummary = string.Empty;
        if (commitment.GoalId is { } goalId)
        {
            var goalName = goalNames.GetValueOrDefault(goalId, "Linked goal");
            goalSummary = commitment.TargetMinutes is { } targetMinutes
                ? $"{goalName} · target {CommitmentEvidenceService.FormatDuration(TimeSpan.FromMinutes(targetMinutes))}"
                : goalName;
        }

        var ifThenSummary = string.IsNullOrWhiteSpace(commitment.IfThenPlan)
            ? string.Empty
            : $"If-then: {commitment.IfThenPlan.Trim()}";

        return new TodayCommitmentItem(
            commitment.Id,
            status,
            commitment.Text,
            goalSummary,
            !string.IsNullOrEmpty(goalSummary),
            ifThenSummary,
            !string.IsNullOrEmpty(ifThenSummary),
            commitment.Status == CommitmentStatus.Open);
    }
}
