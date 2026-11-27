using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;

namespace Zoe.Windows.Services;

public interface IAutoStartSync
{
    void Sync(UserSettings? settings);
}

/// <summary>
/// Synchronises the Windows per-user Run key with <see cref="UserSettings.AutoStartWithWindows"/>.
/// Pure logic over <see cref="IRunKey"/> so it can be unit-tested on any OS.
/// </summary>
public sealed class AutoStartSync : IAutoStartSync
{
    public const string MinimizedArgument = "--minimized";

    private readonly IRunKey _runKey;
    private readonly Func<string?> _executablePathProvider;
    private readonly ILogger<AutoStartSync> _logger;

    public AutoStartSync(
        IRunKey runKey,
        ILogger<AutoStartSync>? logger = null,
        Func<string?>? executablePathProvider = null)
    {
        _runKey = runKey;
        _logger = logger ?? NullLogger<AutoStartSync>.Instance;
        _executablePathProvider = executablePathProvider ?? (() => Environment.ProcessPath);
    }

    public void Sync(UserSettings? settings)
        => Sync(settings, _executablePathProvider());

    public void Sync(UserSettings? settings, string? executablePath)
    {
        if (settings is null)
        {
            return;
        }

        Sync(settings.AutoStartWithWindows, executablePath);
    }

    public void Sync(bool enabled, string? executablePath)
    {
        var current = _runKey.GetValue();

        if (!enabled)
        {
            if (current is not null)
            {
                _runKey.DeleteValue();
                _logger.LogInformation("Removed Zoe from Windows startup Run key");
            }

            return;
        }

        if (string.IsNullOrWhiteSpace(executablePath))
        {
            _logger.LogWarning("Skipped Windows auto-start sync because executable path is unavailable");
            return;
        }

        var expected = FormatCommand(executablePath);
        if (string.Equals(current, expected, StringComparison.Ordinal))
        {
            return;
        }

        _runKey.SetValue(expected);
        _logger.LogInformation("Updated Windows startup Run key");
    }

    public static string FormatCommand(string executablePath)
        => $"\"{executablePath.Trim()}\" {MinimizedArgument}";
}

/// <summary>
/// Synchronises the Windows Run key on startup when a persisted settings row already exists.
/// Leaves the registry untouched on first run before the user has saved settings.
/// </summary>
public sealed class AutoStartSyncStartupService : IHostedService
{
    private readonly ISettingsRepository _settingsRepository;
    private readonly IAutoStartSync _autoStartSync;
    private readonly ILogger<AutoStartSyncStartupService> _logger;

    public AutoStartSyncStartupService(
        ISettingsRepository settingsRepository,
        IAutoStartSync autoStartSync,
        ILogger<AutoStartSyncStartupService> logger)
    {
        _settingsRepository = settingsRepository;
        _autoStartSync = autoStartSync;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            var settings = await _settingsRepository.GetAsync(cancellationToken);
            if (settings is null)
            {
                return;
            }

            _autoStartSync.Sync(settings);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to synchronise Windows auto-start Run key on startup");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
