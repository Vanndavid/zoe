using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;
using H.NotifyIcon;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Toolkit.Uwp.Notifications;
using Zoe.AI.DependencyInjection;
using Zoe.Application.Interfaces;
using Zoe.Infrastructure.DependencyInjection;
using Zoe.Infrastructure.Persistence;
using Zoe.Infrastructure.Services;
using Zoe.UI.Services;
using Zoe.UI.ViewModels;
using Zoe.Windows.Services;

namespace Zoe.UI;

public partial class App : System.Windows.Application
{
    private const string TestPromptArg = "--test-prompt";

    private readonly TaskCompletionSource _hostReady = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private SingleInstanceCoordinator? _singleInstance;
    private IHost? _host;
    private ILogger<App>? _logger;
    private TaskbarIcon? _trayIcon;
    private MainWindow? _mainWindow;
    private bool _isShuttingDown;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var options = StartupOptions.Parse(e.Args);
        var wasToastActivated = ToastNotificationManagerCompat.WasCurrentProcessToastActivated();
        var showTestPrompt = e.Args.Any(arg => string.Equals(arg, TestPromptArg, StringComparison.OrdinalIgnoreCase));

        _singleInstance = new SingleInstanceCoordinator();
        if (!_singleInstance.TryAcquirePrimary())
        {
            if (!wasToastActivated)
            {
                _singleInstance.TrySignalPrimary();
            }

            await _singleInstance.DisposeAsync();
            _singleInstance = null;
            Shutdown(0);
            return;
        }

        ToastNotificationManagerCompat.OnActivated += OnToastActivated;

        try
        {
            _host = Host.CreateDefaultBuilder()
                .ConfigureAppConfiguration(builder =>
                {
                    builder.SetBasePath(AppContext.BaseDirectory);
                    builder.AddJsonFile("appsettings.json", optional: true);
                })
                .ConfigureServices((context, services) =>
                {
                    services.AddZoeLogging();
                    services.AddZoeInfrastructure(context.Configuration);
                    services.AddZoeBackups();
                    services.AddZoeDataCompaction();
                    services.AddZoeCheckIns();
                    services.AddZoeMemoryDistillation();
                    services.AddZoeAi();
                    services.AddZoeWindowsSecrets();
                    services.AddZoeWindowsMonitoring();
                    services.AddZoeWindowsAutoStart();
                    services.AddZoeCoachingLoop(context.Configuration);
                    services.AddHostedService<MonitoringAutoStartService>();
                    services.AddSingleton<INotificationService, ToastNotificationService>();
                    services.AddSingleton<IPromptService, ToastPromptService>();
                    services.AddSingleton<MonitoringController>();
                    services.AddSingleton<TrayViewModel>(provider => new TrayViewModel(
                        provider.GetRequiredService<MonitoringController>(),
                        ShowMainWindow,
                        QuitApplicationAsync));
                    services.AddSingleton<ITrayStatus>(provider => provider.GetRequiredService<TrayViewModel>());
                    services.AddSingleton<ITodayViewNavigator>(new WpfTodayViewNavigator(OpenTodayView));
                    services.AddSingleton<IReflectionWindowService, WpfReflectionWindowService>();
                    services.AddSingleton<IGoalDialogService, WpfGoalDialogService>();
                    services.AddSingleton<ICommitmentLinkDialogService, WpfCommitmentLinkDialogService>();
                    services.AddSingleton<ISpanCorrectionDialogService, WpfSpanCorrectionDialogService>();
                    services.AddSingleton<IConfirmationDialogService, WpfConfirmationDialogService>();
                    services.AddSingleton<IGoalStruggleDialogService, WpfGoalStruggleDialogService>();
                    services.AddSingleton<MainViewModel>();
                    services.AddSingleton<TodayViewModel>();
                    services.AddSingleton<CheckInsViewModel>();
                    services.AddSingleton<JournalViewModel>();
                    services.AddSingleton<ChatViewModel>();
                    services.AddSingleton<TimelineViewModel>();
                    services.AddSingleton<GoalsViewModel>();
                    services.AddSingleton<MemoriesViewModel>();
                    services.AddSingleton<SettingsViewModel>();
                    services.AddSingleton<ActivityRulesViewModel>();
                    services.AddSingleton<TodayCommitmentViewModel>();
                    services.AddSingleton<IFileDialogService, WpfFileDialogService>();
                    services.AddSingleton<DataViewModel>();
                })
                .Build();

            _logger = _host.Services.GetRequiredService<ILogger<App>>();
            DispatcherUnhandledException += OnDispatcherUnhandledException;
            AppDomain.CurrentDomain.UnhandledException += OnCurrentDomainUnhandledException;
            TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

            var configuration = _host.Services.GetRequiredService<IConfiguration>();
            if (string.IsNullOrWhiteSpace(configuration.GetConnectionString("ZoeDatabase")))
            {
                var mover = new LegacyDatabaseMover(
                    _host.Services.GetRequiredService<ILogger<LegacyDatabaseMover>>());
                mover.MoveIfNeeded();
            }

            await _host.Services.MigrateZoeDatabaseAsync();
            await _host.StartAsync();
            _hostReady.TrySetResult();
        }
        catch (Exception ex)
        {
            _hostReady.TrySetException(ex);
            throw;
        }

