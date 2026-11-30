using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Zoe.Application.Interfaces;
using Zoe.Domain.Enums;
using Zoe.UI.ViewModels;

namespace Zoe.UI.Services;

public sealed class WpfReflectionWindowService : IReflectionWindowService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IGoalRepository _goalRepository;
    private readonly IConfirmationDialogService _confirmationDialogService;
    private readonly IGoalStruggleDialogService _goalStruggleDialogService;
    private readonly ILoggerFactory _loggerFactory;
    private readonly Dictionary<(ReflectionKind Kind, DateOnly Date), ReflectionWindow> _openWindows = [];

    public WpfReflectionWindowService(
        IServiceScopeFactory scopeFactory,
        IGoalRepository goalRepository,
        IConfirmationDialogService confirmationDialogService,
        IGoalStruggleDialogService goalStruggleDialogService,
        ILoggerFactory loggerFactory)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _goalRepository = goalRepository ?? throw new ArgumentNullException(nameof(goalRepository));
        _confirmationDialogService = confirmationDialogService ?? throw new ArgumentNullException(nameof(confirmationDialogService));
        _goalStruggleDialogService = goalStruggleDialogService ?? throw new ArgumentNullException(nameof(goalStruggleDialogService));
        _loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));
    }

    public async Task ShowAsync(ReflectionSession session, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);

        var app = System.Windows.Application.Current;
        if (app is null)
        {
            return;
        }

        IReadOnlyList<Zoe.Domain.Entities.Goal> goals = session.FlaggedGoals.Count > 0
            ? await _goalRepository.GetAllAsync(ct)
            : [];

        if (app.Dispatcher.CheckAccess())
        {
            ShowOnUiThread(app, session, goals);
            return;
        }

        await app.Dispatcher.InvokeAsync(
            () => ShowOnUiThread(app, session, goals),
            DispatcherPriority.Normal,
            ct);
    }

    private void ShowOnUiThread(
        System.Windows.Application app,
        ReflectionSession session,
        IReadOnlyList<Zoe.Domain.Entities.Goal> goals)
    {
        var key = (session.Kind, session.LocalDate);
        if (_openWindows.TryGetValue(key, out var existing))
        {
            BringToFront(existing);
            return;
        }

        var viewModel = new ReflectionWindowViewModel(
            session,
            _scopeFactory,
            _goalRepository,
            _loggerFactory.CreateLogger<ReflectionWindowViewModel>(),
            _confirmationDialogService,
            _goalStruggleDialogService,
            goals);

        var window = new ReflectionWindow
        {
            DataContext = viewModel
        };

        if (app.MainWindow is { IsVisible: true } owner)
        {
            window.Owner = owner;
        }

        _openWindows[key] = window;
        window.Closed += (_, _) => _openWindows.Remove(key);

        window.Show();
        BringToFront(window);
    }

    private static void BringToFront(Window window)
    {
        if (window.WindowState == WindowState.Minimized)
        {
            window.WindowState = WindowState.Normal;
        }

        window.Activate();
        window.Topmost = true;
        window.Topmost = false;
        window.Focus();
    }
}
