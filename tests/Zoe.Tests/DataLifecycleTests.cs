using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Zoe.Application.Interfaces;
using Zoe.Application.Services;
using Zoe.Application.Time;
using Zoe.Domain.Entities;
using Zoe.Domain.Enums;
using Zoe.Domain.ValueObjects;
using Zoe.Infrastructure;
using Zoe.Infrastructure.DependencyInjection;
using Zoe.Infrastructure.Persistence;
using Zoe.Infrastructure.Services;
using ActivityEvent = Zoe.Domain.Entities.ActivityEvent;

namespace Zoe.Tests;

/// <summary>A fact that only runs on Windows (for DPAPI and other Windows-only APIs).</summary>
public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows())
        {
            Skip = "Needs Windows.";
        }
    }
}

internal sealed class LifecycleDatabase : IAsyncDisposable
{
    private LifecycleDatabase(string path, ServiceProvider provider)
    {
        Path = path;
        Provider = provider;
    }

    public string Path { get; }

    public ServiceProvider Provider { get; }

    public static async Task<LifecycleDatabase> CreateAsync(TimeProvider clock)
    {
        var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"zoe-lifecycle-{Guid.NewGuid():N}.db");
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:ZoeDatabase"] = $"Data Source={path}"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(clock);
        services.AddZoeInfrastructure(configuration);
        var provider = services.BuildServiceProvider();
        await provider.MigrateZoeDatabaseAsync();
        return new LifecycleDatabase(path, provider);
    }

    public T Get<T>() where T : notnull => Provider.GetRequiredService<T>();

    public async Task<T> InScopeAsync<T>(Func<IServiceProvider, Task<T>> action)
    {
        await using var scope = Provider.CreateAsyncScope();
        return await action(scope.ServiceProvider);
    }

    public Task InScopeAsync(Func<IServiceProvider, Task> action) =>
        InScopeAsync<bool>(async services =>
        {
            await action(services);
            return true;
        });

    // Every row of every table (except the migrations history), as text, for whole-database comparisons.
    public async Task<SortedDictionary<string, List<string>>> DumpAsync()
    {
        var dump = new SortedDictionary<string, List<string>>(StringComparer.Ordinal);
        await using var connection = new SqliteConnection($"Data Source={Path};Pooling=False");
        await connection.OpenAsync();

        var tables = new List<string>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' AND name <> '__EFMigrationsHistory';";
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                tables.Add(reader.GetString(0));
            }
        }

        foreach (var table in tables)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT * FROM \"{table}\";";
            await using var reader = await command.ExecuteReaderAsync();
            var rows = new List<string>();
            while (await reader.ReadAsync())
            {
                var row = new StringBuilder();
                for (var i = 0; i < reader.FieldCount; i++)
                {
                    var value = reader.IsDBNull(i) ? "NULL" : Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture);
                    row.Append(reader.GetName(i)).Append('=').Append(value).Append('|');
                }

                rows.Add(row.ToString());
            }

            rows.Sort(StringComparer.Ordinal);
            dump[table] = rows;
        }

        return dump;
    }

    public async ValueTask DisposeAsync()
    {
        await Provider.DisposeAsync();
        TestDatabase.Delete(Path);
    }
}

public class DataCompactionTests : IAsyncLifetime
{
    private static readonly TimeZoneInfo Zone = LocalDayTests.CreateDstZone();
    private static readonly DateOnly Today = new(2026, 6, 15);

    private readonly FakeTimeProvider _clock = new();
    private LifecycleDatabase _db = null!;

    public async Task InitializeAsync()
    {
        _clock.SetLocalTimeZone(Zone);
        _clock.SetUtcNow(LocalDay.At(Today, new TimeOnly(12, 0), Zone));
        _db = await LifecycleDatabase.CreateAsync(_clock);
    }

    public async Task DisposeAsync() => await _db.DisposeAsync();