        var trayViewModel = _host.Services.GetRequiredService<TrayViewModel>();
        trayViewModel.SyncMonitoringState();

        _trayIcon = (TaskbarIcon)FindResource("TrayIcon");
        _trayIcon.DataContext = trayViewModel;
        if (_trayIcon.ContextMenu is not null)
        {
            _trayIcon.ContextMenu.DataContext = trayViewModel;
        }

        _trayIcon.ForceCreate(enablesEfficiencyMode: false);

        _singleInstance.StartListening(
            () => Dispatcher.BeginInvoke(ShowMainWindow),
            _logger);

        if (!options.StartMinimized && !wasToastActivated)
        {
            ShowMainWindow();
        }

        if (showTestPrompt)
        {
            await ShowDebugTestPromptAsync();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        ToastNotificationManagerCompat.OnActivated -= OnToastActivated;
        DispatcherUnhandledException -= OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException -= OnCurrentDomainUnhandledException;
        TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;

        _isShuttingDown = true;

        _trayIcon?.Dispose();
        _trayIcon = null;

        _singleInstance?.Dispose();
        _singleInstance = null;

        if (_host is not null)
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                Task.Run(() => _host.StopAsync(cts.Token)).GetAwaiter().GetResult();
            }
            catch (Exception)
            {
            }

