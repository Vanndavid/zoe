using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Zoe.Application.Interfaces;

namespace Zoe.Infrastructure.Services;

/// <summary>
/// Starts activity monitoring at launch when "Enable monitoring" is on, even when no window
/// is shown, and stops it cleanly when the host shuts down.
/// </summary>
public sealed class MonitoringAutoStartService : IHostedService
{
    private readonly ISettingsRepository _settingsRepository;
    private readonly IMonitoringService _monitoringService;
    private readonly ILogger<MonitoringAutoStartService> _logger;

    public MonitoringAutoStartService(
        ISettingsRepository settingsRepository,
        IMonitoringService monitoringService,
        ILogger<MonitoringAutoStartService> logger)
    {
        _settingsRepository = settingsRepository;
        _monitoringService = monitoringService;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var settings = await _settingsRepository.GetAsync(cancellationToken);
        var enabled = settings?.MonitoringEnabled ?? true;

        if (!enabled || _monitoringService.IsRunning || cancellationToken.IsCancellationRequested)
        {
            return;
        }

        // Do not link the long-running monitors to the transient startup cancellation token.
        await _monitoringService.StartAsync(CancellationToken.None);
        _logger.LogInformation("Monitoring auto-started at launch");
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_monitoringService.IsRunning)
        {
            await _monitoringService.StopAsync(cancellationToken);
        }
    }
}
