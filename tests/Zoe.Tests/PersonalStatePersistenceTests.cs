using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Zoe.Application.Interfaces;
using Zoe.Application.Services;
using Zoe.Application.Services.Spans;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Domain.ValueObjects;
using Zoe.Infrastructure.DependencyInjection;
using Zoe.Infrastructure.Persistence;

namespace Zoe.Tests;

public class PersonalStatePersistenceTests : IAsyncLifetime
{
    private readonly string _databasePath = Path.Combine(Path.GetTempPath(), $"zoe-personal-{Guid.NewGuid():N}.db");
    private ServiceProvider _serviceProvider = null!;

    public async Task InitializeAsync()
    {
        _serviceProvider = BuildProvider();
        await _serviceProvider.MigrateZoeDatabaseAsync();
    }

    public async Task DisposeAsync()
    {
        await _serviceProvider.DisposeAsync();
        TestDatabase.Delete(_databasePath);
    }

    [Fact]
    public async Task Goals_SurviveAcrossNewServiceProvider()
    {
        using (var scope = _serviceProvider.CreateScope())
        {
            var goals = scope.ServiceProvider.GetRequiredService<IGoalRepository>();
            await goals.AddAsync(new Goal
            {
                Name = "Ship Zoe MVP",
                Description = "Persist personal state",
                Priority = 1
            });
        }

        await _serviceProvider.DisposeAsync();
        _serviceProvider = BuildProvider();

        using var reloadScope = _serviceProvider.CreateScope();
        var reloaded = await reloadScope.ServiceProvider
            .GetRequiredService<IGoalRepository>()
            .GetAllAsync();

        var goal = Assert.Single(reloaded);
        Assert.Equal("Ship Zoe MVP", goal.Name);
        Assert.Equal("Persist personal state", goal.Description);
        Assert.True(goal.IsActive);
    }

    [Fact]
    public async Task Settings_SurviveAcrossNewServiceProvider()
    {
        var settingsId = Guid.NewGuid();

        using (var scope = _serviceProvider.CreateScope())
        {
            var settings = scope.ServiceProvider.GetRequiredService<ISettingsRepository>();
            await settings.SaveAsync(new UserSettings
            {
                Id = settingsId,
                LifeProfile = "Engineer seeking promotion",
                InterventionCooldownMinutes = 20,
                MaxInterventionsPerHour = 6,
                QuietHoursStart = new TimeOnly(22, 15),
                QuietHoursEnd = new TimeOnly(7, 30),
                AutoStartWithWindows = false,
                WorkDayStart = new TimeOnly(8, 30),
                WorkDayEnd = new TimeOnly(18, 0),
                CheckInsEnabled = false,
                MorningCheckInTime = new TimeOnly(0, 0),
                EveningCheckInTime = new TimeOnly(21, 15),
                CheckInDays = CheckInDays.None
            });
        }

        await _serviceProvider.DisposeAsync();
        _serviceProvider = BuildProvider();

        using var reloadScope = _serviceProvider.CreateScope();
        var loaded = await reloadScope.ServiceProvider
            .GetRequiredService<ISettingsRepository>()
            .GetAsync();

        Assert.NotNull(loaded);
        Assert.Equal(settingsId, loaded.Id);
        Assert.Equal("Engineer seeking promotion", loaded.LifeProfile);
        Assert.Equal(20, loaded.InterventionCooldownMinutes);
        Assert.Equal(6, loaded.MaxInterventionsPerHour);
        Assert.Equal(new TimeOnly(22, 15), loaded.QuietHoursStart);
        Assert.Equal(new TimeOnly(7, 30), loaded.QuietHoursEnd);
        Assert.False(loaded.AutoStartWithWindows);
        Assert.Equal(new TimeOnly(8, 30), loaded.WorkDayStart);
        Assert.Equal(new TimeOnly(18, 0), loaded.WorkDayEnd);
        Assert.False(loaded.CheckInsEnabled);
        Assert.Equal(new TimeOnly(0, 0), loaded.MorningCheckInTime);
        Assert.Equal(new TimeOnly(21, 15), loaded.EveningCheckInTime);
        Assert.Equal(CheckInDays.None, loaded.CheckInDays);
    }