    [Fact]
    public async Task Compaction_KeepsSpansAndStatsForCompactedDays_AndDropsOnlyTheirRawWindowAndIdleEvents()
    {
        await SaveSettingsAsync(new UserSettings { RawEventRetentionDays = 30 });
        var oldDay = Today.AddDays(-40);
        var olderDay = Today.AddDays(-35);
        var recentDay = Today.AddDays(-10);
        var session = Guid.NewGuid();

        // Old day: work, a distraction, idle, and a window left open across midnight into the next day.
        await AppendAsync(
            Window("Code", "main.cs", At(oldDay, 9, 0), session),
            Window("Steam", "Store", At(oldDay, 10, 0), session),
            Idle(EventType.IdleStarted, At(oldDay, 10, 30), session, idleSince: At(oldDay, 10, 28)),
            Idle(EventType.IdleEnded, At(oldDay, 11, 0), session),
            Window("Code", "late night", At(oldDay, 23, 30), session),
            Window("chrome", "Pull requests · GitHub", At(oldDay.AddDays(1), 0, 45), session),
            Stopped(At(oldDay.AddDays(1), 1, 30), session),
            Window("devenv", "Solution", At(olderDay, 14, 0), session),
            Power(EventType.SystemSuspended, At(olderDay, 15, 0)),
            Power(EventType.SystemResumed, At(olderDay, 16, 0)),
            Stopped(At(olderDay, 16, 30), session),
            Window("Code", "recent", At(recentDay, 9, 0), session),
            Stopped(At(recentDay, 10, 0), session),
            ActivityEvent.Create(EventType.GoalUpdated, "GoalService", timestamp: At(oldDay, 12, 0)));

        var days = new[] { oldDay, oldDay.AddDays(1), olderDay, recentDay };
        var before = await SnapshotAsync(days);

        await new DataCompactionService(
                _db.Get<IServiceScopeFactory>(),
                _clock,
                NullLogger<DataCompactionService>.Instance)
            .RunOnceAsync();

        Assert.Equal(before, await SnapshotAsync(days));

        var remaining = await _db.InScopeAsync(services =>
            services.GetRequiredService<IEventStore>().GetByTimeRangeAsync(At(oldDay, 0, 0), At(Today, 23, 0)));
        var compactable = DataCompactionService.CompactedTypes.ToHashSet();
        Assert.DoesNotContain(remaining, e => compactable.Contains(e.Type) && LocalDay.Of(e.Timestamp, Zone) <= Today.AddDays(-31));
        Assert.Contains(remaining, e => e.Type == EventType.WindowChanged && LocalDay.Of(e.Timestamp, Zone) == recentDay);
        Assert.Contains(remaining, e => e.Type == EventType.GoalUpdated);
        Assert.Equal(3, remaining.Count(e => e.Type == EventType.MonitoringStopped));

        var settings = await _db.Get<ISettingsRepository>().GetAsync();
        Assert.Equal(Today.AddDays(-31), settings!.CompactedThrough);
        Assert.Equal(_clock.GetUtcNow(), settings.LastVacuumAt);
        Assert.Equal(30, settings.RawEventRetentionDays);

        // A rebuild (after a rule change, say) can't touch compacted days: their raw events are gone.
        await _db.InScopeAsync(services => services.GetRequiredService<ISpanService>().RebuildAsync(oldDay, Today));
        Assert.Equal(before, await SnapshotAsync(days));
    }

    [Fact]
    public async Task Compaction_PicksUpWhereItLeftOff_AndVacuumsAboutMonthly()
    {
        await SaveSettingsAsync(new UserSettings { RawEventRetentionDays = 30 });
        var session = Guid.NewGuid();
        await AppendAsync(
            Window("Code", "a", At(Today.AddDays(-31), 9, 0), session),
            Stopped(At(Today.AddDays(-31), 10, 0), session),
            Window("Code", "b", At(Today.AddDays(-30), 9, 0), session),
            Stopped(At(Today.AddDays(-30), 10, 0), session));
        var service = new DataCompactionService(_db.Get<IServiceScopeFactory>(), _clock, NullLogger<DataCompactionService>.Instance);

        await service.RunOnceAsync();
        var first = await _db.Get<ISettingsRepository>().GetAsync();
        Assert.Equal(Today.AddDays(-31), first!.CompactedThrough);
        var vacuumedAt = first.LastVacuumAt;

        _clock.Advance(TimeSpan.FromDays(1));
        await service.RunOnceAsync();

        var second = await _db.Get<ISettingsRepository>().GetAsync();
        Assert.Equal(Today.AddDays(-30), second!.CompactedThrough);
        Assert.Equal(vacuumedAt, second.LastVacuumAt);
        Assert.Single(await _db.Get<ISpanRepository>().GetByDateAsync(Today.AddDays(-30)));

        _clock.Advance(DataCompactionService.VacuumInterval);
        await service.RunOnceAsync();
        Assert.Equal(_clock.GetUtcNow(), (await _db.Get<ISettingsRepository>().GetAsync())!.LastVacuumAt);
    }

