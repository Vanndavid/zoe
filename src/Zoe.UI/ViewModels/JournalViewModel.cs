using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Zoe.Application.Interfaces;
using Zoe.Application.Services;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.UI.Services;

namespace Zoe.UI.ViewModels;

/// <summary>
/// The Journal tab: browsable day list (newest first) with search on the left,
/// and the selected day's commitments and reflections (editable and deletable) on the right.
/// </summary>
public sealed partial class JournalViewModel : ObservableObject
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ICommitmentRepository _commitments;
    private readonly IConfirmationDialogService _confirmationDialog;
    private readonly TimeProvider _clock;
    private int _listLoadVersion;
    private int _dayLoadVersion;
    private bool _suppressSelectionLoad;
    private bool _suppressSearchReset;

    public JournalViewModel(
        IServiceScopeFactory scopeFactory,
        ICommitmentRepository commitments,
        IConfirmationDialogService confirmationDialog,
        TimeProvider clock)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _commitments = commitments ?? throw new ArgumentNullException(nameof(commitments));
        _confirmationDialog = confirmationDialog ?? throw new ArgumentNullException(nameof(confirmationDialog));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
    }

    public ObservableCollection<JournalDayListItemViewModel> Days { get; } = [];

    public ObservableCollection<JournalCommitmentItemViewModel> Commitments { get; } = [];

    public ObservableCollection<JournalReflectionItemViewModel> Reflections { get; } = [];

    [ObservableProperty]
    private bool _isActive;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSearchText))]
    private string _searchText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSearchSummary))]
    private bool _isSearchActive;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSearchSummary))]
    private string _searchSummaryText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedDay))]
    [NotifyPropertyChangedFor(nameof(HasNoSelectedDay))]
    [NotifyPropertyChangedFor(nameof(HasNoCommitments))]
    [NotifyPropertyChangedFor(nameof(HasNoReflections))]
    private JournalDayListItemViewModel? _selectedDayItem;

    [ObservableProperty]
    private string _selectedDateHeading = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoCommitments))]
    private bool _hasCommitments;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoReflections))]
    private bool _hasReflections;

    [ObservableProperty]
    private bool _hasNoDays = true;

    [ObservableProperty]
    private string _emptyDaysMessage = "No journal entries yet.";

    [ObservableProperty]
    private string _statusText = string.Empty;

    public bool HasSearchText => !string.IsNullOrEmpty(SearchText);

    public bool HasSearchSummary => IsSearchActive && !string.IsNullOrEmpty(SearchSummaryText);

    public bool HasSelectedDay => SelectedDayItem is not null;

    public bool HasNoSelectedDay => SelectedDayItem is null;

    public bool HasNoCommitments => HasSelectedDay && !HasCommitments;

    public bool HasNoReflections => HasSelectedDay && !HasReflections;

    partial void OnIsActiveChanged(bool value)
    {
        if (value && !Reflections.Any(reflection => reflection.IsEditing))
        {
            _ = LoadAsync();
        }
    }

    partial void OnSearchTextChanged(string value)
    {
        if (_suppressSearchReset)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(value) && IsSearchActive)
        {
            _ = ClearSearchAsync();
        }
    }

    partial void OnSelectedDayItemChanged(JournalDayListItemViewModel? value)
    {
        if (_suppressSelectionLoad)
        {
            return;
        }

        if (value is null)
        {
            ClearSelectedDay();
            return;
        }

        _ = LoadDayAsync(value.Date);
    }

    public Task LoadAsync() => LoadAsync(selectDate: null);

    [RelayCommand]
    private Task RefreshAsync() => LoadAsync(selectDate: SelectedDayItem?.Date);

    [RelayCommand]
    private async Task SearchAsync()
    {
        var query = SearchText?.Trim() ?? string.Empty;
        if (query.Length == 0)
        {
            await ClearSearchAsync();
            return;
        }

        IsSearchActive = true;
        await LoadSearchResultsAsync(query, selectDate: SelectedDayItem?.Date);
    }

    [RelayCommand]
    private async Task ClearSearchAsync()
    {
        _suppressSearchReset = true;
        try
        {
            SearchText = string.Empty;
        }
        finally
        {
            _suppressSearchReset = false;
        }

        IsSearchActive = false;
        SearchSummaryText = string.Empty;
        await LoadAllDaysAsync(selectDate: SelectedDayItem?.Date);
    }

    [RelayCommand]
    private async Task NavigateToDateAsync(DateOnly? targetDate)
    {
        if (!targetDate.HasValue)
        {
            return;
        }

        var existing = Days.FirstOrDefault(day => day.Date == targetDate.Value);
        if (existing is not null)
        {
            SelectedDayItem = existing;
            return;
        }

        if (IsSearchActive)
        {
            _suppressSearchReset = true;
            try
            {
                SearchText = string.Empty;
            }
            finally
            {
                _suppressSearchReset = false;
            }

            IsSearchActive = false;
            SearchSummaryText = string.Empty;
        }

        await LoadAllDaysAsync(selectDate: targetDate.Value);
    }

    [RelayCommand]
    private void BeginEditReflection(JournalReflectionItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        item.EditText = item.Text;
        item.ErrorMessage = string.Empty;
        item.IsEditing = true;
    }

    [RelayCommand]
    private void CancelEditReflection(JournalReflectionItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        item.EditText = item.Text;
        item.ErrorMessage = string.Empty;
        item.IsEditing = false;
    }

    [RelayCommand]
    private async Task SaveEditReflectionAsync(JournalReflectionItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        var trimmed = item.EditText?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            item.ErrorMessage = "Reflection text cannot be empty.";
            return;
        }

        if (trimmed.Length > ReflectionService.MaxTextLength)
        {
            item.ErrorMessage = $"Reflection text must be {ReflectionService.MaxTextLength} characters or fewer.";
            return;
        }

        item.ErrorMessage = string.Empty;

        try
        {
            using (var scope = _scopeFactory.CreateScope())
            {
                var reflectionService = scope.ServiceProvider.GetRequiredService<IReflectionService>();
                await reflectionService.EditAsync(item.Id, trimmed);
            }

            item.IsEditing = false;
            await LoadAsync(selectDate: item.LocalDate);
            StatusText = "Reflection updated.";
        }
        catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException or InvalidOperationException)
        {
            item.ErrorMessage = ex.Message;
            StatusText = ex.Message;
        }
    }

    [RelayCommand]
    private async Task DeleteReflectionAsync(JournalReflectionItemViewModel? item)
    {
        if (item is null)
        {
            return;
        }

        if (!_confirmationDialog.Confirm(
                "Delete reflection",
                "Delete this reflection? This cannot be undone."))
        {
            return;
        }

        try
        {
            using (var scope = _scopeFactory.CreateScope())
            {
                var reflectionService = scope.ServiceProvider.GetRequiredService<IReflectionService>();
                await reflectionService.DeleteAsync(item.Id);
            }

            await LoadAsync(selectDate: item.LocalDate);
            StatusText = "Reflection deleted.";
        }
        catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException or InvalidOperationException)
        {
            StatusText = ex.Message;
        }
    }

    private Task LoadAsync(DateOnly? selectDate)
    {
        var query = SearchText?.Trim() ?? string.Empty;
        if (IsSearchActive && query.Length > 0)
        {
            return LoadSearchResultsAsync(query, selectDate);
        }

        return LoadAllDaysAsync(selectDate);
    }

    private async Task LoadAllDaysAsync(DateOnly? selectDate)
    {
        var version = ++_listLoadVersion;
        var targetDate = selectDate ?? SelectedDayItem?.Date;

        try
        {
            IReadOnlyList<DateOnly> dates;
            using (var scope = _scopeFactory.CreateScope())
            {
                var journal = scope.ServiceProvider.GetRequiredService<IJournalService>();
                dates = await journal.GetDaysWithEntriesAsync(DateOnly.MinValue, DateOnly.MaxValue);
            }

            if (version != _listLoadVersion)
            {
                return;
            }

            var items = dates
                .Select(date => JournalDayListItemViewModel.FromDate(date))
                .ToList();

            EmptyDaysMessage = "No journal entries yet.";
            await ApplyDayListAsync(items, targetDate);

            if (items.Count > 0 && StatusText.StartsWith("Couldn't load", StringComparison.Ordinal))
            {
                StatusText = string.Empty;
            }
        }
        catch (Exception ex)
        {
            if (version == _listLoadVersion)
            {
                StatusText = $"Couldn't load journal entries: {ex.Message}";
            }
        }
    }

    private async Task LoadSearchResultsAsync(string query, DateOnly? selectDate)
    {
        var version = ++_listLoadVersion;
        var targetDate = selectDate ?? SelectedDayItem?.Date;

        try
        {
            IReadOnlyList<JournalDay> results;
            using (var scope = _scopeFactory.CreateScope())
            {
                var journal = scope.ServiceProvider.GetRequiredService<IJournalService>();
                results = await journal.SearchAsync(query);
            }

            if (version != _listLoadVersion)
            {
                return;
            }

            var items = results
                .Select(JournalDayListItemViewModel.FromSearchMatch)
                .ToList();

            SearchSummaryText = items.Count switch
            {
                0 => $"No matching days for \"{query}\".",
                1 => $"1 matching day for \"{query}\".",
                _ => $"{items.Count} matching days for \"{query}\"."
            };
            EmptyDaysMessage = $"No matching entries for \"{query}\".";

            await ApplyDayListAsync(items, targetDate);
        }
        catch (Exception ex)
        {
            if (version == _listLoadVersion)
            {
                StatusText = $"Couldn't search journal: {ex.Message}";
            }
        }
    }

    private async Task ApplyDayListAsync(
        IReadOnlyList<JournalDayListItemViewModel> items,
        DateOnly? targetDate)
    {
        _suppressSelectionLoad = true;
        JournalDayListItemViewModel? nextSelection;
        try
        {
            Days.Clear();
            foreach (var item in items)
            {
                Days.Add(item);
            }

            HasNoDays = Days.Count == 0;
            nextSelection = targetDate.HasValue
                ? Days.FirstOrDefault(day => day.Date == targetDate.Value) ?? Days.FirstOrDefault()
                : Days.FirstOrDefault();

            SelectedDayItem = nextSelection;
        }
        finally
        {
            _suppressSelectionLoad = false;
        }

        if (nextSelection is null)
        {
            ClearSelectedDay();
        }
        else
        {
            await LoadDayAsync(nextSelection.Date);
        }
    }

    private async Task LoadDayAsync(DateOnly date)
    {
        var version = ++_dayLoadVersion;

        try
        {
            JournalDay day;
            using (var scope = _scopeFactory.CreateScope())
            {
                var journal = scope.ServiceProvider.GetRequiredService<IJournalService>();
                day = await journal.GetDayAsync(date);
            }

            var commitmentItems = new List<JournalCommitmentItemViewModel>(day.Commitments.Count);
            foreach (var commitment in day.Commitments)
            {
                DateOnly? movedToDate = null;
                if (commitment.RenegotiatedToId is { } successorId)
                {
                    var successor = await _commitments.GetByIdAsync(successorId);
                    movedToDate = successor?.LocalDate;
                }

                commitmentItems.Add(JournalCommitmentItemViewModel.From(commitment, movedToDate));
            }

            if (version != _dayLoadVersion)
            {
                return;
            }

            SelectedDateHeading = date.ToString("dddd, MMMM d, yyyy", CultureInfo.CurrentCulture);

            Commitments.Clear();
            foreach (var item in commitmentItems)
            {
                Commitments.Add(item);
            }

            HasCommitments = Commitments.Count > 0;

            Reflections.Clear();
            foreach (var reflection in day.Reflections)
            {
                Reflections.Add(JournalReflectionItemViewModel.From(reflection, _clock.LocalTimeZone));
            }

            HasReflections = Reflections.Count > 0;
        }
        catch (Exception ex)
        {
            if (version == _dayLoadVersion)
            {
                StatusText = $"Couldn't load day {date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}: {ex.Message}";
            }
        }
    }

    private void ClearSelectedDay()
    {
        _dayLoadVersion++;
        SelectedDateHeading = string.Empty;
        Commitments.Clear();
        Reflections.Clear();
        HasCommitments = false;
        HasReflections = false;
    }
}

