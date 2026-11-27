using System.Runtime.Versioning;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;
using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;

namespace Zoe.Windows.Monitors;

[SupportedOSPlatform("windows")]
public sealed class PowerEventsMonitor : IPowerEventsMonitor, IDisposable
{
    private readonly IEventBus _eventBus;
    private readonly ILogger<PowerEventsMonitor> _logger;
    private readonly TimeProvider _timeProvider;
    private Guid? _sessionId;
    private bool _isStarted;

    public PowerEventsMonitor(
        IEventBus eventBus,
        ILogger<PowerEventsMonitor> logger,
        TimeProvider? timeProvider = null)
    {
        _eventBus = eventBus;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public string Name => "PowerEventsMonitor";

    public void SetSessionId(Guid? sessionId) => _sessionId = sessionId;

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_isStarted)
        {
            return Task.CompletedTask;
        }

        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        _isStarted = true;
        _logger.LogInformation("{Monitor} started", Name);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (!_isStarted)
        {
            return Task.CompletedTask;
        }

        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _isStarted = false;
        _logger.LogInformation("{Monitor} stopped", Name);
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        if (_isStarted)
        {
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            _isStarted = false;
        }
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        _ = HandlePowerModeAsync(e.Mode);
    }

    internal async Task HandlePowerModeAsync(PowerModes mode, CancellationToken cancellationToken = default)
    {
        var eventType = mode switch
        {
            PowerModes.Suspend => (EventType?)EventType.SystemSuspended,
            PowerModes.Resume => EventType.SystemResumed,
            _ => null
        };

        if (!eventType.HasValue)
        {
            return;
        }

        try
        {
            var activityEvent = ActivityEvent.Create(
                eventType.Value,
                Name,
                sessionId: _sessionId,
                timestamp: _timeProvider.GetUtcNow());

            await _eventBus.PublishAsync(activityEvent, cancellationToken);
            _logger.LogInformation("{Monitor} recorded {EventType}", Name, eventType.Value);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Error handling power mode {PowerMode} in {Monitor}", mode, Name);
        }
    }
}
