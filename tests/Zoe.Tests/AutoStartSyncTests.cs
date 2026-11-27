using Microsoft.Extensions.Logging.Abstractions;
using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;
using Zoe.Windows.Services;

namespace Zoe.Tests;

public class AutoStartSyncTests
{
    private const string CurrentExePath = @"C:\Program Files\Zoe\Zoe.exe";
    private const string ExpectedCommand = @"""C:\Program Files\Zoe\Zoe.exe"" --minimized";

    [Fact]
    public void Sync_WhenEnabledAndMissing_WritesQuotedPathWithMinimizedArg()
    {
        var runKey = new FakeRunKey();
        var sync = new AutoStartSync(runKey, executablePathProvider: () => CurrentExePath);

        sync.Sync(new UserSettings { AutoStartWithWindows = true });

        Assert.Equal(ExpectedCommand, runKey.Value);
        Assert.Equal(1, runKey.SetCalls);
        Assert.Equal(0, runKey.DeleteCalls);
    }

    [Fact]
    public void Sync_WhenEnabledWithStalePath_RewritesWithCurrentPath()
    {
        var runKey = new FakeRunKey(@"""C:\OldFolder\Zoe.exe"" --minimized");
        var sync = new AutoStartSync(runKey, executablePathProvider: () => CurrentExePath);

        sync.Sync(new UserSettings { AutoStartWithWindows = true });