public sealed class JournalDayListItemViewModel
{
    public JournalDayListItemViewModel(DateOnly date, string dateText, string subtitle, string matchSummary)
    {
        Date = date;
        DateText = dateText;
        Subtitle = subtitle;
        MatchSummary = matchSummary;
    }

    public DateOnly Date { get; }

    public string DateText { get; }

    public string Subtitle { get; }

    public string MatchSummary { get; }

    public bool HasMatchSummary => !string.IsNullOrEmpty(MatchSummary);

    public static JournalDayListItemViewModel FromDate(DateOnly date) =>
        new(
            date,
            date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            date.ToString("dddd, MMM d", CultureInfo.CurrentCulture),
            string.Empty);

    public static JournalDayListItemViewModel FromSearchMatch(JournalDay match)
    {
        var parts = new List<string>(2);
        if (match.Commitments.Count > 0)
        {
            parts.Add(match.Commitments.Count == 1 ? "1 commitment" : $"{match.Commitments.Count} commitments");
        }

        if (match.Reflections.Count > 0)
        {
            parts.Add(match.Reflections.Count == 1 ? "1 reflection" : $"{match.Reflections.Count} reflections");
        }

        return new JournalDayListItemViewModel(
            match.Date,
            match.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            match.Date.ToString("dddd, MMM d", CultureInfo.CurrentCulture),
            string.Join(" · ", parts));
    }
}