    [Fact]
    public async Task Compaction_WithRetentionZero_KeepsEverything()
    {
        await SaveSettingsAsync(new UserSettings { RawEventRetentionDays = 0 });
        var session = Guid.NewGuid();
        await AppendAsync(Window("Code", "ancient", At(Today.AddDays(-400), 9, 0), session));

        await new DataCompactionService(_db.Get<IServiceScopeFactory>(), _clock, NullLogger<DataCompactionService>.Instance)
            .RunOnceAsync();

        var events = await _db.InScopeAsync(services =>
            services.GetRequiredService<IEventStore>().GetByTypeAsync(EventType.WindowChanged));
        Assert.Single(events);
        Assert.Null((await _db.Get<ISettingsRepository>().GetAsync())!.CompactedThrough);
    }

    private async Task<string> SnapshotAsync(IEnumerable<DateOnly> days)
    {
        var builder = new StringBuilder();
        await _db.InScopeAsync(async services =>
        {
            var spans = services.GetRequiredService<ISpanService>();
            var stats = services.GetRequiredService<IStatisticsService>();
            foreach (var day in days)
            {
                builder.AppendLine($"== {day}");
                foreach (var span in await spans.GetSpansAsync(day))
                {
                    builder.AppendLine($"{span.Kind} {span.Application} {span.WindowTitle} {span.Category} {span.Start.UtcDateTime:O} {span.End.UtcDateTime:O}");
                }

                var summary = await stats.GetDailySummaryAsync(day);
                builder.AppendLine($"active {summary.TotalActiveTime} idle {summary.TotalIdleTime} focus {summary.FocusTime} align {summary.GoalAlignmentPercent}");
            }
        });

        return builder.ToString();
    }

    private Task SaveSettingsAsync(UserSettings settings) => _db.Get<ISettingsRepository>().SaveAsync(settings);

    private async Task AppendAsync(params ActivityEvent[] events)
    {
        await _db.InScopeAsync(async services =>
        {
            var store = services.GetRequiredService<IEventStore>();
            foreach (var activityEvent in events)
            {
                await store.AppendAsync(activityEvent);
            }
        });
    }

    private static DateTimeOffset At(DateOnly day, int hour, int minute) => LocalDay.At(day, new TimeOnly(hour, minute), Zone);

    private static ActivityEvent Window(string app, string title, DateTimeOffset at, Guid session) =>
        ActivityEvent.Create(
            EventType.WindowChanged,
            "WindowMonitor",
            EventPayload.FromDictionary(new Dictionary<string, string> { ["application"] = app, ["windowTitle"] = title }),
            sessionId: session,
            timestamp: at);

    private static ActivityEvent Idle(EventType type, DateTimeOffset at, Guid session, DateTimeOffset? idleSince = null) =>
        ActivityEvent.Create(
            type,
            "IdleMonitor",
            idleSince is null
                ? EventPayload.Empty
                : EventPayload.FromDictionary(new Dictionary<string, string> { ["idleSince"] = idleSince.Value.ToString("O") }),
            sessionId: session,
            timestamp: at);

    private static ActivityEvent Power(EventType type, DateTimeOffset at) =>
        ActivityEvent.Create(type, "PowerEventsMonitor", timestamp: at);

    private static ActivityEvent Stopped(DateTimeOffset at, Guid session) =>
        ActivityEvent.Create(
            EventType.MonitoringStopped,
            "MonitoringService",
            EventPayload.FromDictionary(new Dictionary<string, string> { ["sessionId"] = session.ToString() }),
            sessionId: session,
            timestamp: at);
}

