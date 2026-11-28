using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Zoe.Application.Services.ActivityRules;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.UI.Services;

namespace Zoe.UI.ViewModels;

public sealed partial class SpanCorrectionViewModel : ObservableObject
{
    private static readonly GoalOption NoGoal = new(null, "(None)");

    public SpanCorrectionViewModel(
        string application,
        string? windowTitle,
        ActivityCategory currentCategory,
        Guid? currentGoalId,
        IReadOnlyList<Goal> goals)
    {
        Application = string.IsNullOrWhiteSpace(application) ? "Unknown" : application.Trim();
        WindowTitle = string.IsNullOrWhiteSpace(windowTitle) ? string.Empty : windowTitle.Trim();
        HasWindowTitle = WindowTitle.Length > 0;
        AlwaysForAppLabel = $"Always for {Application}";

        var options = new List<GoalOption> { NoGoal };
        foreach (var goal in goals.Where(goal => goal.IsActive || goal.Id == currentGoalId))
        {
            options.Add(new GoalOption(goal.Id, goal.Name));
        }

        GoalOptions = options;
        _selectedCategory = currentCategory;
        _selectedGoal = options.FirstOrDefault(option => option.Id == currentGoalId) ?? NoGoal;
        _titleFragment = TitleFragmentSuggester.Suggest(Application, windowTitle);
    }

    public string Application { get; }

    public string WindowTitle { get; }

    public bool HasWindowTitle { get; }

    public string AlwaysForAppLabel { get; }

    public IReadOnlyList<ActivityCategory> Categories { get; } = Enum.GetValues<ActivityCategory>();

    public IReadOnlyList<GoalOption> GoalOptions { get; }

    public event EventHandler? SaveSucceeded;

    [ObservableProperty]
    private ActivityCategory _selectedCategory;

    [ObservableProperty]
    private GoalOption _selectedGoal;

    [ObservableProperty]
    private bool _isThisSpanScope = true;

    [ObservableProperty]
    private bool _isAppScope;

    [ObservableProperty]
    private bool _isTitleContainsScope;

    [ObservableProperty]
    private string _titleFragment;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasValidationError))]
    private string _validationError = string.Empty;

    public bool HasValidationError => !string.IsNullOrEmpty(ValidationError);

    public CorrectionScope SelectedScope =>
        IsAppScope ? CorrectionScope.App :
        IsTitleContainsScope ? CorrectionScope.TitleContains :
        CorrectionScope.ThisSpan;

    [RelayCommand]
    private void Apply()
    {
        if (SelectedScope == CorrectionScope.TitleContains)
        {
            var trimmed = (TitleFragment ?? string.Empty).Trim();
            if (trimmed.Length == 0)
            {
                ValidationError = "Enter text from the window title to match.";
                return;
            }

            if (trimmed.Length > ClassificationCorrectionService.MaxTitleFragmentLength)
            {
                ValidationError = $"Title text must be {ClassificationCorrectionService.MaxTitleFragmentLength} characters or fewer.";
                return;
            }

            if (!ActivityClassifier.IsValidTitlePattern(trimmed, out var error))
            {
                ValidationError = error ?? "The title pattern isn't valid.";
                return;
            }
        }

        ValidationError = string.Empty;
        SaveSucceeded?.Invoke(this, EventArgs.Empty);
    }

    public SpanCorrectionResult BuildResult()
    {
        var scope = SelectedScope;
        var fragment = scope == CorrectionScope.TitleContains
            ? (TitleFragment ?? string.Empty).Trim()
            : null;

        return new SpanCorrectionResult(
            SelectedCategory,
            SelectedGoal.Id,
            scope,
            fragment);
    }
}
