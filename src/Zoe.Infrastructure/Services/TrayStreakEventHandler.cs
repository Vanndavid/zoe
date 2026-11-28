using Microsoft.Extensions.Logging;
using Zoe.Application.Interfaces;
using Zoe.Application.Services.CheckIns;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Infrastructure.Services;

/// <summary>
/// Keeps the system tray tooltip in sync with the current check-in streak when check-in
/// or commitment events arrive. Returns immediately for all other events to stay cheap inline.
/// </summary>
public sealed class TrayStreakEventHandler : IEventHandler
{
    private readonly ICheckInStatsService _statsService;
    private readonly ITrayStatus _trayStatus;
    private readonly TimeProvider _clock;
    private readonly ILogger<TrayStreakEventHandler> _logger;

    public TrayStreakEventHandler(
        ICheckInStatsService statsService,
        ITrayStatus trayStatus,
        TimeProvider clock,
        ILogger<TrayStreakEventHandler> logger)
    {
        _statsService = statsService ?? throw new ArgumentNullException(nameof(statsService));
        _trayStatus = trayStatus ?? throw new ArgumentNullException(nameof(trayStatus));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public Task HandleAsync(ActivityEvent activityEvent, CancellationToken cancellationToken = default)
    {
        if (activityEvent.Type is not (EventType.CommitmentCreated
            or EventType.CommitmentResolved
            or EventType.PromptAnswered))
        {
            return Task.CompletedTask;
        }

        return UpdateTrayAsync(cancellationToken);
    }

    private async Task UpdateTrayAsync(CancellationToken cancellationToken)
    {
        try
        {
            var today = LocalDay.Today(_clock);
            var streak = await _statsService.GetStreakAsync(today, cancellationToken);
            _trayStatus.SetStatusLine(TrayStreakFormatter.Format(streak));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to update tray streak status");
        }
    }
}