    [Fact]
    public async Task Memories_SurviveAcrossNewServiceProvider()
    {
        var now = new DateTimeOffset(2026, 6, 15, 18, 0, 0, TimeSpan.Zero);
        var memoryId = Guid.NewGuid();
        var tombstoneHash = MemoryStatementNormalizer.ComputeHash("Do not re-create this memory");

        using (var scope = _serviceProvider.CreateScope())
        {
            var memoryRepository = scope.ServiceProvider.GetRequiredService<IMemoryRepository>();
            await memoryRepository.AddAsync(new Memory
            {
                Id = memoryId,
                Category = "pattern",
                Statement = "Deep work happens best before noon",
                Evidence = ["reflection:abc", "stat:4h morning focus"],
                Confidence = 0.85,
                CreatedAt = now,
                LastConfirmedAt = now,
                IsUserEdited = true
            });
            await memoryRepository.AddTombstoneAsync(new MemoryTombstone
            {
                StatementHash = tombstoneHash,
                DeletedAt = now
            });
        }

        await _serviceProvider.DisposeAsync();
        _serviceProvider = BuildProvider();

        using var reloadScope = _serviceProvider.CreateScope();
        var reloadedRepository = reloadScope.ServiceProvider.GetRequiredService<IMemoryRepository>();
        var memories = await reloadedRepository.GetAllAsync();
        var tombstones = await reloadedRepository.GetTombstoneHashesAsync();

        var reloaded = Assert.Single(memories);
        Assert.Equal(memoryId, reloaded.Id);
        Assert.Equal("pattern", reloaded.Category);
        Assert.Equal("Deep work happens best before noon", reloaded.Statement);
        Assert.Equal(["reflection:abc", "stat:4h morning focus"], reloaded.Evidence);
        Assert.Equal(0.85, reloaded.Confidence, precision: 4);
        Assert.Equal(now, reloaded.CreatedAt);
        Assert.Equal(now, reloaded.LastConfirmedAt);
        Assert.True(reloaded.IsUserEdited);
        Assert.Contains(tombstoneHash, tombstones);
    }

    [Fact]
    public async Task MigrateZoeDatabaseAsync_AddsPersonalStateTablesToExistingDatabase()
    {
        var upgradePath = Path.Combine(Path.GetTempPath(), $"zoe-upgrade-{Guid.NewGuid():N}.db");

        try
        {
            await using (var legacy = new ZoeDbContext(
                new DbContextOptionsBuilder<ZoeDbContext>()
                    .UseSqlite($"Data Source={upgradePath}")
                    .Options))
            {
                await legacy.Database.ExecuteSqlRawAsync(
                    """
                    CREATE TABLE "ActivityEvents" (
                        "EventId" TEXT NOT NULL CONSTRAINT "PK_ActivityEvents" PRIMARY KEY,
                        "Timestamp" INTEGER NOT NULL,
                        "Source" TEXT NOT NULL,
                        "Type" TEXT NOT NULL,
                        "Payload" TEXT NOT NULL,
                        "Confidence" REAL NOT NULL,
                        "SessionId" TEXT NULL,
                        "CorrelationId" TEXT NULL,
                        "Metadata" TEXT NOT NULL
                    );
                    """);
            }

            var services = new ServiceCollection();
            services.AddDbContextFactory<ZoeDbContext>(options => options.UseSqlite($"Data Source={upgradePath}"));
            await using var provider = services.BuildServiceProvider();
            await provider.MigrateZoeDatabaseAsync();

            using var scope = provider.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ZoeDbContext>();
            db.Goals.Add(new Goal { Name = "After upgrade", Description = "table exists" });
            await db.SaveChangesAsync();

            Assert.Equal(1, await db.Goals.AsNoTracking().CountAsync());
        }
        finally
        {
            TestDatabase.Delete(upgradePath);
        }
    }

    private ServiceProvider BuildProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContextFactory<ZoeDbContext>(options => options.UseSqlite($"Data Source={_databasePath}"));
        services.AddScoped<IEventStore, EventStoreRepository>();
        services.AddSingleton<IGoalRepository, SqliteGoalRepository>();
        services.AddSingleton<ISettingsRepository, SqliteSettingsRepository>();
        services.AddSingleton<IMemoryRepository, SqliteMemoryRepository>();
        services.AddSingleton<ISpanRepository, SqliteSpanRepository>();
        services.AddActivityClassifierForTests();
        services.AddScoped<ISpanService, SpanService>();
        services.AddScoped<IMemoryService, MemoryService>();
        return services.BuildServiceProvider();
    }
}