            _host.Dispose();
            _host = null;
        }

        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _logger?.LogError(e.Exception, "Unhandled WPF dispatcher exception");
    }

    private void OnCurrentDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception exception)
        {
            _logger?.LogError(
                exception,
                "Unhandled AppDomain exception (IsTerminating={IsTerminating})",
                e.IsTerminating);
        }
        else
        {
            _logger?.LogError(
                "Unhandled non-exception AppDomain error: {Error} (IsTerminating={IsTerminating})",
                e.ExceptionObject,
                e.IsTerminating);
        }
    }

    private void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        _logger?.LogError(e.Exception, "Unobserved task exception");
        e.SetObserved();
    }

    private void OnToastActivated(ToastNotificationActivatedEventArgsCompat e)
    {
        _ = Task.Run(() => HandleToastActivationAsync(e));
    }

    private async Task HandleToastActivationAsync(ToastNotificationActivatedEventArgsCompat e)
    {
        try
        {
            await _hostReady.Task;
            if (_host is null || _isShuttingDown)
            {
                return;
            }

            var timeProvider = _host.Services.GetRequiredService<TimeProvider>();
            var dispatcher = _host.Services.GetRequiredService<IPromptDispatcher>();

            if (ToastPromptService.TryParseActivation(e.Argument, e.UserInput, timeProvider.GetUtcNow(), out var response) &&
                response is not null)
            {
                await dispatcher.DispatchAsync(response);

                if (response.ButtonId is null)
                {
                    await Dispatcher.InvokeAsync(ShowMainWindow);
                }
            }
            else
            {
                await Dispatcher.InvokeAsync(ShowMainWindow);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to handle toast activation");
        }
    }

    private async Task ShowDebugTestPromptAsync()
    {
        if (_host is null)
        {
            return;
        }

        try
        {
            var promptService = _host.Services.GetRequiredService<IPromptService>();
            var timeProvider = _host.Services.GetRequiredService<TimeProvider>();

            await promptService.ShowAsync(new PromptRequest(
                Kind: DebugPromptResponseHandler.PromptKind,
                ReferenceId: timeProvider.GetUtcNow().ToString("O"),
                Title: "Zoe test prompt",
                BodyLines: ["Pick a button or type a reply to test interactive prompts."],
                Buttons:
                [
                    new PromptButton("yes", "Yes"),
                    new PromptButton("later", "Later")
                ],
                TextBoxPlaceholder: "Type a test reply..."));
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to show debug test prompt");
        }
    }

    private void OpenTodayView(DateOnly localDate)
    {
        if (_host is null || _isShuttingDown)
        {
            return;
        }

        if (Dispatcher.CheckAccess())
        {
            OpenTodayViewOnUiThread(localDate);
        }
        else
        {
            Dispatcher.BeginInvoke(() => OpenTodayViewOnUiThread(localDate));
        }
    }

    private void OpenTodayViewOnUiThread(DateOnly localDate)
    {
        if (_host is null || _isShuttingDown)
        {
            return;
        }

        ShowMainWindow();
        var mainViewModel = _host.Services.GetRequiredService<MainViewModel>();
        mainViewModel.SelectedTabIndex = 0;
        mainViewModel.TodayView.NavigateToDate(localDate);
    }

    private void ShowMainWindow()
    {
        if (_host is null || _isShuttingDown)
        {
            return;
        }

        if (_mainWindow is null)
        {
            var mainViewModel = _host.Services.GetRequiredService<MainViewModel>();
            _mainWindow = new MainWindow { DataContext = mainViewModel };
            _mainWindow.Closing += OnMainWindowClosing;
            MainWindow = _mainWindow;
        }
        else if (_mainWindow.DataContext is MainViewModel existingMain)
        {
            if (existingMain.CheckIns.IsActive)
            {
                _ = existingMain.CheckIns.LoadAsync();
            }

            if (existingMain.Journal.IsActive)
            {
                _ = existingMain.Journal.LoadAsync();
            }
        }

        if (!_mainWindow.IsVisible)
        {
            _mainWindow.Show();
        }

        if (_mainWindow.WindowState == WindowState.Minimized)
        {
            _mainWindow.WindowState = WindowState.Normal;
        }

        _mainWindow.Activate();
        _mainWindow.Topmost = true;
        _mainWindow.Topmost = false;
        _mainWindow.Focus();
    }

    private void OnMainWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_isShuttingDown)
        {
            return;
        }

        e.Cancel = true;
        _mainWindow?.Hide();
    }

    private async Task QuitApplicationAsync()
    {
        if (_isShuttingDown)
        {
            return;
        }

        _isShuttingDown = true;

        _mainWindow?.Close();
        _trayIcon?.Dispose();
        _trayIcon = null;

        if (_singleInstance is not null)
        {
            await _singleInstance.DisposeAsync();
            _singleInstance = null;
        }

        if (_host is not null)
        {
            await _host.StopAsync();
            _host.Dispose();
            _host = null;
        }

        Shutdown();
    }
}
