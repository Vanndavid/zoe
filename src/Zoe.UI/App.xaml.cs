using System.Windows;
using System.Windows.Threading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Zoe.AI.DependencyInjection;
using Zoe.Application.Interfaces;
using Zoe.Infrastructure.DependencyInjection;
using Zoe.Infrastructure.Persistence;
using Zoe.UI.Services;
using Zoe.UI.ViewModels;
using Zoe.Windows.Services;

namespace Zoe.UI;

public partial class App : System.Windows.Application
{
    private IHost? _host;
    private ILogger<App>? _logger;

    protected override async void OnStartup(StartupEventArgs e)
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
                services.AddZoeAi();
                services.AddZoeWindowsMonitoring();
                services.AddZoeCoachingLoop(context.Configuration);
                services.AddSingleton<INotificationService, ToastNotificationService>();
                services.AddSingleton<MainViewModel>();
                services.AddSingleton<TimelineViewModel>();
                services.AddSingleton<SettingsViewModel>();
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

        var mainViewModel = _host.Services.GetRequiredService<MainViewModel>();
        var mainWindow = new MainWindow { DataContext = mainViewModel };
        mainWindow.Show();

        base.OnStartup(e);
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        DispatcherUnhandledException -= OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException -= OnCurrentDomainUnhandledException;
        TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;

        if (_host is not null)
        {
            await _host.StopAsync();
            _host.Dispose();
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
}
