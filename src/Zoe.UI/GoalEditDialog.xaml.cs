using System.Windows;
using Zoe.UI.ViewModels;

namespace Zoe.UI;

public partial class GoalEditDialog : Window
{
    private GoalEditViewModel? _viewModel;

    public GoalEditDialog()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Closed += OnClosed;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.SaveSucceeded -= OnSaveSucceeded;
        }

        _viewModel = e.NewValue as GoalEditViewModel;
        if (_viewModel is not null)
        {
            _viewModel.SaveSucceeded += OnSaveSucceeded;
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.SaveSucceeded -= OnSaveSucceeded;
            _viewModel = null;
        }
    }

    private void OnSaveSucceeded(object? sender, EventArgs e) => DialogResult = true;
}
