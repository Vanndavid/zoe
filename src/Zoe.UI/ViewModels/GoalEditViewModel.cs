using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Zoe.Application.Services;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.UI.ViewModels;

public partial class GoalEditViewModel : ObservableObject
{
    private readonly Goal? _existingGoal;
    private double? _parsedWeeklyHoursTarget;

    public GoalEditViewModel(Goal? existingGoal = null)
    {
        _existingGoal = existingGoal;
        WindowTitle = existingGoal is null ? "Add Goal" : "Edit Goal";

        if (existingGoal is not null)
        {
            _name = existingGoal.Name;
            _why = existingGoal.Why;
            _lifeArea = existingGoal.LifeArea;
            _horizon = existingGoal.Horizon;
            _weeklyHoursTargetText = existingGoal.WeeklyHoursTarget.HasValue
                ? existingGoal.WeeklyHoursTarget.Value.ToString("0.##", CultureInfo.CurrentCulture)
                : string.Empty;
            _parsedWeeklyHoursTarget = existingGoal.WeeklyHoursTarget;
            _priority = existingGoal.Priority;
        }
    }

    public string WindowTitle { get; }

    public IReadOnlyList<LifeArea> LifeAreas { get; } = Enum.GetValues<LifeArea>();

    public IReadOnlyList<GoalHorizon> Horizons { get; } = Enum.GetValues<GoalHorizon>();

    public IReadOnlyList<int> Priorities { get; } = [1, 2, 3, 4, 5];

    public event EventHandler? SaveSucceeded;

    [ObservableProperty]
    private string _name = string.Empty;

    [ObservableProperty]
    private string _why = string.Empty;

    [ObservableProperty]
    private LifeArea _lifeArea = LifeArea.Other;

    [ObservableProperty]
    private GoalHorizon _horizon = GoalHorizon.Quarter;

    [ObservableProperty]
    private string _weeklyHoursTargetText = string.Empty;

    [ObservableProperty]
    private int _priority = 1;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasValidationError))]
    private string _validationError = string.Empty;

    public bool HasValidationError => !string.IsNullOrEmpty(ValidationError);

    [RelayCommand]
    private void Save()
    {
        var trimmedName = (Name ?? string.Empty).Trim();
        if (trimmedName.Length == 0)
        {
            ValidationError = "Name is required.";
            return;
        }

        if (trimmedName.Length > GoalService.MaxNameLength)
        {
            ValidationError = $"Name must be {GoalService.MaxNameLength} characters or fewer.";
            return;
        }

        var trimmedWhy = (Why ?? string.Empty).Trim();
        if (trimmedWhy.Length > GoalService.MaxWhyLength)
        {
            ValidationError = $"Why must be {GoalService.MaxWhyLength} characters or fewer.";
            return;
        }

        double? weeklyTarget = null;
        var trimmedTarget = (WeeklyHoursTargetText ?? string.Empty).Trim();
        if (trimmedTarget.Length > 0)
        {
            if (!TryParseWeeklyTarget(trimmedTarget, out var parsed) ||
                double.IsNaN(parsed) ||
                double.IsInfinity(parsed) ||
                parsed < GoalService.MinWeeklyHoursTarget ||
                parsed > GoalService.MaxWeeklyHoursTarget)
            {
                ValidationError = $"Weekly hours target must be a number between {GoalService.MinWeeklyHoursTarget} and {GoalService.MaxWeeklyHoursTarget}.";
                return;
            }

            weeklyTarget = parsed;
        }

        if (Priority < GoalService.MinPriority || Priority > GoalService.MaxPriority)
        {
            ValidationError = $"Priority must be between {GoalService.MinPriority} and {GoalService.MaxPriority}.";
            return;
        }

        _parsedWeeklyHoursTarget = weeklyTarget;
        ValidationError = string.Empty;
        SaveSucceeded?.Invoke(this, EventArgs.Empty);
    }

    public Goal BuildGoal() =>
        new()
        {
            Id = _existingGoal?.Id ?? Guid.NewGuid(),
            Name = (Name ?? string.Empty).Trim(),
            Description = _existingGoal?.Description ?? string.Empty,
            Why = (Why ?? string.Empty).Trim(),
            LifeArea = LifeArea,
            Horizon = Horizon,
            WeeklyHoursTarget = _parsedWeeklyHoursTarget,
            Priority = Priority,
            IsActive = _existingGoal?.IsActive ?? true,
            CreatedAt = _existingGoal?.CreatedAt ?? default,
            CompletedAt = _existingGoal?.CompletedAt
        };

    private static bool TryParseWeeklyTarget(string input, out double value) =>
        double.TryParse(input, NumberStyles.Float, CultureInfo.CurrentCulture, out value) ||
        double.TryParse(input, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
}
