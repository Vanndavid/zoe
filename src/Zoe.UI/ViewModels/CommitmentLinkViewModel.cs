using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Zoe.Domain.Entities;
using Zoe.UI.Services;

namespace Zoe.UI.ViewModels;

public sealed record CommitmentGoalOption(Guid? GoalId, string Name)
{
    public override string ToString() => Name;
}

public sealed partial class CommitmentLinkViewModel : ObservableObject
{
    private const int MaxTargetMinutes = 1440;

    private CommitmentLinkResult? _result;

    public CommitmentLinkViewModel(Commitment commitment, IReadOnlyList<Goal> goals)
    {
        ArgumentNullException.ThrowIfNull(commitment);
        ArgumentNullException.ThrowIfNull(goals);

        CommitmentText = commitment.Text;

        var options = new List<CommitmentGoalOption>
        {
            new(null, "(No goal)")
        };

        var selectableGoals = goals
            .Where(goal => goal.IsActive || goal.Id == commitment.GoalId)
            .OrderBy(goal => goal.Priority)
            .ThenBy(goal => goal.Name, StringComparer.CurrentCultureIgnoreCase);

        foreach (var goal in selectableGoals)
        {
            options.Add(new CommitmentGoalOption(goal.Id, goal.Name));
        }

        GoalOptions = options;
        _selectedGoal = options.FirstOrDefault(option => option.GoalId == commitment.GoalId) ?? options[0];
        _targetMinutesText = commitment.TargetMinutes?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
    }

    public string CommitmentText { get; }

    public IReadOnlyList<CommitmentGoalOption> GoalOptions { get; }

    public event EventHandler? SaveSucceeded;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasGoalSelected))]
    private CommitmentGoalOption _selectedGoal;

    [ObservableProperty]
    private string _targetMinutesText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasValidationError))]
    private string _validationError = string.Empty;

    public bool HasGoalSelected => SelectedGoal.GoalId is not null;

    public bool HasValidationError => !string.IsNullOrEmpty(ValidationError);

    [RelayCommand]
    private void Save()
    {
        if (SelectedGoal.GoalId is not { } goalId)
        {
            _result = new CommitmentLinkResult(null, ClearGoal: true, TargetMinutes: null);
            ValidationError = string.Empty;
            SaveSucceeded?.Invoke(this, EventArgs.Empty);
            return;
        }

        int? parsedMinutes = null;
        var trimmed = (TargetMinutesText ?? string.Empty).Trim();
        if (trimmed.Length > 0)
        {
            if ((!int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.CurrentCulture, out var minutes) &&
                 !int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out minutes)) ||
                minutes <= 0 ||
                minutes > MaxTargetMinutes)
            {
                ValidationError = $"Target minutes must be a whole number between 1 and {MaxTargetMinutes}.";
                return;
            }

            parsedMinutes = minutes;
        }

        _result = new CommitmentLinkResult(goalId, ClearGoal: false, TargetMinutes: parsedMinutes);
        ValidationError = string.Empty;
        SaveSucceeded?.Invoke(this, EventArgs.Empty);
    }

    public CommitmentLinkResult BuildResult() =>
        _result ?? new CommitmentLinkResult(SelectedGoal.GoalId, SelectedGoal.GoalId is null, null);
}
