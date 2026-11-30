using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Zoe.Application.Services;
using Zoe.Domain.Enums;

namespace Zoe.UI.Services;

public sealed class WpfGoalStruggleDialogService : IGoalStruggleDialogService
{
    public double? PromptShrinkTarget(string goalName, double? currentTarget)
    {
        var defaultValue = currentTarget is > 0
            ? Math.Max(0.5, Math.Round(currentTarget.Value * 0.5, 1))
            : 1.0;

        var inputBox = new TextBox
        {
            Text = defaultValue.ToString("0.#", CultureInfo.CurrentCulture),
            Padding = new Thickness(6, 4, 6, 4),
            Margin = new Thickness(0, 6, 0, 12)
        };
        var errorText = new TextBlock
        {
            Foreground = System.Windows.Media.Brushes.Crimson,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 0, 0, 8)
        };

        double? result = null;
        var window = BuildDialogWindow(
            title: "Shrink weekly target",
            prompt: $"New weekly hours target for \"{goalName}\" (current: {(currentTarget is { } c ? $"{c:0.#}h" : "none")}):",
            inputControl: inputBox,
            errorText: errorText,
            onOk: w =>
            {
                if (!double.TryParse(inputBox.Text?.Trim(), NumberStyles.Float, CultureInfo.CurrentCulture, out var parsed)
                    && !double.TryParse(inputBox.Text?.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out parsed))
                {
                    errorText.Text = "Enter a valid number of hours.";
                    errorText.Visibility = Visibility.Visible;
                    return;
                }

                if (parsed < GoalService.MinWeeklyHoursTarget || parsed > GoalService.MaxWeeklyHoursTarget)
                {
                    errorText.Text = $"Enter a number between {GoalService.MinWeeklyHoursTarget} and {GoalService.MaxWeeklyHoursTarget}.";
                    errorText.Visibility = Visibility.Visible;
                    return;
                }

                result = parsed;
                w.DialogResult = true;
            });

        inputBox.SelectAll();
        return window.ShowDialog() == true ? result : null;
    }

    public GoalHorizon? PromptChangeHorizon(string goalName, GoalHorizon currentHorizon)
    {
        var combo = new ComboBox
        {
            ItemsSource = Enum.GetValues<GoalHorizon>(),
            SelectedItem = currentHorizon,
            Padding = new Thickness(6, 4, 6, 4),
            Margin = new Thickness(0, 6, 0, 12)
        };
        var errorText = new TextBlock
        {
            Foreground = System.Windows.Media.Brushes.Crimson,
            FontSize = 12,
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 0, 0, 8)
        };

        GoalHorizon? result = null;
        var window = BuildDialogWindow(
            title: "Change goal horizon",
            prompt: $"Choose a new horizon for \"{goalName}\" (current: {currentHorizon}):",
            inputControl: combo,
            errorText: errorText,
            onOk: w =>
            {
                if (combo.SelectedItem is GoalHorizon selected)
                {
                    result = selected;
                    w.DialogResult = true;
                }
            });

        return window.ShowDialog() == true ? result : null;
    }

    private static Window BuildDialogWindow(
        string title,
        string prompt,
        UIElement inputControl,
        TextBlock errorText,
        Action<Window> onOk)
    {
        var owner = System.Windows.Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive)
            ?? System.Windows.Application.Current?.MainWindow;

        var okButton = new Button { Content = "Continue", Padding = new Thickness(14, 5, 14, 5), IsDefault = true };
        var cancelButton = new Button { Content = "Cancel", Padding = new Thickness(14, 5, 14, 5), Margin = new Thickness(0, 0, 8, 0), IsCancel = true };

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        buttons.Children.Add(cancelButton);
        buttons.Children.Add(okButton);

        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(new TextBlock { Text = prompt, TextWrapping = TextWrapping.Wrap });
        root.Children.Add(inputControl);
        root.Children.Add(errorText);
        root.Children.Add(buttons);

        var window = new Window
        {
            Title = title,
            Width = 380,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = owner is not null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            Owner = owner,
            Content = root
        };

        okButton.Click += (_, _) => onOk(window);
        return window;
    }
}