public sealed class JournalCommitmentItemViewModel
{
    public JournalCommitmentItemViewModel(
        Guid id,
        string text,
        CommitmentStatus status,
        string statusLabel,
        string reason,
        DateOnly? movedToDate,
        string movedToText)
    {
        Id = id;
        Text = text;
        Status = status;
        StatusLabel = statusLabel;
        Reason = reason;
        MovedToDate = movedToDate;
        MovedToText = movedToText;
    }

    public Guid Id { get; }

    public string Text { get; }

    public CommitmentStatus Status { get; }

    public string StatusLabel { get; }

    public string Reason { get; }

    public bool HasReason => !string.IsNullOrWhiteSpace(Reason);

    public DateOnly? MovedToDate { get; }

    public string MovedToText { get; }

    public bool HasMovedTo => MovedToDate.HasValue && !string.IsNullOrEmpty(MovedToText);

    public static JournalCommitmentItemViewModel From(Commitment commitment, DateOnly? movedToDate)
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

        return new JournalCommitmentItemViewModel(
            commitment.Id,
            commitment.Text,
            commitment.Status,
            statusLabel,
            commitment.OutcomeReason ?? string.Empty,
            movedToDate,
            movedToText);
    }
}

public sealed partial class JournalReflectionItemViewModel : ObservableObject
{
    public JournalReflectionItemViewModel(
        Guid id,
        DateOnly localDate,
        ReflectionKind kind,
        string kindLabel,
        string timeText,
        string prompt,
        string text,
        string draft)
    {
        Id = id;
        LocalDate = localDate;
        Kind = kind;
        KindLabel = kindLabel;
        TimeText = timeText;
        Prompt = prompt;
        Text = text;
        Draft = draft;
        _editText = text;
    }

