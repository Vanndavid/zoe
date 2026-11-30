using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Zoe.Application.Interfaces;
using Zoe.Application.Services;
using Zoe.Application.Services.Reflections;
using Zoe.Application.Services.Reviews;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.UI.Services;

namespace Zoe.UI.ViewModels;

public partial class FlaggedGoalItemViewModel : ObservableObject
{
    public FlaggedGoalItemViewModel(
        Guid goalId,
        string goalName,
        string reason,
        double? weeklyHoursTarget,
        GoalHorizon horizon)
    {
        GoalId = goalId;
        GoalName = goalName;
        Reason = reason;
        WeeklyHoursTarget = weeklyHoursTarget;
        Horizon = horizon;
    }

    public Guid GoalId { get; }

    public string GoalName { get; }

    public string Reason { get; }

    public double? WeeklyHoursTarget { get; set; }

    public GoalHorizon Horizon { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPending))]
    private bool _isResolved;

    public bool IsPending => !IsResolved;

    [ObservableProperty]
    private string _resolutionNote = string.Empty;
}

public partial class ReflectionQuestionItemViewModel : ObservableObject
{
    public ReflectionQuestionItemViewModel(string question)
    {
        Question = question;
    }

    public string Question { get; }

    [ObservableProperty]
    private string _answer = string.Empty;
}

public partial class ProposedCommitmentItemViewModel : ObservableObject
{
    public ProposedCommitmentItemViewModel(string text, Guid? goalId, string? goalName)
    {
        Text = text;
        GoalId = goalId;
        GoalName = goalName;
    }

    public string Text { get; }

    public Guid? GoalId { get; }

    public string? GoalName { get; }

    public bool HasGoal => !string.IsNullOrWhiteSpace(GoalName);

    [ObservableProperty]
    private bool _isSelected = true;
}

public partial class ReflectionWindowViewModel : ObservableObject
{
    private readonly ReflectionSession _session;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IGoalRepository _goalRepository;
    private readonly IConfirmationDialogService? _confirmationDialogService;
    private readonly IGoalStruggleDialogService? _goalStruggleDialogService;
    private readonly ILogger<ReflectionWindowViewModel> _logger;

    public ReflectionWindowViewModel(
        ReflectionSession session,
        IServiceScopeFactory scopeFactory,
        IGoalRepository goalRepository,
        ILogger<ReflectionWindowViewModel> logger,
        IConfirmationDialogService? confirmationDialogService = null,
        IGoalStruggleDialogService? goalStruggleDialogService = null,
        IReadOnlyList<Goal>? goals = null)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _goalRepository = goalRepository ?? throw new ArgumentNullException(nameof(goalRepository));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _confirmationDialogService = confirmationDialogService;
        _goalStruggleDialogService = goalStruggleDialogService;

        var isWeekly = session.Kind == ReflectionKind.Weekly;
        var isPeriod = session.Kind is ReflectionKind.Monthly or ReflectionKind.Quarterly;
        var isReview = isWeekly || isPeriod;
        WindowTitle = string.IsNullOrWhiteSpace(session.Title) ? "Reflection" : session.Title;
        DateSubtitle = session.Kind switch
        {
            ReflectionKind.Weekly =>
                $"Week of {session.LocalDate.ToString("MMM d", CultureInfo.CurrentCulture)} – {session.LocalDate.AddDays(6).ToString("MMM d, yyyy", CultureInfo.CurrentCulture)}",
            ReflectionKind.Monthly =>
                PeriodReviewPrompts.GetPeriodLabel(PeriodKind.Monthly, session.LocalDate),
            ReflectionKind.Quarterly =>
                PeriodReviewPrompts.GetPeriodLabel(PeriodKind.Quarterly, session.LocalDate),
            _ => session.LocalDate.ToString("dddd, MMM d, yyyy", CultureInfo.CurrentCulture)
        };
        DraftText = session.Draft.Draft;
        IsFallbackDraft = session.Draft.IsFallback;
        FallbackNotice = session.Kind switch
        {
            ReflectionKind.Weekly => "Offline summary built from this week's facts.",
            ReflectionKind.Monthly => "Offline summary built from this month's facts.",
            ReflectionKind.Quarterly => "Offline summary built from this quarter's facts.",
            _ => "Offline draft built from today's facts."
        };
        DismissButtonText = isReview ? "Later" : "Not tonight";
        CommitmentStepHeading = session.Kind switch
        {
            ReflectionKind.Weekly => "Commit to this change for next week?",
            ReflectionKind.Monthly => "Commit to this change for next month?",
            ReflectionKind.Quarterly => "Commit to this change for next quarter?",
            _ => "Commit to these for tomorrow?"
        };
        ProposedDateSubtitle = isReview
            ? $"Starting {session.ProposedDate.ToString("ddd, MMM d", CultureInfo.CurrentCulture)}"
            : $"For {session.ProposedDate.ToString("ddd, MMM d", CultureInfo.CurrentCulture)}";

