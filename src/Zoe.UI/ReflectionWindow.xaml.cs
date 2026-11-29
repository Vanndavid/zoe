using System.Windows;
using Zoe.UI.ViewModels;

namespace Zoe.UI;

public partial class ReflectionWindow : Window
{
    private ReflectionWindowViewModel? _viewModel;

    public ReflectionWindow()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Closed += OnClosed;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.CloseRequested -= OnCloseRequested;
        }

        _viewModel = e.NewValue as ReflectionWindowViewModel;
        if (_viewModel is not null)
        {
            _viewModel.CloseRequested += OnCloseRequested;
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.CloseRequested -= OnCloseRequested;
            _viewModel.Cleanup();
            _viewModel = null;
        }
    }

    private void OnCloseRequested(object? sender, EventArgs e) => Close();
}
