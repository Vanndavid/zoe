using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Zoe.Application.Interfaces;
using Zoe.Application.Services.CheckIns;
using Zoe.Application.Time;

namespace Zoe.Infrastructure.Services;

/// <summary>
/// Populates the tray tooltip with the current check-in streak once the host starts.
/// </summary>
public sealed class TrayStreakStartupService : IHostedService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ITrayStatus _trayStatus;
    private readonly TimeProvider _clock;
    private readonly ILogger<TrayStreakStartupService> _logger;

    public TrayStreakStartupService(
        IServiceScopeFactory scopeFactory,
        ITrayStatus trayStatus,
        TimeProvider clock,
        ILogger<TrayStreakStartupService> logger)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _trayStatus = trayStatus ?? throw new ArgumentNullException(nameof(trayStatus));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var statsService = scope.ServiceProvider.GetRequiredService<ICheckInStatsService>();
            var streak = await statsService.GetStreakAsync(LocalDay.Today(_clock), cancellationToken);
            _trayStatus.SetStatusLine(TrayStreakFormatter.Format(streak));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to initialize tray streak status on startup");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
