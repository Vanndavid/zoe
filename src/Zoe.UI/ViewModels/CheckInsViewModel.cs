using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Zoe.Application.Interfaces;
using Zoe.Application.Services.CheckIns;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.UI.ViewModels;

/// <summary>
/// The Check-ins tab: streak and kept-rate header, commitment history newest first,
/// "moved to" navigation links, and outcome corrections on resolved items.
/// </summary>
public sealed partial class CheckInsViewModel : ObservableObject
{
    private readonly ICommitmentRepository _commitments;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly TimeProvider _clock;
    private readonly DispatcherTimer _refreshTimer;
    private int _loadVersion;
    private bool _suppressSelectionSync;

    public CheckInsViewModel(
        ICommitmentRepository commitments,
        IServiceScopeFactory scopeFactory,
        TimeProvider clock)
    {
        _commitments = commitments ?? throw new ArgumentNullException(nameof(commitments));
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));

        OutcomeOptions =
        [
            new(CommitmentStatus.Kept, "Kept"),
            new(CommitmentStatus.Partial, "Partly"),
            new(CommitmentStatus.Missed, "Missed"),
            new(CommitmentStatus.NoAnswer, "No answer")
        ];
        _selectedOutcome = OutcomeOptions[0];

        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
        _refreshTimer.Tick += OnRefreshTimerTick;
    }

    public event Action? OutcomeChanged;

    public ObservableCollection<CheckInHistoryItemViewModel> Items { get; } = [];

    public IReadOnlyList<OutcomeOption> OutcomeOptions { get; }

    [ObservableProperty]
    private string _headerText = "Streak: 0 days · Kept (7 days): — · (30 days): —";

    [ObservableProperty]
    private bool _isActive;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ChangeOutcomeCommand))]
    [NotifyPropertyChangedFor(nameof(CanChangeOutcome))]
    private CheckInHistoryItemViewModel? _selectedItem;

    [ObservableProperty]
    private OutcomeOption _selectedOutcome;

    [ObservableProperty]
    private string _editReason = string.Empty;

    [ObservableProperty]
    private string _statusText = string.Empty;

    public bool CanChangeOutcome => SelectedItem?.CanChangeOutcome == true;

    partial void OnIsActiveChanged(bool value)
    {
        if (value)
        {
            if (!_refreshTimer.IsEnabled)
            {
                _refreshTimer.Start();
            }

            _ = LoadAsync();
        }
        else if (_refreshTimer.IsEnabled)
        {
            _refreshTimer.Stop();
        }
    }

    partial void OnSelectedItemChanged(CheckInHistoryItemViewModel? value)
    {
        if (_suppressSelectionSync)
        {
            return;
        }

        if (value is { CanChangeOutcome: true })
        {
            SelectedOutcome = OutcomeOptions.FirstOrDefault(option => option.Status == value.Status)
                ?? OutcomeOptions[0];
            EditReason = value.Reason;
        }
        else
        {
            EditReason = string.Empty;
        }
    }

    [RelayCommand]
    private Task RefreshAsync() => LoadAsync();

    [RelayCommand(CanExecute = nameof(CanChangeSelectedOutcome))]
    private async Task ChangeOutcomeAsync()
    {
        if (SelectedItem is not { CanChangeOutcome: true } item)
        {
            return;
        }

        try
        {
            using (var scope = _scopeFactory.CreateScope())
            {
                var commitmentService = scope.ServiceProvider.GetRequiredService<ICommitmentService>();
                await commitmentService.CorrectOutcomeAsync(
                    item.Id,
                    SelectedOutcome.Status,
                    EditReason);
            }

            await LoadAsync(selectId: item.Id, resyncEditor: true);
            StatusText = "Outcome updated.";
            OutcomeChanged?.Invoke();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            StatusText = ex.Message;
        }
    }

    [RelayCommand]
    private void JumpToCommitment(Guid? targetId)
    {
        if (!targetId.HasValue)
        {
            return;
        }

        var match = Items.FirstOrDefault(item => item.Id == targetId.Value);
        if (match is not null)
        {
            SelectedItem = match;
        }
    }

    public Task LoadAsync() => LoadAsync(selectId: null, resyncEditor: false);

    private async Task LoadAsync(Guid? selectId, bool resyncEditor)
    {
        var version = ++_loadVersion;
        var previousSelectedId = selectId ?? SelectedItem?.Id;

        try
        {
            var today = LocalDay.Today(_clock);

            StreakInfo streak;
            KeptRate kept7;
            KeptRate kept30;
            using (var scope = _scopeFactory.CreateScope())
            {
                var stats = scope.ServiceProvider.GetRequiredService<ICheckInStatsService>();
                streak = await stats.GetStreakAsync(today);
                kept7 = await stats.GetKeptRateAsync(today, 7);
                kept30 = await stats.GetKeptRateAsync(today, 30);
            }

            var commitments = await _commitments.GetRangeAsync(DateOnly.MinValue, DateOnly.MaxValue);

            if (version != _loadVersion)
            {
                return;
            }

            var byId = commitments.ToDictionary(commitment => commitment.Id);
            var ordered = commitments
                .OrderByDescending(commitment => commitment.LocalDate)
                .ThenByDescending(commitment => commitment.CreatedAt)
                .ToList();

            HeaderText = TrayStreakFormatter.FormatHeader(streak, kept7, kept30);

            _suppressSelectionSync = !resyncEditor;
            try
            {
                Items.Clear();
                foreach (var commitment in ordered)
                {
                    DateOnly? movedToDate = null;
                    if (commitment.RenegotiatedToId is { } successorId &&
                        byId.TryGetValue(successorId, out var successor))
                    {
                        movedToDate = successor.LocalDate;
                    }

                    Items.Add(CheckInHistoryItemViewModel.From(commitment, movedToDate));
                }

                SelectedItem = previousSelectedId.HasValue
                    ? Items.FirstOrDefault(item => item.Id == previousSelectedId.Value)
                    : null;
            }
            finally
            {
                _suppressSelectionSync = false;
            }

            if (resyncEditor)
            {
                OnSelectedItemChanged(SelectedItem);
            }

            if (Items.Count == 0)
            {
                StatusText = "No check-ins recorded yet.";
            }
            else if (StatusText == "No check-ins recorded yet.")
            {
                StatusText = string.Empty;
            }
        }
        catch (Exception ex)
        {
            if (version == _loadVersion)
            {
                StatusText = $"Couldn't load check-in history: {ex.Message}";
            }
        }
    }

    private bool CanChangeSelectedOutcome() => CanChangeOutcome;

    private async void OnRefreshTimerTick(object? sender, EventArgs e)
    {
        if (!IsActive)
        {
            _refreshTimer.Stop();
            return;
        }

        if (System.Windows.Application.Current?.MainWindow?.IsVisible == false)
        {
            return;
        }

        await LoadAsync();
    }
}

