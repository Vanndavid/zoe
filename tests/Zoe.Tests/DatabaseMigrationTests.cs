using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Domain.ValueObjects;
using Zoe.Infrastructure.DependencyInjection;
using Zoe.Infrastructure.Persistence;
using Zoe.Infrastructure.Services;

namespace Zoe.Tests;

public class DatabaseMigrationTests : IDisposable
{
    private readonly List<string> _databasePaths = [];

    public void Dispose()
    {
        foreach (var path in _databasePaths)
        {
            TestDatabase.Delete(path);
        }
    }

    [Fact]
    public async Task MigrateZoeDatabaseAsync_FreshDatabase_AppliesBaselineWithSameTablesAndIndexes()
    {
        var migratedPath = CreateTempDatabasePath("fresh");
        var legacyPath = CreateTempDatabasePath("legacy-ref");

        await ExecuteSqlFileAsync(legacyPath, GetLegacySchemaPath());

        await using var provider = BuildProvider(migratedPath);

        using (var baselineScope = provider.CreateScope())
        {
            var baselineDb = baselineScope.ServiceProvider.GetRequiredService<ZoeDbContext>();
            var baselineMigration = baselineDb.Database.GetMigrations().Single(m => m.EndsWith("_Baseline", StringComparison.Ordinal));
            await baselineDb.Database.GetService<IMigrator>().MigrateAsync(baselineMigration);

            var legacyTables = await GetSqliteObjectsAsync(legacyPath, "table");
            var baselineTables = (await GetSqliteObjectsAsync(migratedPath, "table"))
                .Where(name => name != "__EFMigrationsHistory")
                .ToList();

            Assert.Equal(legacyTables, baselineTables);

            var legacyIndexes = await GetSqliteObjectsAsync(legacyPath, "index");
            var baselineIndexes = await GetSqliteObjectsAsync(migratedPath, "index");

            Assert.Equal(legacyIndexes, baselineIndexes);
        }

        await provider.MigrateZoeDatabaseAsync();

        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ZoeDbContext>();
        var applied = (await db.Database.GetAppliedMigrationsAsync()).ToList();
        var pending = (await db.Database.GetPendingMigrationsAsync()).ToList();

        Assert.True(applied.Count >= 8);
        Assert.EndsWith("_Baseline", applied[0]);
        Assert.Contains(applied, m => m.EndsWith("_AddReflections", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddCommitments", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_ExtendGoals", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddCheckInSettings", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddNudgeAndQuietHoursSettings", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddActivitySpans", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddPrivacy", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddMonthlyBudget", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddSpanOverrides", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddCoachTone", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddCommitmentSuggestions", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_MemoryV2", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddWeeklyReviewSettings", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddNudgeEffectivenessSettings", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddPeriodReviewSettings", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddChat", StringComparison.Ordinal));
        Assert.Empty(pending);

        var migratedTables = await GetSqliteObjectsAsync(migratedPath, "table");
        Assert.Contains("Reflections", migratedTables);
        Assert.Contains("Commitments", migratedTables);
        Assert.Contains("CommitmentSuggestions", migratedTables);
        Assert.Contains("ActivitySpans", migratedTables);
        Assert.Contains("PrivacyRules", migratedTables);
        Assert.Contains("OutboundLog", migratedTables);
        Assert.Contains("SpanOverrides", migratedTables);
        Assert.Contains("MemoryTombstones", migratedTables);
        Assert.Contains("ChatConversations", migratedTables);
        Assert.Contains("ChatMessages", migratedTables);

        var migratedIndexes = await GetSqliteObjectsAsync(migratedPath, "index");
        Assert.Contains("IX_Reflections_LocalDate", migratedIndexes);
        Assert.Contains("IX_Reflections_Kind", migratedIndexes);
        Assert.Contains("IX_Commitments_LocalDate", migratedIndexes);
        Assert.Contains("IX_Commitments_Status", migratedIndexes);
        Assert.Contains("IX_ActivitySpans_LocalDate", migratedIndexes);
        Assert.Contains("IX_OutboundLog_At", migratedIndexes);
        Assert.Contains("IX_PrivacyRules_Kind_Pattern", migratedIndexes);
        Assert.Contains("IX_SpanOverrides_SpanStart", migratedIndexes);
        Assert.Contains("IX_MemoryTombstones_StatementHash", migratedIndexes);
        Assert.Equal(7, await db.PrivacyRules.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task MigrateZoeDatabaseAsync_ExistingLegacyDatabase_AdoptsWithoutLosingData()
    {
        var databasePath = CreateTempDatabasePath("adopt-full");
        await ExecuteSqlFileAsync(databasePath, GetLegacySchemaPath());

        var eventId = Guid.NewGuid();
        var goalId = Guid.NewGuid();
        var settingsId = Guid.NewGuid();
        var memoryId = Guid.NewGuid();
        var timestamp = new DateTimeOffset(2026, 3, 10, 9, 30, 0, TimeSpan.Zero);

        await using (var seedContext = CreateDbContext(databasePath))
        {
            seedContext.ActivityEvents.Add(ActivityEventRecord.FromDomain(new ActivityEvent
            {
                EventId = eventId,
                Type = EventType.WindowChanged,
                Source = "WindowMonitor",
                Payload = EventPayload.FromDictionary(new Dictionary<string, string>
                {
                    ["application"] = "devenv",
                    ["windowTitle"] = "Program.cs"
                }),
                Timestamp = timestamp
            }));

            await seedContext.SaveChangesAsync();
        }

        // Seed legacy Goals, UserSettings, and Memories rows directly because the pre-migration schema predates ExtendGoals, AddCheckInSettings, AddNudgeAndQuietHoursSettings, and MemoryV2.
        await using (var connection = new SqliteConnection($"Data Source={databasePath}"))
        {
            await connection.OpenAsync();
            await using (var memoryCmd = connection.CreateCommand())
            {
                memoryCmd.CommandText =
                    """
                    INSERT INTO "Memories" ("Id", "Category", "Summary", "RelevanceScore", "CreatedAt", "LastReferencedAt", "ReferenceCount")
                    VALUES ($id, $category, $summary, $relevance, $createdAt, NULL, 2);
                    """;
                memoryCmd.Parameters.AddWithValue("$id", memoryId.ToString().ToUpperInvariant());
                memoryCmd.Parameters.AddWithValue("$category", "FocusPattern");
                memoryCmd.Parameters.AddWithValue("$summary", "Works best in the morning");
                memoryCmd.Parameters.AddWithValue("$relevance", 0.85);
                memoryCmd.Parameters.AddWithValue("$createdAt", timestamp.UtcTicks);
                await memoryCmd.ExecuteNonQueryAsync();
            }

            await using (var goalCmd = connection.CreateCommand())
            {
                goalCmd.CommandText =
                    """
                    INSERT INTO "Goals" ("Id", "Name", "Description", "Priority", "IsActive", "CreatedAt", "CompletedAt")
                    VALUES ($id, $name, $description, $priority, $isActive, $createdAt, NULL);
                    """;
                goalCmd.Parameters.AddWithValue("$id", goalId.ToString().ToUpperInvariant());
                goalCmd.Parameters.AddWithValue("$name", "Ship migrations");
                goalCmd.Parameters.AddWithValue("$description", "Adopt existing SQLite schema");
                goalCmd.Parameters.AddWithValue("$priority", 1);
                goalCmd.Parameters.AddWithValue("$isActive", 1);
                goalCmd.Parameters.AddWithValue("$createdAt", timestamp.UtcTicks);
                await goalCmd.ExecuteNonQueryAsync();
            }

            await using (var settingsCmd = connection.CreateCommand())
            {
                settingsCmd.CommandText =
                    """
                    INSERT INTO "UserSettings" (
                        "Id", "MonitoringEnabled", "AutoStartWithWindows",
                        "WorkDayStart", "WorkDayEnd", "LifeProfile",
                        "InterventionCooldownMinutes", "UpdatedAt"
                    ) VALUES ($id, 1, 1, $workStart, $workEnd, $profile, 25, $updatedAt);
                    """;
                settingsCmd.Parameters.AddWithValue("$id", settingsId.ToString().ToUpperInvariant());
                settingsCmd.Parameters.AddWithValue("$workStart", new TimeOnly(9, 0).Ticks);
                settingsCmd.Parameters.AddWithValue("$workEnd", new TimeOnly(17, 30).Ticks);
                settingsCmd.Parameters.AddWithValue("$profile", "Software engineer");
                settingsCmd.Parameters.AddWithValue("$updatedAt", timestamp.UtcTicks);
                await settingsCmd.ExecuteNonQueryAsync();
            }
        }

        Assert.DoesNotContain("__EFMigrationsHistory", await GetSqliteObjectsAsync(databasePath, "table"));

        await using var provider = BuildProvider(databasePath);
        await provider.MigrateZoeDatabaseAsync();

        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ZoeDbContext>();

        var applied = (await db.Database.GetAppliedMigrationsAsync()).ToList();
        Assert.True(applied.Count >= 8);
        Assert.EndsWith("_Baseline", applied[0]);
        Assert.Contains(applied, m => m.EndsWith("_AddReflections", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddCommitments", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_ExtendGoals", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddCheckInSettings", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddNudgeAndQuietHoursSettings", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddActivitySpans", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddPrivacy", StringComparison.Ordinal));
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        Assert.Equal(7, await db.PrivacyRules.AsNoTracking().CountAsync());

        var storedEvent = Assert.Single(await db.ActivityEvents.AsNoTracking().ToListAsync());
        Assert.Equal(eventId, storedEvent.EventId);
        Assert.Equal("devenv", storedEvent.Payload.Get("application"));

        var storedGoal = Assert.Single(await db.Goals.AsNoTracking().ToListAsync());
        Assert.Equal(goalId, storedGoal.Id);
        Assert.Equal("Ship migrations", storedGoal.Name);
        Assert.Equal(string.Empty, storedGoal.Why);
        Assert.Equal(LifeArea.Other, storedGoal.LifeArea);
        Assert.Equal(GoalHorizon.Quarter, storedGoal.Horizon);
        Assert.Null(storedGoal.WeeklyHoursTarget);

        var storedSettings = Assert.Single(await db.UserSettings.AsNoTracking().ToListAsync());
        Assert.Equal(settingsId, storedSettings.Id);
        Assert.Equal("Software engineer", storedSettings.LifeProfile);
        Assert.Equal(25, storedSettings.InterventionCooldownMinutes);
        Assert.True(storedSettings.CheckInsEnabled);
        Assert.Equal(new TimeOnly(9, 0), storedSettings.MorningCheckInTime);
        Assert.Equal(new TimeOnly(18, 0), storedSettings.EveningCheckInTime);
        Assert.Equal(CheckInDays.Weekdays, storedSettings.CheckInDays);
        Assert.Equal(3, storedSettings.MaxInterventionsPerHour);
        Assert.Null(storedSettings.QuietHoursStart);
        Assert.Null(storedSettings.QuietHoursEnd);
        Assert.Equal(15m, storedSettings.MonthlyBudgetUsd);
        Assert.Equal(CoachTone.Straight, storedSettings.CoachTone);
        Assert.True(storedSettings.WeeklyReviewEnabled);
        Assert.Equal(DayOfWeek.Sunday, storedSettings.WeeklyReviewDay);
        Assert.Equal(new TimeOnly(17, 0), storedSettings.WeeklyReviewTime);
        Assert.True(storedSettings.MonthlyReviewEnabled);
        Assert.True(storedSettings.QuarterlyReviewEnabled);
        Assert.Null(storedSettings.NudgeBaselineRate);
        Assert.Null(storedSettings.NudgeBaselineWeek);
        Assert.Equal(0, storedSettings.NudgeThresholdOffset);

        var storedMemory = Assert.Single(await db.Memories.AsNoTracking().ToListAsync());
        Assert.Equal(memoryId, storedMemory.Id);
        Assert.Equal("FocusPattern", storedMemory.Category);
        Assert.Equal("Works best in the morning", storedMemory.Statement);
        Assert.Equal(0.85, storedMemory.Confidence, precision: 4);
        Assert.Equal(timestamp, storedMemory.LastConfirmedAt);
        Assert.Empty(storedMemory.Evidence);
        Assert.False(storedMemory.IsUserEdited);
        Assert.Equal(2, storedMemory.ReferenceCount);
    }

    [Fact]
    public async Task MigrateZoeDatabaseAsync_ActivityEventsOnlyDatabase_AdoptsAndCreatesMissingTables()
    {
        var databasePath = CreateTempDatabasePath("adopt-events-only");
        var eventId = Guid.NewGuid();
        var timestamp = new DateTimeOffset(2026, 3, 10, 8, 0, 0, TimeSpan.Zero);

        await using (var connection = new SqliteConnection($"Data Source={databasePath}"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText =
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
                """;
            await command.ExecuteNonQueryAsync();
        }

        await using (var seedContext = CreateDbContext(databasePath))
        {
            seedContext.ActivityEvents.Add(ActivityEventRecord.FromDomain(new ActivityEvent
            {
                EventId = eventId,
                Type = EventType.IdleStarted,
                Source = "IdleMonitor",
                Timestamp = timestamp
            }));
            await seedContext.SaveChangesAsync();
        }

        await using var provider = BuildProvider(databasePath);
        await provider.MigrateZoeDatabaseAsync();

        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ZoeDbContext>();

        var applied = (await db.Database.GetAppliedMigrationsAsync()).ToList();
        Assert.True(applied.Count >= 8);
        Assert.EndsWith("_Baseline", applied[0]);
        Assert.Contains(applied, m => m.EndsWith("_AddReflections", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddCommitments", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_ExtendGoals", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddCheckInSettings", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddNudgeAndQuietHoursSettings", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddActivitySpans", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddPrivacy", StringComparison.Ordinal));
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());

        var storedEvent = Assert.Single(await db.ActivityEvents.AsNoTracking().ToListAsync());
        Assert.Equal(eventId, storedEvent.EventId);

        db.Goals.Add(new Goal { Name = "Adopted goal", Description = "Created after adoption" });
        db.UserSettings.Add(new UserSettings { LifeProfile = "Adopted profile" });
        db.Memories.Add(new Memory
        {
            Category = "habit",
            Statement = "Adopted memory",
            Confidence = 0.75,
            CreatedAt = timestamp,
            LastConfirmedAt = timestamp
        });
        db.Reflections.Add(new Reflection
        {
            LocalDate = new DateOnly(2026, 3, 10),
            Kind = ReflectionKind.OneLine,
            Text = "Adopted reflection",
            CreatedAt = timestamp,
            UpdatedAt = timestamp
        });
        await db.SaveChangesAsync();

        Assert.Equal(1, await db.Goals.AsNoTracking().CountAsync());
        Assert.Equal(1, await db.UserSettings.AsNoTracking().CountAsync());
        Assert.Equal(1, await db.Memories.AsNoTracking().CountAsync());
        Assert.Equal(1, await db.Reflections.AsNoTracking().CountAsync());
    }

    [Fact]
    public async Task MigrateZoeDatabaseAsync_CalledTwice_IsNoOp()
    {
        var databasePath = CreateTempDatabasePath("idempotent");
        await using var provider = BuildProvider(databasePath);

        await provider.MigrateZoeDatabaseAsync();

        using (var seedScope = provider.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<ZoeDbContext>();
            db.Goals.Add(new Goal { Name = "Keep me", Description = "Survives second migrate" });
            await db.SaveChangesAsync();
        }

        await provider.MigrateZoeDatabaseAsync();

        using var verifyScope = provider.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<ZoeDbContext>();
        var applied = (await verifyDb.Database.GetAppliedMigrationsAsync()).ToList();

        Assert.True(applied.Count >= 8);
        Assert.EndsWith("_Baseline", applied[0]);
        Assert.Contains(applied, m => m.EndsWith("_AddReflections", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddCommitments", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_ExtendGoals", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddCheckInSettings", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddNudgeAndQuietHoursSettings", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddActivitySpans", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddPrivacy", StringComparison.Ordinal));
        Assert.Empty(await verifyDb.Database.GetPendingMigrationsAsync());
        var goal = Assert.Single(await verifyDb.Goals.AsNoTracking().ToListAsync());
        Assert.Equal("Keep me", goal.Name);
    }

    [Fact]
    public async Task DeleteAllDataAsync_RecreatesDatabaseUsingMigrations()
    {
        var databasePath = CreateTempDatabasePath("delete-all");
        await using var provider = BuildProvider(databasePath);
        await provider.MigrateZoeDatabaseAsync();

        using (var seedScope = provider.CreateScope())
        {
            var db = seedScope.ServiceProvider.GetRequiredService<ZoeDbContext>();
            db.Goals.Add(new Goal { Name = "Temporary goal" });
            await db.SaveChangesAsync();

            var exportService = new DataExportService(db);
            await exportService.DeleteAllDataAsync();
        }

        using var verifyScope = provider.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<ZoeDbContext>();

        var applied = (await verifyDb.Database.GetAppliedMigrationsAsync()).ToList();
        Assert.True(applied.Count >= 8);
        Assert.EndsWith("_Baseline", applied[0]);
        Assert.Contains(applied, m => m.EndsWith("_AddReflections", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddCommitments", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_ExtendGoals", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddCheckInSettings", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddNudgeAndQuietHoursSettings", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddActivitySpans", StringComparison.Ordinal));
        Assert.Contains(applied, m => m.EndsWith("_AddPrivacy", StringComparison.Ordinal));
        Assert.Empty(await verifyDb.Database.GetPendingMigrationsAsync());
        Assert.Empty(await verifyDb.Goals.AsNoTracking().ToListAsync());
        Assert.Equal(7, await verifyDb.PrivacyRules.AsNoTracking().CountAsync());
    }

    private string CreateTempDatabasePath(string label)
    {
        var path = Path.Combine(Path.GetTempPath(), $"zoe-migration-{label}-{Guid.NewGuid():N}.db");
        _databasePaths.Add(path);
        return path;
    }

    private static ServiceProvider BuildProvider(string databasePath)
    {
        var services = new ServiceCollection();
        services.AddDbContextFactory<ZoeDbContext>(options => options.UseSqlite($"Data Source={databasePath}"));
        return services.BuildServiceProvider();
    }

    private static ZoeDbContext CreateDbContext(string databasePath) =>
        new(new DbContextOptionsBuilder<ZoeDbContext>()
            .UseSqlite($"Data Source={databasePath}")
            .Options);

    private static string GetLegacySchemaPath() =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "legacy-schema.sql");

    private static async Task ExecuteSqlFileAsync(string databasePath, string sqlPath)
    {
        var sql = await File.ReadAllTextAsync(sqlPath);
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<List<string>> GetSqliteObjectsAsync(string databasePath, string objectType)
    {
        var names = new List<string>();
        await using var connection = new SqliteConnection($"Data Source={databasePath}");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText =
            """
            SELECT name
            FROM sqlite_master
            WHERE type = $type AND name NOT LIKE 'sqlite_%'
            ORDER BY name;
            """;
        command.Parameters.AddWithValue("$type", objectType);

        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }
}