public class DataExportImportTests : IAsyncLifetime
{
    private const string Password = "correct horse battery staple";

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 6, 15, 10, 0, 0, TimeSpan.Zero));
    private readonly string _exportPath = Path.Combine(Path.GetTempPath(), $"zoe-export-{Guid.NewGuid():N}.json");
    private LifecycleDatabase _source = null!;
    private LifecycleDatabase _target = null!;

    public async Task InitializeAsync()
    {
        _source = await LifecycleDatabase.CreateAsync(_clock);
        _target = await LifecycleDatabase.CreateAsync(_clock);
        await FillEveryTableAsync(_source);
    }

    public async Task DisposeAsync()
    {
        await _source.DisposeAsync();
        await _target.DisposeAsync();
        File.Delete(_exportPath);
    }

    [Fact]
    public async Task ExportThenImportIntoAnEmptyDatabase_ReproducesEveryTable()
    {
        var expected = await _source.DumpAsync();
        Assert.All(expected, table => Assert.NotEmpty(table.Value));

        var latestMigration = await _source.InScopeAsync(async services =>
            (await services.GetRequiredService<ZoeDbContext>().Database.GetAppliedMigrationsAsync()).Last());
        await _source.InScopeAsync(services => services.GetRequiredService<IDataExportService>().ExportAsync(_exportPath, null));
        var json = await File.ReadAllTextAsync(_exportPath);
        Assert.Contains("\"format\": \"zoe-export\"", json);
        Assert.Contains($"\"schemaVersion\": \"{latestMigration}\"", json);

        Assert.True(await _target.InScopeAsync(services => services.GetRequiredService<IDataExportService>().IsDatabaseEmptyAsync()));
        await _target.InScopeAsync(services => services.GetRequiredService<IDataExportService>().ImportAsync(_exportPath, null));

        Assert.Equal(expected, await _target.DumpAsync());
        Assert.False(await _target.InScopeAsync(services => services.GetRequiredService<IDataExportService>().IsDatabaseEmptyAsync()));

        // The imported rules are what the classifier now uses.
        Assert.Equal(ActivityCategory.Communication, _target.Get<IActivityClassifier>().Classify("Slack", null).Category);
    }

    [Fact]
    public async Task Import_RefusesADatabaseThatAlreadyHasData()
    {
        await _source.InScopeAsync(services => services.GetRequiredService<IDataExportService>().ExportAsync(_exportPath, null));
        var before = await _source.DumpAsync();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _source.InScopeAsync(services => services.GetRequiredService<IDataExportService>().ImportAsync(_exportPath, null)));

        Assert.Contains("empty", error.Message);
        Assert.Equal(before, await _source.DumpAsync());
    }

    [Fact]
    public async Task Import_RefusesAnExportFromANewerSchema()
    {
        await _source.InScopeAsync(services => services.GetRequiredService<IDataExportService>().ExportAsync(_exportPath, null));
        var json = await File.ReadAllTextAsync(_exportPath);
        var newer = System.Text.RegularExpressions.Regex.Replace(json, "\"schemaVersion\": \"[^\"]+\"", "\"schemaVersion\": \"29991231000000_FromTheFuture\"");
        await File.WriteAllTextAsync(_exportPath, newer);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _target.InScopeAsync(services => services.GetRequiredService<IDataExportService>().ImportAsync(_exportPath, null)));
        Assert.Contains("newer version", error.Message);
    }

    [Fact]
    public async Task PasswordProtectedExport_CannotBeReadWithoutThePassword()
    {
        await _source.InScopeAsync(services => services.GetRequiredService<IDataExportService>().ExportAsync(_exportPath, Password));

        var bytes = await File.ReadAllBytesAsync(_exportPath);
        Assert.True(DataExportService.IsEncrypted(bytes));
        var asText = Encoding.UTF8.GetString(bytes);
        Assert.DoesNotContain("Learn Spanish", asText);
        Assert.DoesNotContain("zoe-export", asText);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _target.InScopeAsync(s => s.GetRequiredService<IDataExportService>().ImportAsync(_exportPath, null)));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _target.InScopeAsync(s => s.GetRequiredService<IDataExportService>().ImportAsync(_exportPath, "wrong password")));
        Assert.True(await _target.InScopeAsync(s => s.GetRequiredService<IDataExportService>().IsDatabaseEmptyAsync()));

        await _target.InScopeAsync(s => s.GetRequiredService<IDataExportService>().ImportAsync(_exportPath, Password));
        Assert.Equal(await _source.DumpAsync(), await _target.DumpAsync());
    }

    [Fact]
    public void Encryption_DetectsTampering()
    {
        var sealedBytes = DataExportService.Encrypt("{\"a\":1}"u8.ToArray(), Password);
        Assert.Equal("{\"a\":1}", Encoding.UTF8.GetString(DataExportService.Decrypt(sealedBytes, Password)));

        sealedBytes[^1] ^= 0x01;
        Assert.Throws<InvalidOperationException>(() => DataExportService.Decrypt(sealedBytes, Password));
    }

    private async Task FillEveryTableAsync(LifecycleDatabase db)
    {
        var day = new DateOnly(2026, 6, 10);
        var session = Guid.NewGuid();
        var goal = new Goal { Name = "Learn Spanish", Why = "Travel", Priority = 1, CreatedAt = _clock.GetUtcNow() };

        await db.InScopeAsync(async services =>
        {
            var events = services.GetRequiredService<IEventStore>();
            await events.AppendAsync(ActivityEvent.Create(
                EventType.WindowChanged,
                "WindowMonitor",
                EventPayload.FromDictionary(new Dictionary<string, string> { ["application"] = "Slack", ["windowTitle"] = "general" }),
                sessionId: session,
                timestamp: new DateTimeOffset(2026, 6, 10, 9, 0, 0, TimeSpan.Zero)));
            await events.AppendAsync(ActivityEvent.Create(
                EventType.MonitoringStopped,
                "MonitoringService",
                sessionId: session,
                timestamp: new DateTimeOffset(2026, 6, 10, 10, 0, 0, TimeSpan.Zero)));

            await services.GetRequiredService<IGoalRepository>().AddAsync(goal);
            await services.GetRequiredService<ISettingsRepository>().SaveAsync(new UserSettings
            {
                LifeProfile = "Early riser",
                RawEventRetentionDays = 365,
                LastVacuumAt = _clock.GetUtcNow(),
                UpdatedAt = _clock.GetUtcNow()
            });
            var memoryRepo = services.GetRequiredService<IMemoryRepository>();
            await memoryRepo.AddAsync(new Memory
            {
                Category = "pattern",
                Statement = "Most focused in the morning",
                Evidence = ["stat:3h morning work"],
                Confidence = 0.75,
                CreatedAt = _clock.GetUtcNow(),
                LastConfirmedAt = _clock.GetUtcNow(),
                IsUserEdited = true
            });
            await memoryRepo.AddTombstoneAsync(new MemoryTombstone
            {
                StatementHash = MemoryStatementNormalizer.ComputeHash("Deleted memory statement"),
                DeletedAt = _clock.GetUtcNow()
            });
            await services.GetRequiredService<IReflectionService>().SaveAsync(day, ReflectionKind.Evening, "Good, steady day.", prompt: "How was today?");
            var commitments = services.GetRequiredService<ICommitmentService>();
            var commitment = await commitments.CreateAsync("Practise for 20 minutes", day, _clock.GetUtcNow(), CommitmentSource.Manual, goal.Id);
            await services.GetRequiredService<ICommitmentSuggestionRepository>().UpsertAsync(new CommitmentSuggestion
            {
                CommitmentId = commitment.Id,
                Suggestion = "Complete one 20-minute speaking drill",
                IfThen = "If I open email first, close it and start the timer.",
                CreatedAt = _clock.GetUtcNow()
            });
            await commitments.RecordOutcomeAsync(commitment.Id, CommitmentStatus.Kept, "Done");
            await services.GetRequiredService<IPrivacyRuleRepository>().AddAsync(new PrivacyRule
            {
                Kind = PrivacyRuleKind.TitleContains,
                Pattern = "bank",
                CreatedAt = _clock.GetUtcNow()
            });
            await services.GetRequiredService<IOutboundLogRepository>().AddAsync(new OutboundLogEntry
            {
                Id = Guid.NewGuid(),
                At = _clock.GetUtcNow(),
                Job = "DailyReflection",
                StablePrefix = "prefix",
                Prompt = "prompt",
                ResponseText = "response",
                Model = "claude-opus-5-5",
                InputTokens = 10,
                OutputTokens = 5,
                IsFallback = false
            });
            await services.GetRequiredService<IActivityRuleService>().AddAsync("Slack", null, ActivityCategory.Communication, goal.Id);
            await services.GetRequiredService<IActivityRuleService>().WhenRelabelledAsync();
            await services.GetRequiredService<ISpanOverrideRepository>().UpsertAsync(new SpanOverride
            {
                SpanStart = new DateTimeOffset(2026, 6, 10, 9, 0, 0, TimeSpan.Zero),
                Application = "Slack",
                Category = ActivityCategory.Work,
                GoalId = goal.Id,
                UpdatedAt = _clock.GetUtcNow()
            });
            var chatRepo = services.GetRequiredService<IChatRepository>();
            var conversation = await chatRepo.CreateConversationAsync(new ChatConversation
            {
                Title = "Sample chat",
                CreatedAt = _clock.GetUtcNow(),
                UpdatedAt = _clock.GetUtcNow()
            });
            await chatRepo.AddMessageAsync(new ChatMessage
            {
                ConversationId = conversation.Id,
                Role = ChatMessage.UserRole,
                Text = "How is my week going?",
                CreatedAt = _clock.GetUtcNow()
            });
            await services.GetRequiredService<ISpanService>().GetSpansAsync(day);
        });
    }
}