        var goalsById = (goals ?? []).ToDictionary(goal => goal.Id);
        foreach (var struggle in session.FlaggedGoals)
        {
            goalsById.TryGetValue(struggle.GoalId, out var goal);
            FlaggedGoals.Add(new FlaggedGoalItemViewModel(
                struggle.GoalId,
                goal?.Name ?? struggle.GoalId.ToString(),
                struggle.Reason,
                goal?.WeeklyHoursTarget,
                goal?.Horizon ?? GoalHorizon.Quarter));
        }

        foreach (var question in session.Draft.Questions)
        {
            if (!string.IsNullOrWhiteSpace(question))
            {
                Questions.Add(new ReflectionQuestionItemViewModel(question));
            }
        }
    }

    public string WindowTitle { get; }

    public string DateSubtitle { get; }

    public string DraftText { get; }

    public bool IsFallbackDraft { get; }

    public string FallbackNotice { get; }

    public string DismissButtonText { get; }

    public string CommitmentStepHeading { get; }

    public string ProposedDateSubtitle { get; }

    public ObservableCollection<FlaggedGoalItemViewModel> FlaggedGoals { get; } = [];

    public bool HasFlaggedGoals => FlaggedGoals.Count > 0;

    public ObservableCollection<ReflectionQuestionItemViewModel> Questions { get; } = [];

    public ObservableCollection<ProposedCommitmentItemViewModel> ProposedCommitments { get; } = [];

    public event EventHandler? CloseRequested;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsReflectionStep))]
    [NotifyPropertyChangedFor(nameof(IsCommitmentStep))]
    private bool _showCommitmentStep;

    public bool IsReflectionStep => !ShowCommitmentStep;

    public bool IsCommitmentStep => ShowCommitmentStep;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotBusy))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCommitmentsCommand))]
    [NotifyCanExecuteChangedFor(nameof(SkipCommitmentsCommand))]
    [NotifyCanExecuteChangedFor(nameof(CloseCommand))]
    [NotifyCanExecuteChangedFor(nameof(KeepFlaggedGoalCommand))]
    [NotifyCanExecuteChangedFor(nameof(ShrinkTargetFlaggedGoalCommand))]
    [NotifyCanExecuteChangedFor(nameof(ChangeHorizonFlaggedGoalCommand))]
    [NotifyCanExecuteChangedFor(nameof(ArchiveFlaggedGoalCommand))]
    private bool _isBusy;

    public bool IsNotBusy => !IsBusy;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBusyStatus))]
    private string _busyStatus = string.Empty;

    public bool HasBusyStatus => !string.IsNullOrEmpty(BusyStatus);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasErrorMessage))]
    private string _errorMessage = string.Empty;

    public bool HasErrorMessage => !string.IsNullOrEmpty(ErrorMessage);

    private bool CanSave() => IsNotBusy;

    private bool CanConfirmCommitments() =>
        IsNotBusy && ProposedCommitments.Any(item => item.IsSelected);

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync()
    {
        var pairs = Questions
            .Select(item => (item.Question, item.Answer?.Trim() ?? string.Empty))
            .Where(pair => pair.Item2.Length > 0)
            .ToList();

        if (pairs.Count == 0)
        {
            ErrorMessage = "Write an answer to at least one question before saving.";
            return;
        }

        if (pairs.Any(pair => pair.Item2.Length > ReflectionService.MaxTextLength))
        {
            ErrorMessage = $"Each answer must be {ReflectionService.MaxTextLength} characters or fewer.";
            return;
        }

        IsBusy = true;
        ErrorMessage = string.Empty;
        BusyStatus = _session.Kind == ReflectionKind.Weekly
            ? "Saving weekly review..."
            : _session.ProposeCommitments is not null
                ? "Saving reflection and checking for tomorrow's commitments..."
                : "Saving reflection...";

        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var workflow = scope.ServiceProvider.GetRequiredService<ReflectionSessionWorkflow>();
            var result = await workflow.SaveAnswersAsync(_session, pairs);

            if (result.ProposedCommitments.Count == 0)
            {
                CloseRequested?.Invoke(this, EventArgs.Empty);
                return;
            }

            var goals = await _goalRepository.GetAllAsync();
            var goalNamesById = goals.ToDictionary(goal => goal.Id, goal => goal.Name);

            ClearProposedCommitments();
            foreach (var proposal in result.ProposedCommitments)
            {
                var goalName = proposal.GoalId is { } goalId && goalNamesById.TryGetValue(goalId, out var name)
                    ? name
                    : null;

                var item = new ProposedCommitmentItemViewModel(proposal.Text, proposal.GoalId, goalName);
                item.PropertyChanged += OnProposedCommitmentChanged;
                ProposedCommitments.Add(item);
            }

            ShowCommitmentStep = true;
            ConfirmCommitmentsCommand.NotifyCanExecuteChanged();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to save reflection for {Date}", _session.LocalDate);
            ErrorMessage = "Couldn't save your reflection. Please try again.";
        }
        finally
        {
            IsBusy = false;
            BusyStatus = string.Empty;
        }
    }

    [RelayCommand(CanExecute = nameof(CanConfirmCommitments))]
    private async Task ConfirmCommitmentsAsync()
    {
        var selected = ProposedCommitments
            .Where(item => item.IsSelected)
            .Select(item => new ProposedCommitment(item.Text, item.GoalId))
            .ToList();

        if (selected.Count == 0)
        {
            CloseRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        IsBusy = true;
        ErrorMessage = string.Empty;
        BusyStatus = "Adding commitments...";

        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var workflow = scope.ServiceProvider.GetRequiredService<ReflectionSessionWorkflow>();
            await workflow.CreateConfirmedCommitmentsAsync(_session, selected);
            CloseRequested?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to create confirmed commitments for {Date}", _session.ProposedDate);
            ErrorMessage = "Couldn't add the selected commitments. Please try again.";
        }
        finally
        {
            IsBusy = false;
            BusyStatus = string.Empty;
        }
    }

    [RelayCommand(CanExecute = nameof(IsNotBusy))]
    private async Task KeepFlaggedGoalAsync(FlaggedGoalItemViewModel? item)
    {
        if (item is null || item.IsResolved)
        {
            return;
        }

        if (_confirmationDialogService is not null
            && !_confirmationDialogService.Confirm(
                "Keep goal",
                $"Keep \"{item.GoalName}\" as is and skip rethinking prompts for 3 weeks?"))
        {
            return;
        }

        await ExecuteGoalStruggleActionAsync(
            item,
            "Recording choice...",
            async actions =>
            {
                await actions.DismissAsync(item.GoalId);
                item.IsResolved = true;
                item.ResolutionNote = "Kept — won't raise again for 3 weeks.";
            });
    }

    [RelayCommand(CanExecute = nameof(IsNotBusy))]
    private async Task ShrinkTargetFlaggedGoalAsync(FlaggedGoalItemViewModel? item)
    {
        if (item is null || item.IsResolved || _goalStruggleDialogService is null)
        {
            return;
        }

        var newTarget = _goalStruggleDialogService.PromptShrinkTarget(item.GoalName, item.WeeklyHoursTarget);
        if (newTarget is null)
        {
            return;
        }

        var targetText = newTarget.Value.ToString("0.#", CultureInfo.CurrentCulture);
        if (_confirmationDialogService is not null
            && !_confirmationDialogService.Confirm(
                "Shrink target",
                $"Change \"{item.GoalName}\" weekly hours target to {targetText}h?"))
        {
            return;
        }

        await ExecuteGoalStruggleActionAsync(
            item,
            "Updating goal target...",
            async actions =>
            {
                await actions.ShrinkTargetAsync(item.GoalId, newTarget.Value);
                item.WeeklyHoursTarget = newTarget.Value;
                item.IsResolved = true;
                item.ResolutionNote = $"Target updated to {targetText}h/week.";
            });
    }

    [RelayCommand(CanExecute = nameof(IsNotBusy))]
    private async Task ChangeHorizonFlaggedGoalAsync(FlaggedGoalItemViewModel? item)
    {
        if (item is null || item.IsResolved || _goalStruggleDialogService is null)
        {
            return;
        }

        var newHorizon = _goalStruggleDialogService.PromptChangeHorizon(item.GoalName, item.Horizon);
        if (newHorizon is null)
        {
            return;
        }

        if (_confirmationDialogService is not null
            && !_confirmationDialogService.Confirm(
                "Change horizon",
                $"Change \"{item.GoalName}\" horizon to {newHorizon.Value}?"))
        {
            return;
        }

        await ExecuteGoalStruggleActionAsync(
            item,
            "Updating goal horizon...",
            async actions =>
            {
                await actions.ChangeHorizonAsync(item.GoalId, newHorizon.Value);
                item.Horizon = newHorizon.Value;
                item.IsResolved = true;
                item.ResolutionNote = $"Horizon changed to {newHorizon.Value}.";
            });
    }

    [RelayCommand(CanExecute = nameof(IsNotBusy))]
    private async Task ArchiveFlaggedGoalAsync(FlaggedGoalItemViewModel? item)
    {
        if (item is null || item.IsResolved)
        {
            return;
        }

        if (_confirmationDialogService is not null
            && !_confirmationDialogService.Confirm(
                "Archive goal",
                $"Archive \"{item.GoalName}\"? It will no longer appear as an active goal."))
        {
            return;
        }

        await ExecuteGoalStruggleActionAsync(
            item,
            "Archiving goal...",
            async actions =>
            {
                await actions.ArchiveAsync(item.GoalId);
                item.IsResolved = true;
                item.ResolutionNote = "Archived.";
            });
    }

    private async Task ExecuteGoalStruggleActionAsync(
        FlaggedGoalItemViewModel item,
        string busyStatus,
        Func<GoalStruggleActionService, Task> work)
    {
        IsBusy = true;
        ErrorMessage = string.Empty;
        BusyStatus = busyStatus;

        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var actions = scope.ServiceProvider.GetRequiredService<GoalStruggleActionService>();
            await work(actions);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to update flagged goal {GoalId}", item.GoalId);
            ErrorMessage = "Couldn't apply the change to that goal. Please try again.";
        }
        finally
        {
            IsBusy = false;
            BusyStatus = string.Empty;
        }
    }

    [RelayCommand(CanExecute = nameof(IsNotBusy))]
    private void SkipCommitments() => CloseRequested?.Invoke(this, EventArgs.Empty);

    [RelayCommand(CanExecute = nameof(IsNotBusy))]
    private void Close() => CloseRequested?.Invoke(this, EventArgs.Empty);

    public void Cleanup() => ClearProposedCommitments();

    private void ClearProposedCommitments()
    {
        foreach (var item in ProposedCommitments)
        {
            item.PropertyChanged -= OnProposedCommitmentChanged;
        }

        ProposedCommitments.Clear();
    }

    private void OnProposedCommitmentChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ProposedCommitmentItemViewModel.IsSelected))
        {
            ConfirmCommitmentsCommand.NotifyCanExecuteChanged();
        }
    }
}
