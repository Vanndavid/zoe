using System.Runtime.Versioning;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Domain.ValueObjects;
using Zoe.Windows.Monitors;

namespace Zoe.Windows.Services;

[SupportedOSPlatform("windows")]
public sealed class MonitoringService : IMonitoringService
{
    private const string EventSource = "MonitoringService";

    private readonly WindowMonitor _windowMonitor;
    private readonly IdleMonitor _idleMonitor;
    private readonly PowerEventsMonitor _powerEventsMonitor;
    private readonly IEventBus _eventBus;
    private readonly ILogger<MonitoringService> _logger;
    private readonly TimeProvider _timeProvider;

    public MonitoringService(
        WindowMonitor windowMonitor,
        IdleMonitor idleMonitor,
        PowerEventsMonitor powerEventsMonitor,
        IEventBus eventBus,
        ILogger<MonitoringService> logger,
        TimeProvider? timeProvider = null)
    {
        _windowMonitor = windowMonitor;
        _idleMonitor = idleMonitor;
        _powerEventsMonitor = powerEventsMonitor;
        _eventBus = eventBus;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public bool IsRunning { get; private set; }

    public Guid? CurrentSessionId { get; private set; }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (IsRunning)
        {
            return;
        }

        var sessionId = Guid.NewGuid();
        CurrentSessionId = sessionId;
        _windowMonitor.SetSessionId(sessionId);
        _idleMonitor.SetSessionId(sessionId);
        _powerEventsMonitor.SetSessionId(sessionId);

        await _eventBus.PublishAsync(
            ActivityEvent.Create(
                EventType.MonitoringStarted,
                EventSource,
                EventPayload.FromDictionary(new Dictionary<string, string>
                {
                    ["sessionId"] = sessionId.ToString()
                }),
                sessionId: sessionId,
                timestamp: _timeProvider.GetUtcNow()),
            cancellationToken);

        await _windowMonitor.StartAsync(cancellationToken);
        await _idleMonitor.StartAsync(cancellationToken);
        await _powerEventsMonitor.StartAsync(cancellationToken);

        IsRunning = true;
        _logger.LogInformation("Monitoring started with session {SessionId}", sessionId);
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (!IsRunning)
        {
            return;
        }

        var sessionId = CurrentSessionId;

        await _windowMonitor.StopAsync(cancellationToken);
        await _idleMonitor.StopAsync(cancellationToken);
        await _powerEventsMonitor.StopAsync(cancellationToken);

        if (sessionId.HasValue)
        {
            await _eventBus.PublishAsync(
                ActivityEvent.Create(
                    EventType.MonitoringStopped,
                    EventSource,
                    EventPayload.FromDictionary(new Dictionary<string, string>
                    {
                        ["sessionId"] = sessionId.Value.ToString()
                    }),
                    sessionId: sessionId,
                    timestamp: _timeProvider.GetUtcNow()),
                cancellationToken);
        }

        IsRunning = false;
        _logger.LogInformation("Monitoring stopped for session {SessionId}", sessionId);
        CurrentSessionId = null;
    }
}

[SupportedOSPlatform("windows")]
public static class WindowsServiceCollectionExtensions
{
    public static IServiceCollection AddZoeWindowsMonitoring(this IServiceCollection services)
    {
        services.AddSingleton<WindowMonitor>();
        services.AddSingleton<IdleMonitor>();
        services.AddSingleton<PowerEventsMonitor>();
        services.AddSingleton<IWindowMonitor>(provider => provider.GetRequiredService<WindowMonitor>());
        services.AddSingleton<IIdleMonitor>(provider => provider.GetRequiredService<IdleMonitor>());
        services.AddSingleton<IPowerEventsMonitor>(provider => provider.GetRequiredService<PowerEventsMonitor>());
        services.AddSingleton<IMonitoringService, MonitoringService>();
        return services;
    }

    /// <summary>Keeps secrets such as the Anthropic API key in Windows Credential Manager.</summary>
    public static IServiceCollection AddZoeWindowsSecrets(this IServiceCollection services)
    {
        services.AddSingleton<ISecretStore, WindowsCredentialStore>();
        return services;
    }

    public static IServiceCollection AddZoeWindowsAutoStart(this IServiceCollection services)
    {
        services.AddSingleton<IRunKey, RegistryRunKey>();
        services.AddSingleton<AutoStartSync>(provider => new AutoStartSync(
            provider.GetRequiredService<IRunKey>(),
            provider.GetRequiredService<ILogger<AutoStartSync>>()));
        services.AddSingleton<IAutoStartSync>(provider => provider.GetRequiredService<AutoStartSync>());
        services.AddHostedService<AutoStartSyncStartupService>();
        return services;
    }
}
