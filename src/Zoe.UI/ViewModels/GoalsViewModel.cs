using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;
using Zoe.UI.Services;

namespace Zoe.UI.ViewModels;

public partial class GoalsViewModel : ObservableObject
{
    private readonly IGoalRepository _goalRepository;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IGoalDialogService _dialogService;
    private List<Goal> _allGoals = [];

    public GoalsViewModel(
        IGoalRepository goalRepository,
        IServiceScopeFactory scopeFactory,
        IGoalDialogService dialogService)
    {
        _goalRepository = goalRepository;
        _scopeFactory = scopeFactory;
        _dialogService = dialogService;
        Items = new ObservableCollection<GoalItemViewModel>();
    }

    public ObservableCollection<GoalItemViewModel> Items { get; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(EditGoalCommand))]
    [NotifyCanExecuteChangedFor(nameof(ArchiveGoalCommand))]
    [NotifyCanExecuteChangedFor(nameof(CompleteGoalCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeleteGoalCommand))]
    private GoalItemViewModel? _selectedGoal;

    [ObservableProperty]
    private bool _showArchived;

    [ObservableProperty]
    private string _statusText = string.Empty;

    partial void OnShowArchivedChanged(bool value) => ApplyFilter();

    public async Task LoadAsync()
    {
        var previousSelectedId = SelectedGoal?.Goal.Id;
        _allGoals = (await _goalRepository.GetAllAsync()).ToList();
        ApplyFilter(previousSelectedId);
    }

    [RelayCommand]
    private async Task AddGoalAsync()
    {
        var draft = _dialogService.ShowEditDialog(null);
        if (draft is null)
        {
            return;
        }

        try
        {
            using var scope = _scopeFactory.CreateScope();
            var goalService = scope.ServiceProvider.GetRequiredService<IGoalService>();
            var created = await goalService.CreateAsync(draft);

            await LoadAsync();
            SelectedGoal = Items.FirstOrDefault(item => item.Goal.Id == created.Id);
            StatusText = $"Goal \"{created.Name}\" added";
        }
        catch (Exception ex) when (ex is ArgumentException)
        {
            _dialogService.ShowError(ex.Message);
        }
    }

    [RelayCommand(CanExecute = nameof(CanModifySelectedGoal))]
    private async Task EditGoalAsync()
    {
        if (SelectedGoal is null)
        {
            return;
        }

        var updatedDraft = _dialogService.ShowEditDialog(SelectedGoal.Goal);
        if (updatedDraft is null)
        {
            return;
        }

        try
        {
            using var scope = _scopeFactory.CreateScope();
            var goalService = scope.ServiceProvider.GetRequiredService<IGoalService>();
            var updated = await goalService.UpdateAsync(updatedDraft);

            await LoadAsync();
            SelectedGoal = Items.FirstOrDefault(item => item.Goal.Id == updated.Id);
            StatusText = $"Goal \"{updated.Name}\" updated";
        }
        catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException)
        {
            _dialogService.ShowError(ex.Message);
        }
    }

    [RelayCommand(CanExecute = nameof(CanArchiveOrCompleteSelectedGoal))]
    private async Task ArchiveGoalAsync()
    {
        if (SelectedGoal is null)
        {
            return;
        }

        var goal = SelectedGoal.Goal;
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var goalService = scope.ServiceProvider.GetRequiredService<IGoalService>();
            await goalService.ArchiveAsync(goal.Id);

            await LoadAsync();
            StatusText = $"Goal \"{goal.Name}\" archived";
        }
        catch (KeyNotFoundException ex)
        {
            _dialogService.ShowError(ex.Message);
        }
    }

    [RelayCommand(CanExecute = nameof(CanArchiveOrCompleteSelectedGoal))]
    private async Task CompleteGoalAsync()
    {
        if (SelectedGoal is null)
        {
            return;
        }

        var goal = SelectedGoal.Goal;
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var goalService = scope.ServiceProvider.GetRequiredService<IGoalService>();
            await goalService.CompleteAsync(goal.Id);

            await LoadAsync();
            StatusText = $"Goal \"{goal.Name}\" completed";
        }
        catch (KeyNotFoundException ex)
        {
            _dialogService.ShowError(ex.Message);
        }
    }

    [RelayCommand(CanExecute = nameof(CanModifySelectedGoal))]
    private async Task DeleteGoalAsync()
    {
        if (SelectedGoal is null)
        {
            return;
        }

        var goal = SelectedGoal.Goal;
        if (!_dialogService.ConfirmDelete(goal))
        {
            return;
        }

        using var scope = _scopeFactory.CreateScope();
        var goalService = scope.ServiceProvider.GetRequiredService<IGoalService>();
        await goalService.DeleteAsync(goal.Id);

        await LoadAsync();
        StatusText = $"Goal \"{goal.Name}\" deleted";
    }

    private bool CanModifySelectedGoal() => SelectedGoal is not null;

    private bool CanArchiveOrCompleteSelectedGoal() => SelectedGoal is { Goal.IsActive: true };

    private void ApplyFilter(Guid? selectId = null)
    {
        var targetId = selectId ?? SelectedGoal?.Goal.Id;
        var filtered = ShowArchived
            ? _allGoals
            : _allGoals.Where(goal => goal.IsActive);

        Items.Clear();
        foreach (var goal in filtered)
        {
            Items.Add(new GoalItemViewModel(goal));
        }

        SelectedGoal = targetId.HasValue
            ? Items.FirstOrDefault(item => item.Goal.Id == targetId.Value)
            : null;
    }
}

public sealed class GoalItemViewModel
{
    public GoalItemViewModel(Goal goal)
    {
        Goal = goal;
    }

    public Goal Goal { get; }

    public string Name => Goal.Name;

    public string Why => Goal.Why;

    public string LifeArea => Goal.LifeArea.ToString();

    public string Horizon => Goal.Horizon.ToString();

    public string WeeklyTarget => Goal.WeeklyHoursTarget.HasValue
        ? $"{Goal.WeeklyHoursTarget.Value:0.#} h/wk"
        : "-";

    public int Priority => Goal.Priority;

    public string Status => Goal.CompletedAt.HasValue
        ? "Completed"
        : Goal.IsActive
            ? "Active"
            : "Archived";
}
