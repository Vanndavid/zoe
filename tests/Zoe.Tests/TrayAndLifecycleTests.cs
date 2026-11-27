using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;
using Zoe.Infrastructure.DependencyInjection;
using Zoe.Infrastructure.Services;

namespace Zoe.Tests;

public class TrayStatusRegistrationTests
{
    [Fact]
    public void AddZoeInfrastructure_RegistersNoOpTrayStatus()
    {
        var configuration = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddZoeInfrastructure(configuration);
        using var provider = services.BuildServiceProvider();

        var trayStatus = provider.GetRequiredService<ITrayStatus>();

        Assert.IsType<NullTrayStatus>(trayStatus);
        trayStatus.SetStatusLine("Focus session");
        trayStatus.SetStatusLine(null);
        trayStatus.SetStatusLine(string.Empty);
    }
}

public class MonitoringAutoStartServiceTests
{
    [Fact]
    public async Task StartAsync_StartsMonitoringWhenEnabledInSettings()
    {
        var settings = new FakeSettingsRepository(new UserSettings { MonitoringEnabled = true });
        var monitoring = new ToggleableMonitoringService();
        var service = new MonitoringAutoStartService(settings, monitoring, NullLogger<MonitoringAutoStartService>.Instance);

        await service.StartAsync(CancellationToken.None);

        Assert.True(monitoring.IsRunning);
        Assert.Equal(1, monitoring.StartCalls);
    }

    [Fact]
    public async Task StartAsync_StartsMonitoringByDefaultWhenNoSettingsSaved()
    {
        var settings = new FakeSettingsRepository(null);
        var monitoring = new ToggleableMonitoringService();
        var service = new MonitoringAutoStartService(settings, monitoring, NullLogger<MonitoringAutoStartService>.Instance);

        await service.StartAsync(CancellationToken.None);

        Assert.True(monitoring.IsRunning);
        Assert.Equal(1, monitoring.StartCalls);
    }

    [Fact]
    public async Task StartAsync_DoesNotStartMonitoringWhenDisabled()
    {
        var settings = new FakeSettingsRepository(new UserSettings { MonitoringEnabled = false });
        var monitoring = new ToggleableMonitoringService();
        var service = new MonitoringAutoStartService(settings, monitoring, NullLogger<MonitoringAutoStartService>.Instance);

        await service.StartAsync(CancellationToken.None);

        Assert.False(monitoring.IsRunning);
        Assert.Equal(0, monitoring.StartCalls);
    }

    [Fact]
    public async Task StopAsync_StopsRunningMonitoring()
    {
        var settings = new FakeSettingsRepository(new UserSettings { MonitoringEnabled = true });
        var monitoring = new ToggleableMonitoringService();
        var service = new MonitoringAutoStartService(settings, monitoring, NullLogger<MonitoringAutoStartService>.Instance);

        await service.StartAsync(CancellationToken.None);
        await service.StopAsync(CancellationToken.None);

        Assert.False(monitoring.IsRunning);
        Assert.Equal(1, monitoring.StopCalls);
    }

    private sealed class FakeSettingsRepository : ISettingsRepository
    {
        private readonly UserSettings? _settings;

        public FakeSettingsRepository(UserSettings? settings) => _settings = settings;

        public Task<UserSettings?> GetAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(_settings);

        public Task SaveAsync(UserSettings settings, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class ToggleableMonitoringService : IMonitoringService
    {
        public bool IsRunning { get; private set; }

        public Guid? CurrentSessionId => IsRunning ? Guid.Empty : null;

        public int StartCalls { get; private set; }

        public int StopCalls { get; private set; }

        public Task StartAsync(CancellationToken cancellationToken = default)
        {
            StartCalls++;
            IsRunning = true;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken = default)
        {
            StopCalls++;
            IsRunning = false;
            return Task.CompletedTask;
        }
    }
}

public class StartupOptionsTests
{
    [Theory]
    [InlineData(new string[0], false)]
    [InlineData(new[] { "--other" }, false)]
    [InlineData(new[] { "--minimized" }, true)]
    [InlineData(new[] { "--MINIMIZED" }, true)]
    [InlineData(new[] { "--minimised" }, true)]
    [InlineData(new[] { "--foo", "--minimized", "--bar" }, true)]
    public void Parse_DetectsMinimizedFlag(string[] args, bool expectedMinimized)
    {
        var options = StartupOptions.Parse(args);

        Assert.Equal(expectedMinimized, options.StartMinimized);
    }
}

public class SingleInstanceCoordinatorTests
{
    [Fact]
    public async Task PrimaryAcquiresMutex_SecondFailsAndSignalsPrimaryOverPipe()
    {
        var id = Guid.NewGuid().ToString("N");
        var mutexName = $@"Local\Zoe.Test.{id}";
        var pipeName = $"Zoe.Test.Activation.{id}";

        await using var primary = new SingleInstanceCoordinator(mutexName, pipeName);
        Assert.True(primary.TryAcquirePrimary());

        var showRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        primary.StartListening(() => showRequested.TrySetResult());

        await using var secondary = new SingleInstanceCoordinator(mutexName, pipeName);
        Assert.False(secondary.TryAcquirePrimary());
        Assert.True(secondary.TrySignalPrimary(TimeSpan.FromSeconds(5)));

        await showRequested.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task DisposingPrimaryReleasesMutexForNextInstance()
    {
        var id = Guid.NewGuid().ToString("N");
        var mutexName = $@"Local\Zoe.Test.{id}";
        var pipeName = $"Zoe.Test.Activation.{id}";

        var first = new SingleInstanceCoordinator(mutexName, pipeName);
        Assert.True(first.TryAcquirePrimary());
        await first.DisposeAsync();

        await using var next = new SingleInstanceCoordinator(mutexName, pipeName);
        Assert.True(next.TryAcquirePrimary());
    }
}