        Assert.Equal(ExpectedCommand, runKey.Value);
        Assert.Equal(1, runKey.SetCalls);
        Assert.Equal(0, runKey.DeleteCalls);
    }

    [Fact]
    public void Sync_WhenEnabledWithMissingMinimizedFlag_RewritesWithMinimizedFlag()
    {
        var runKey = new FakeRunKey(@"""C:\Program Files\Zoe\Zoe.exe""");
        var sync = new AutoStartSync(runKey, executablePathProvider: () => CurrentExePath);

        sync.Sync(new UserSettings { AutoStartWithWindows = true });

        Assert.Equal(ExpectedCommand, runKey.Value);
        Assert.Equal(1, runKey.SetCalls);
        Assert.Equal(0, runKey.DeleteCalls);
    }

    [Fact]
    public void Sync_WhenEnabledAndAlreadyMatching_DoesNotRewrite()
    {
        var runKey = new FakeRunKey(ExpectedCommand);
        var sync = new AutoStartSync(runKey, executablePathProvider: () => CurrentExePath);

        sync.Sync(new UserSettings { AutoStartWithWindows = true });

        Assert.Equal(ExpectedCommand, runKey.Value);
        Assert.Equal(0, runKey.SetCalls);
        Assert.Equal(0, runKey.DeleteCalls);
    }

    [Fact]
    public void Sync_WhenDisabledAndPresent_DeletesValue()
    {
        var runKey = new FakeRunKey(ExpectedCommand);
        var sync = new AutoStartSync(runKey, executablePathProvider: () => CurrentExePath);

        sync.Sync(new UserSettings { AutoStartWithWindows = false });

        Assert.Null(runKey.Value);
        Assert.Equal(0, runKey.SetCalls);
        Assert.Equal(1, runKey.DeleteCalls);
    }

    [Fact]
    public void Sync_WhenDisabledAndMissing_LeavesUntouched()
    {
        var runKey = new FakeRunKey();
        var sync = new AutoStartSync(runKey, executablePathProvider: () => CurrentExePath);

        sync.Sync(new UserSettings { AutoStartWithWindows = false });

        Assert.Null(runKey.Value);
        Assert.Equal(0, runKey.SetCalls);
        Assert.Equal(0, runKey.DeleteCalls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(@"""C:\Existing\Zoe.exe"" --minimized")]
    public void Sync_WhenNoSettingsRow_LeavesRunKeyUntouched(string? existingValue)
    {
        var runKey = new FakeRunKey(existingValue);
        var sync = new AutoStartSync(runKey, executablePathProvider: () => CurrentExePath);

        sync.Sync(settings: null);

        Assert.Equal(existingValue, runKey.Value);
        Assert.Equal(0, runKey.GetCalls);
        Assert.Equal(0, runKey.SetCalls);
        Assert.Equal(0, runKey.DeleteCalls);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Sync_WhenEnabledAndExecutablePathUnavailable_LeavesRunKeyUntouched(string? exePath)
    {
        var runKey = new FakeRunKey();
        var sync = new AutoStartSync(runKey, executablePathProvider: () => exePath);

        sync.Sync(new UserSettings { AutoStartWithWindows = true });

        Assert.Null(runKey.Value);
        Assert.Equal(0, runKey.SetCalls);
        Assert.Equal(0, runKey.DeleteCalls);
    }

    [Fact]
    public async Task StartupService_WhenNoSettingsRow_LeavesRunKeyUntouched()
    {
        var runKey = new FakeRunKey();
        var sync = new AutoStartSync(runKey, executablePathProvider: () => CurrentExePath);
        var service = new AutoStartSyncStartupService(
            new FakeSettingsRepository(null),
            sync,
            NullLogger<AutoStartSyncStartupService>.Instance);

        await service.StartAsync(CancellationToken.None);

        Assert.Null(runKey.Value);
        Assert.Equal(0, runKey.GetCalls);
        Assert.Equal(0, runKey.SetCalls);
        Assert.Equal(0, runKey.DeleteCalls);
    }

    [Fact]
    public async Task StartupService_WhenSettingsExistAndEnabled_SyncsRunKey()
    {
        var runKey = new FakeRunKey();
        var sync = new AutoStartSync(runKey, executablePathProvider: () => CurrentExePath);
        var service = new AutoStartSyncStartupService(
            new FakeSettingsRepository(new UserSettings { AutoStartWithWindows = true }),
            sync,
            NullLogger<AutoStartSyncStartupService>.Instance);

        await service.StartAsync(CancellationToken.None);

        Assert.Equal(ExpectedCommand, runKey.Value);
        Assert.Equal(1, runKey.SetCalls);
    }

    [Fact]
    public async Task StartupService_WhenSettingsExistAndDisabled_RemovesRunKey()
    {
        var runKey = new FakeRunKey(ExpectedCommand);
        var sync = new AutoStartSync(runKey, executablePathProvider: () => CurrentExePath);
        var service = new AutoStartSyncStartupService(
            new FakeSettingsRepository(new UserSettings { AutoStartWithWindows = false }),
            sync,
            NullLogger<AutoStartSyncStartupService>.Instance);

        await service.StartAsync(CancellationToken.None);

        Assert.Null(runKey.Value);
        Assert.Equal(1, runKey.DeleteCalls);
    }

    [Fact]
    public async Task StartupService_WhenRunKeyThrows_DoesNotFailStartup()
    {
        var sync = new AutoStartSync(new ThrowingRunKey(), executablePathProvider: () => CurrentExePath);
        var service = new AutoStartSyncStartupService(
            new FakeSettingsRepository(new UserSettings { AutoStartWithWindows = true }),
            sync,
            NullLogger<AutoStartSyncStartupService>.Instance);

        await service.StartAsync(CancellationToken.None);
    }

    private sealed class FakeRunKey : IRunKey
    {
        public FakeRunKey(string? initialValue = null) => Value = initialValue;

        public string? Value { get; private set; }

        public int GetCalls { get; private set; }

        public int SetCalls { get; private set; }

        public int DeleteCalls { get; private set; }

        public string? GetValue()
        {
            GetCalls++;
            return Value;
        }

        public void SetValue(string value)
        {
            SetCalls++;
            Value = value;
        }

        public void DeleteValue()
        {
            DeleteCalls++;
            Value = null;
        }
    }

    private sealed class ThrowingRunKey : IRunKey
    {
        public string? GetValue() => throw new UnauthorizedAccessException("Access denied");

        public void SetValue(string value) => throw new UnauthorizedAccessException("Access denied");

        public void DeleteValue() => throw new UnauthorizedAccessException("Access denied");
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
}
