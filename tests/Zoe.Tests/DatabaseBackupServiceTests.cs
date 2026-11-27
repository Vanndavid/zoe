using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;
using Zoe.Infrastructure;
using Zoe.Infrastructure.DependencyInjection;
using Zoe.Infrastructure.Persistence;
using Zoe.Infrastructure.Services;

namespace Zoe.Tests;

[Collection(ZoeDataDirectoryCollection.Name)]
public class DatabaseBackupServiceTests
{
    [Fact]
    public async Task RunOnceAsync_CreatesOnlineBackupContainingLiveData()
    {
        using var scope = new ZoeDataDirectoryScope();
        await SeedLiveDatabaseAsync("Ship reliable backups");

        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 3, 15, 9, 30, 0, TimeSpan.Zero));
        var service = new DatabaseBackupService(clock, NullLogger<DatabaseBackupService>.Instance, PlainBackupProtector.Instance);

        await service.RunOnceAsync();

        var backupFiles = Directory.GetFiles(ZoePaths.BackupsDirectory, "zoe-*.db");
        var backupPath = Assert.Single(backupFiles);
        Assert.Equal("zoe-20260315-0930.db", Path.GetFileName(backupPath));

        await using var backupDb = new ZoeDbContext(
            new DbContextOptionsBuilder<ZoeDbContext>()
                .UseSqlite($"Data Source={backupPath};Pooling=False")
                .Options);
        var goal = Assert.Single(await backupDb.Goals.AsNoTracking().ToListAsync());
        Assert.Equal("Ship reliable backups", goal.Name);
    }

    [Fact]
    public async Task RunOnceAsync_OnlyBacksUpWhenNewestIsOlderThan24Hours_AndRetainsSeven()
    {
        using var scope = new ZoeDataDirectoryScope();
        await SeedLiveDatabaseAsync("Retention test");

        var start = new DateTimeOffset(2026, 4, 1, 8, 0, 0, TimeSpan.Zero);
        var clock = new FakeTimeProvider(start);
        var service = new DatabaseBackupService(clock, NullLogger<DatabaseBackupService>.Instance, PlainBackupProtector.Instance);

        // Day 1: no backups yet -> creates first backup.
        await service.RunOnceAsync();
        Assert.Single(Directory.GetFiles(ZoePaths.BackupsDirectory, "zoe-*.db"));

        // 6, 12, and 23 hours later -> newest backup is under 24h old -> skipped.
        clock.Advance(TimeSpan.FromHours(6));
        await service.RunOnceAsync();
        clock.Advance(TimeSpan.FromHours(6));
        await service.RunOnceAsync();
        clock.Advance(TimeSpan.FromHours(11));
        await service.RunOnceAsync();
        Assert.Single(Directory.GetFiles(ZoePaths.BackupsDirectory, "zoe-*.db"));

        // 24 hours after first backup -> creates second backup.
        clock.Advance(TimeSpan.FromHours(1));
        await service.RunOnceAsync();
        Assert.Equal(2, Directory.GetFiles(ZoePaths.BackupsDirectory, "zoe-*.db").Length);

        // Create 7 more daily backups (9 total over days 1..9) -> only newest 7 remain.
        for (var i = 0; i < 7; i++)
        {
            clock.Advance(TimeSpan.FromHours(24));
            await service.RunOnceAsync();
        }

        var remaining = Directory.GetFiles(ZoePaths.BackupsDirectory, "zoe-*.db")
            .Select(Path.GetFileName)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(
            [
                "zoe-20260403-0800.db",
                "zoe-20260404-0800.db",
                "zoe-20260405-0800.db",
                "zoe-20260406-0800.db",
                "zoe-20260407-0800.db",
                "zoe-20260408-0800.db",
                "zoe-20260409-0800.db"
            ],
            remaining);
    }

    [Fact]
    public async Task RunOnceAsync_SkipsWhenDatabaseDoesNotExistYet()
    {
        using var scope = new ZoeDataDirectoryScope();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 4, 1, 8, 0, 0, TimeSpan.Zero));
        var service = new DatabaseBackupService(clock, NullLogger<DatabaseBackupService>.Instance, PlainBackupProtector.Instance);

        await service.RunOnceAsync();

        Assert.False(File.Exists(ZoePaths.DatabasePath));
        Assert.Empty(Directory.GetFiles(ZoePaths.BackupsDirectory, "zoe-*.db"));
    }

    [Fact]
    public async Task StartAsync_BacksUpOnStartAndAgainAfterSixHourTicksReach24Hours()
    {
        using var scope = new ZoeDataDirectoryScope();
        await SeedLiveDatabaseAsync("Scheduled backup");

        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 5, 1, 10, 0, 0, TimeSpan.Zero));
        var service = new DatabaseBackupService(clock, NullLogger<DatabaseBackupService>.Instance, PlainBackupProtector.Instance);

        await service.StartAsync(CancellationToken.None);
        try
        {
            await WaitForBackupCountAsync(1);

            // Three 6-hour ticks (18h total) should not trigger a new backup yet.
            for (var i = 0; i < 3; i++)
            {
                clock.Advance(TimeSpan.FromHours(6));
                await Task.Delay(30);
            }

            Assert.Single(Directory.GetFiles(ZoePaths.BackupsDirectory, "zoe-*.db"));

            // Fourth 6-hour tick (24h total) triggers the next backup.
            clock.Advance(TimeSpan.FromHours(6));
            await WaitForBackupCountAsync(2);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
        }

        var files = Directory.GetFiles(ZoePaths.BackupsDirectory, "zoe-*.db")
            .Select(Path.GetFileName)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(["zoe-20260501-1000.db", "zoe-20260502-1000.db"], files);
    }

    [Fact]
    public void AddZoeBackups_RegistersResolvableHostedServiceAndTimeProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddZoeBackups();

        using var provider = services.BuildServiceProvider();

        Assert.Same(TimeProvider.System, provider.GetRequiredService<TimeProvider>());
        var hostedServices = provider.GetServices<IHostedService>();
        Assert.IsType<DatabaseBackupService>(Assert.Single(hostedServices));
    }

    private static async Task SeedLiveDatabaseAsync(string goalName)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddZoeInfrastructure(new ConfigurationBuilder().Build());

        await using var provider = services.BuildServiceProvider();
        await provider.MigrateZoeDatabaseAsync();

        var goals = provider.GetRequiredService<IGoalRepository>();
        await goals.AddAsync(new Goal
        {
            Name = goalName,
            Description = "Live database content",
            Priority = 1
        });
    }

    private static async Task WaitForBackupCountAsync(int expectedCount)
    {
        var stopwatch = Stopwatch.StartNew();
        while (Directory.GetFiles(ZoePaths.BackupsDirectory, "zoe-*.db").Length < expectedCount &&
               stopwatch.Elapsed < TimeSpan.FromSeconds(5))
        {
            await Task.Delay(20);
        }

        Assert.Equal(expectedCount, Directory.GetFiles(ZoePaths.BackupsDirectory, "zoe-*.db").Length);
    }
}
