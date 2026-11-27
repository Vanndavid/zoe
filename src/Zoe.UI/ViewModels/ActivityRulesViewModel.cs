using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.UI.ViewModels;

/// <summary>
/// Settings → Activity rules: the rules that decide each activity's category and goal.
/// </summary>
public sealed partial class ActivityRulesViewModel : ObservableObject
{
    private static readonly GoalOption NoGoal = new(null, "(no goal)");

    private readonly IActivityRuleService _ruleService;
    private readonly IGoalRepository _goalRepository;

    public ActivityRulesViewModel(IActivityRuleService ruleService, IGoalRepository goalRepository)
    {
        _ruleService = ruleService;
        _goalRepository = goalRepository;
        GoalOptions.Add(NoGoal);
        _editGoal = NoGoal;
    }

    public ObservableCollection<ActivityRuleItemViewModel> Rules { get; } = [];

    public ObservableCollection<GoalOption> GoalOptions { get; } = [];

    public IReadOnlyList<ActivityCategory> Categories { get; } = Enum.GetValues<ActivityCategory>();

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(UpdateRuleCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeleteRuleCommand))]
    [NotifyCanExecuteChangedFor(nameof(MoveUpCommand))]
    [NotifyCanExecuteChangedFor(nameof(MoveDownCommand))]
    private ActivityRuleItemViewModel? _selectedRule;

    [ObservableProperty]
    private string _editApp = string.Empty;

    [ObservableProperty]
    private string _editTitle = string.Empty;

    [ObservableProperty]
    private ActivityCategory _editCategory = ActivityCategory.Work;

    [ObservableProperty]
    private GoalOption _editGoal;

    [ObservableProperty]
    private string _statusText = string.Empty;

    partial void OnSelectedRuleChanged(ActivityRuleItemViewModel? value)
    {
        if (value is null)
        {
            return;
        }

        EditApp = value.Rule.AppPattern ?? string.Empty;
        EditTitle = value.Rule.TitlePattern ?? string.Empty;
        EditCategory = value.Rule.Category;
        EditGoal = GoalOptions.FirstOrDefault(option => option.Id == value.Rule.GoalId) ?? NoGoal;
    }

    public async Task LoadAsync(Guid? selectId = null)
    {
        var goals = await _goalRepository.GetAllAsync();
        var editGoalId = EditGoal.Id;
        GoalOptions.Clear();
        GoalOptions.Add(NoGoal);
        foreach (var goal in goals.Where(goal => goal.IsActive || goal.Id == editGoalId))
        {
            GoalOptions.Add(new GoalOption(goal.Id, goal.Name));
        }

        EditGoal = GoalOptions.FirstOrDefault(option => option.Id == editGoalId) ?? NoGoal;

        var goalNames = goals.ToDictionary(goal => goal.Id, goal => goal.Name);
        var rules = await _ruleService.GetAllAsync();
        var targetId = selectId ?? SelectedRule?.Rule.Id;

        Rules.Clear();
        for (var index = 0; index < rules.Count; index++)
        {
            Rules.Add(ActivityRuleItemViewModel.From(rules[index], index + 1, goalNames));
        }

        SelectedRule = targetId.HasValue ? Rules.FirstOrDefault(item => item.Rule.Id == targetId.Value) : null;
    }

    [RelayCommand]
    private void NewRule()
    {
        SelectedRule = null;
        EditApp = string.Empty;
        EditTitle = string.Empty;
        EditCategory = ActivityCategory.Work;
        EditGoal = NoGoal;
        StatusText = "Fill in an app, a title pattern or both, then Add.";
    }

    [RelayCommand]
    private Task AddRuleAsync() => RunAsync(async () =>
    {
        var added = await _ruleService.AddAsync(NullIfBlank(EditApp), NullIfBlank(EditTitle), EditCategory, EditGoal.Id);
        await LoadAsync(added.Id);
        StatusText = "Rule added at the top. Recent days are being relabelled.";
    });

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private Task UpdateRuleAsync() => RunAsync(async () =>
    {
        var id = SelectedRule!.Rule.Id;
        await _ruleService.UpdateAsync(id, NullIfBlank(EditApp), NullIfBlank(EditTitle), EditCategory, EditGoal.Id);
        await LoadAsync(id);
        StatusText = "Rule saved. Recent days are being relabelled.";
    });

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private Task DeleteRuleAsync() => RunAsync(async () =>
    {
        await _ruleService.DeleteAsync(SelectedRule!.Rule.Id);
        SelectedRule = null;
        await LoadAsync();
        StatusText = "Rule deleted. Recent days are being relabelled.";
    });

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private Task MoveUpAsync() => MoveAsync(-1);

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private Task MoveDownAsync() => MoveAsync(1);

    private Task MoveAsync(int offset) => RunAsync(async () =>
    {
        var id = SelectedRule!.Rule.Id;
        await _ruleService.MoveAsync(id, offset);
        await LoadAsync(id);
        StatusText = "Rules reordered. The first matching rule wins.";
    });

    private bool HasSelection() => SelectedRule is not null;

    private async Task RunAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException)
        {
            StatusText = ex.Message;
        }
    }

    private static string? NullIfBlank(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

public sealed record GoalOption(Guid? Id, string Name)
{
    public override string ToString() => Name;
}

public sealed record ActivityRuleItemViewModel(
    ClassificationRule Rule,
    int Position,
    string App,
    string Title,
    string Category,
    string Goal,
    string Source)
{
    public static ActivityRuleItemViewModel From(
        ClassificationRule rule,
        int position,
        IReadOnlyDictionary<Guid, string> goalNames) =>
        new(
            rule,
            position,
            rule.AppPattern ?? "(any app)",
            rule.TitlePattern ?? "(any title)",
            rule.Category.ToString(),
            rule.GoalId is { } goalId ? goalNames.GetValueOrDefault(goalId, "(deleted goal)") : string.Empty,
            rule.Source.ToString());
}