[Collection(ZoeDataDirectoryCollection.Name)]
public class BackupEncryptionAndRestoreTests
{
    [Fact]
    public async Task Restore_ReplacesTheLiveDatabaseWithAPlainBackup()
    {
        using var scope = new ZoeDataDirectoryScope();
        await using var live = await LiveDatabaseAsync();
        await AddGoalAsync(live, "Before the backup");

        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 3, 15, 9, 30, 0, TimeSpan.Zero));
        await new DatabaseBackupService(clock, NullLogger<DatabaseBackupService>.Instance, PlainBackupProtector.Instance).RunOnceAsync();
        await AddGoalAsync(live, "After the backup");

        var restore = new DatabaseRestoreService(
            live.GetRequiredService<IDbContextFactory<ZoeDbContext>>(),
            PlainBackupProtector.Instance,
            NullLogger<DatabaseRestoreService>.Instance);
        var backup = Assert.Single(restore.GetBackups());
        Assert.False(backup.IsEncrypted);
        Assert.Equal(new DateTimeOffset(2026, 3, 15, 9, 30, 0, TimeSpan.Zero), backup.CreatedAt);

        await restore.RestoreAsync(backup.Path);

        var goals = await live.GetRequiredService<IGoalRepository>().GetAllAsync();
        Assert.Equal(["Before the backup"], goals.Select(goal => goal.Name));
    }

    [Fact]
    public async Task Restore_RejectsAFileThatIsNotAZoeDatabase()
    {
        using var scope = new ZoeDataDirectoryScope();
        await using var live = await LiveDatabaseAsync();
        var bogus = Path.Combine(ZoePaths.BackupsDirectory, "zoe-20260101-0000.db");
        await File.WriteAllTextAsync(bogus, "not a database");

        var restore = new DatabaseRestoreService(
            live.GetRequiredService<IDbContextFactory<ZoeDbContext>>(),
            PlainBackupProtector.Instance,
            NullLogger<DatabaseRestoreService>.Instance);

        await Assert.ThrowsAsync<InvalidDataException>(() => restore.RestoreAsync(bogus));
    }

    [WindowsFact]
    public async Task DpapiBackup_IsEncryptedAndRoundTripsThroughRestore()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var scope = new ZoeDataDirectoryScope();
        await using var live = await LiveDatabaseAsync();
        await AddGoalAsync(live, "Encrypted at rest");

        var protector = new DpapiBackupProtector();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 3, 15, 9, 30, 0, TimeSpan.Zero));
        await new DatabaseBackupService(clock, NullLogger<DatabaseBackupService>.Instance, protector).RunOnceAsync();

        var backupPath = Assert.Single(Directory.GetFiles(ZoePaths.BackupsDirectory));
        Assert.Equal("zoe-20260315-0930.db.dpapi", Path.GetFileName(backupPath));
        var encrypted = await File.ReadAllBytesAsync(backupPath);
        Assert.False(encrypted.AsSpan().StartsWith("SQLite format 3"u8));
        Assert.True(protector.Unprotect(encrypted).AsSpan().StartsWith("SQLite format 3"u8));

        await AddGoalAsync(live, "Lost on restore");
        var restore = new DatabaseRestoreService(
            live.GetRequiredService<IDbContextFactory<ZoeDbContext>>(),
            protector,
            NullLogger<DatabaseRestoreService>.Instance);
        Assert.True(Assert.Single(restore.GetBackups()).IsEncrypted);

        await restore.RestoreAsync(backupPath);

        var goals = await live.GetRequiredService<IGoalRepository>().GetAllAsync();
        Assert.Equal(["Encrypted at rest"], goals.Select(goal => goal.Name));
    }

    [Fact]
    public void ForCurrentPlatform_UsesDpapiOnlyOnWindows()
    {
        var protector = BackupProtectors.ForCurrentPlatform();

        Assert.Equal(OperatingSystem.IsWindows(), protector.IsEncrypting);
        Assert.Equal(OperatingSystem.IsWindows() ? ".db.dpapi" : ".db", protector.Extension);
    }

    private static async Task<ServiceProvider> LiveDatabaseAsync()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddZoeInfrastructure(new ConfigurationBuilder().Build());
        var provider = services.BuildServiceProvider();
        await provider.MigrateZoeDatabaseAsync();
        return provider;
    }

    private static Task AddGoalAsync(IServiceProvider provider, string name) =>
        provider.GetRequiredService<IGoalRepository>().AddAsync(new Goal { Name = name, Priority = 1 });
}