    public Guid Id { get; }

    public DateOnly LocalDate { get; }

    public ReflectionKind Kind { get; }

    public string KindLabel { get; }

    public string TimeText { get; }

    public string Prompt { get; }

    public bool HasPrompt => !string.IsNullOrWhiteSpace(Prompt);

    public string Text { get; }

    public string Draft { get; }

    public bool HasDraft => !string.IsNullOrWhiteSpace(Draft);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotEditing))]
    private bool _isEditing;

    public bool IsNotEditing => !IsEditing;

    [ObservableProperty]
    private string _editText;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasErrorMessage))]
    private string _errorMessage = string.Empty;

    public bool HasErrorMessage => !string.IsNullOrEmpty(ErrorMessage);

    public static JournalReflectionItemViewModel From(Reflection reflection, TimeZoneInfo localTimeZone)
    {
        var kindLabel = reflection.Kind switch
        {
            ReflectionKind.OneLine => "One-line",
            ReflectionKind.Evening => "Evening",
            ReflectionKind.Weekly => "Weekly",
            ReflectionKind.Monthly => "Monthly",
            ReflectionKind.Quarterly => "Quarterly",
            ReflectionKind.Free => "Note",
            _ => reflection.Kind.ToString()
        };

        var localCreated = TimeZoneInfo.ConvertTime(reflection.CreatedAt, localTimeZone);
        var timeText = localCreated.ToString("HH:mm", CultureInfo.InvariantCulture);
        if (reflection.UpdatedAt > reflection.CreatedAt)
        {
            timeText += " · edited";
        }

        return new JournalReflectionItemViewModel(
            reflection.Id,
            reflection.LocalDate,
            reflection.Kind,
            kindLabel,
            timeText,
            reflection.Prompt ?? string.Empty,
            reflection.Text,
            reflection.Draft ?? string.Empty);
    }
}