public sealed record OutcomeOption(CommitmentStatus Status, string Label);

public sealed class CheckInHistoryItemViewModel
{
    public CheckInHistoryItemViewModel(
        Guid id,
        DateOnly localDate,
        string text,
        CommitmentStatus status,
        string statusLabel,
        string reason,
        Guid? movedToId,
        string movedToText)
    {
        Id = id;
        LocalDate = localDate;
        DateText = localDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        Text = text;
        Status = status;
        StatusLabel = statusLabel;
        Reason = reason;
        MovedToId = movedToId;
        MovedToText = movedToText;
    }

    public Guid Id { get; }

    public DateOnly LocalDate { get; }

    public string DateText { get; }

    public string Text { get; }

    public CommitmentStatus Status { get; }

    public string StatusLabel { get; }

    public string Reason { get; }

    public Guid? MovedToId { get; }

    public string MovedToText { get; }

    public bool HasMovedTo => MovedToId.HasValue && !string.IsNullOrEmpty(MovedToText);

    public bool CanChangeOutcome =>
        Status is CommitmentStatus.Kept
            or CommitmentStatus.Partial
            or CommitmentStatus.Missed
            or CommitmentStatus.NoAnswer;

    public static CheckInHistoryItemViewModel From(Commitment commitment, DateOnly? movedToDate)
    {
        var statusLabel = commitment.Status switch
        {
            CommitmentStatus.Open => "Open",
            CommitmentStatus.Kept => "Kept",
            CommitmentStatus.Partial => "Partly",
            CommitmentStatus.Missed => "Missed",
            CommitmentStatus.Renegotiated => "Moved",
            CommitmentStatus.NoAnswer => "No answer",
            _ => commitment.Status.ToString()
        };

        var movedToText = movedToDate.HasValue
            ? $"moved to {movedToDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}"
            : string.Empty;

        return new CheckInHistoryItemViewModel(
            commitment.Id,
            commitment.LocalDate,
            commitment.Text,
            commitment.Status,
            statusLabel,
            commitment.OutcomeReason ?? string.Empty,
            commitment.RenegotiatedToId,
            movedToText);
    }
}