public class DataLifecycleSettingsTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(30)]
    [InlineData(180)]
    [InlineData(3650)]
    public void Apply_AcceptsZeroOrThirtyToTenYears(int days)
    {
        var updated = UserSettingsEditor.Apply(new UserSettings(), new SettingsEdits { RawEventRetentionDays = days });

        Assert.Equal(days, updated.RawEventRetentionDays);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(1)]
    [InlineData(29)]
    [InlineData(3651)]
    public void Apply_RejectsOtherRetentionValues(int days)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            UserSettingsEditor.Apply(new UserSettings(), new SettingsEdits { RawEventRetentionDays = days }));
    }

    [Fact]
    public void Apply_KeepsCompactionStateThatTheFormDoesNotEdit()
    {
        var current = new UserSettings
        {
            RawEventRetentionDays = 90,
            CompactedThrough = new DateOnly(2026, 1, 31),
            LastVacuumAt = new DateTimeOffset(2026, 2, 1, 3, 0, 0, TimeSpan.Zero)
        };

        var updated = UserSettingsEditor.Apply(current, new SettingsEdits { LifeProfile = "Changed" });

        Assert.Equal(90, updated.RawEventRetentionDays);
        Assert.Equal(current.CompactedThrough, updated.CompactedThrough);
        Assert.Equal(current.LastVacuumAt, updated.LastVacuumAt);
    }

    [Theory]
    [InlineData("", true, null)]
    [InlineData("0", true, 0)]
    [InlineData(" 365 ", true, 365)]
    [InlineData("12", false, null)]
    [InlineData("forever", false, null)]
    public void TryBuildEdits_ParsesTheRetentionField(string text, bool ok, int? expected)
    {
        var input = new SettingsFormInput(true, true, string.Empty, "09:00", "17:00", "15", "3", string.Empty, string.Empty, text);

        Assert.Equal(ok, UserSettingsEditor.TryBuildEdits(input, out var edits, out _));
        if (ok)
        {
            Assert.Equal(expected, edits!.RawEventRetentionDays);
        }
    }

    [Fact]
    public void NewSettings_KeepRawEventsFor180Days()
    {
        Assert.Equal(180, new UserSettings().RawEventRetentionDays);
    }
}
