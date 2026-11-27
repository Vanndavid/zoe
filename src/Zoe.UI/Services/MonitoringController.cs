using Zoe.Application.Interfaces;

namespace Zoe.UI.Services;

/// <summary>
/// Coordinates toggling activity monitoring from both the main window and the system tray
/// so their labels and timers always stay in sync.
/// </summary>
public sealed class MonitoringController : IDisposable
{
    private readonly IMonitoringService _monitoringService;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public MonitoringController(IMonitoringService monitoringService)
    {
        _monitoringService = monitoringService;
    }

    public bool IsRunning => _monitoringService.IsRunning;

    public event Action<bool>? StateChanged;

    public async Task<bool> ToggleAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_monitoringService.IsRunning)
            {
                await _monitoringService.StopAsync(cancellationToken);
            }
            else
            {
                await _monitoringService.StartAsync(cancellationToken);
            }

            var isRunning = _monitoringService.IsRunning;
            StateChanged?.Invoke(isRunning);
            return isRunning;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose() => _gate.Dispose();
}
