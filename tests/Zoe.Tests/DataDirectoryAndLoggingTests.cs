using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Zoe.Application.Interfaces;
using Zoe.Domain.Entities;
using Zoe.Infrastructure;
using Zoe.Infrastructure.DependencyInjection;
using Zoe.Infrastructure.Persistence;

namespace Zoe.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ZoeDataDirectoryCollection
{
    public const string Name = "ZoeDataDir";
}

internal sealed class ZoeDataDirectoryScope : IDisposable
{
    private const string EnvVarName = "ZOE_DATA_DIR";
    private readonly string? _previousValue;

    public ZoeDataDirectoryScope()
    {
        _previousValue = Environment.GetEnvironmentVariable(EnvVarName);
        DirectoryPath = Path.Combine(Path.GetTempPath(), $"zoe-data-{Guid.NewGuid():N}");
        Environment.SetEnvironmentVariable(EnvVarName, DirectoryPath);
    }

    public string DirectoryPath { get; }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(EnvVarName, _previousValue);
        SqliteConnection.ClearAllPools();

        if (Directory.Exists(DirectoryPath))
        {
            Directory.Delete(DirectoryPath, recursive: true);
        }
    }
}

[Collection(ZoeDataDirectoryCollection.Name)]
public class DataDirectoryAndLoggingTests
{
    [Fact]
    public void ZoePaths_UsesZoeDataDirAndCreatesDirectoriesOnFirstUse()
    {
        using var scope = new ZoeDataDirectoryScope();

        Assert.False(Directory.Exists(scope.DirectoryPath));

        var dataDirectory = ZoePaths.DataDirectory;
        var databasePath = ZoePaths.DatabasePath;
        var logsDirectory = ZoePaths.LogsDirectory;
        var backupsDirectory = ZoePaths.BackupsDirectory;

        Assert.Equal(scope.DirectoryPath, dataDirectory);
        Assert.Equal(Path.Combine(scope.DirectoryPath, "zoe.db"), databasePath);
        Assert.Equal(Path.Combine(scope.DirectoryPath, "logs"), logsDirectory);
        Assert.Equal(Path.Combine(scope.DirectoryPath, "backups"), backupsDirectory);

        Assert.True(Directory.Exists(dataDirectory));
        Assert.True(Directory.Exists(logsDirectory));
        Assert.True(Directory.Exists(backupsDirectory));
    }

    [Fact]
    public void ZoePaths_FallsBackToLocalApplicationDataZoeWhenUnset()
    {
        var previous = Environment.GetEnvironmentVariable("ZOE_DATA_DIR");
        try
        {
            Environment.SetEnvironmentVariable("ZOE_DATA_DIR", null);
            var expected = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Zoe");

            Assert.Equal(expected, ZoePaths.DataDirectory);
            Assert.Equal(Path.Combine(expected, "zoe.db"), ZoePaths.DatabasePath);
        }
        finally
        {
            Environment.SetEnvironmentVariable("ZOE_DATA_DIR", previous);
        }
    }

    [Fact]
    public async Task AddZoeInfrastructure_WithoutConnectionString_CreatesDatabaseAtZoePathsDatabasePath()
    {
        using var scope = new ZoeDataDirectoryScope();
        var configuration = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddZoeInfrastructure(configuration);

        await using (var provider = services.BuildServiceProvider())
        {
            await provider.MigrateZoeDatabaseAsync();

            var goals = provider.GetRequiredService<IGoalRepository>();
            await goals.AddAsync(new Goal
            {
                Name = "Fixed data home",
                Description = "Stored in ZoePaths.DatabasePath",
                Priority = 1
            });
        }

        Assert.True(File.Exists(ZoePaths.DatabasePath));
        Assert.StartsWith(scope.DirectoryPath, ZoePaths.DatabasePath, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AddZoeInfrastructure_WithConfiguredConnectionString_UsesConfiguredDatabasePath()
    {
        using var scope = new ZoeDataDirectoryScope();
        var customPath = Path.Combine(scope.DirectoryPath, "custom.db");
        Directory.CreateDirectory(scope.DirectoryPath);

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:ZoeDatabase"] = $"Data Source={customPath}"
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddZoeInfrastructure(configuration);

        await using (var provider = services.BuildServiceProvider())
        {
            await provider.MigrateZoeDatabaseAsync();
        }

        Assert.True(File.Exists(customPath));
        Assert.False(File.Exists(ZoePaths.DatabasePath));
    }

    [Fact]
    public void AddZoeLogging_WritesLogFilesToLogsDirectory()
    {
        using var scope = new ZoeDataDirectoryScope();
        var services = new ServiceCollection();
        services.AddZoeLogging();

        using (var provider = services.BuildServiceProvider())
        {
            var logger = provider.GetRequiredService<ILogger<DataDirectoryAndLoggingTests>>();
            logger.LogInformation("Issue 4 file logging verification");
        }

        var logFiles = Directory.GetFiles(ZoePaths.LogsDirectory, "zoe-*.log");
        var logFile = Assert.Single(logFiles);
        var content = File.ReadAllText(logFile);
        Assert.Contains("Issue 4 file logging verification", content);
    }

    [Fact]
    public void AppSettings_HostUsesDedicatedDatabaseAndUiHasNoConnectionString()
    {
        var repoRoot = FindRepoRoot();

        var hostConfig = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(repoRoot, "src", "Zoe.Host", "appsettings.json"), optional: false)
            .Build();
        Assert.Equal("Data Source=zoe-host.db", hostConfig.GetConnectionString("ZoeDatabase"));

        var uiConfig = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(repoRoot, "src", "Zoe.UI", "appsettings.json"), optional: false)
            .Build();
        Assert.Null(uiConfig.GetConnectionString("ZoeDatabase"));
    }

    [Fact]
    public void LegacyDatabaseMover_CopiesLegacyDatabaseOnceAndRenamesOriginalToMoved()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"zoe-move-{Guid.NewGuid():N}");
        try
        {
            var workingDir = Path.Combine(tempRoot, "working");
            var baseDir = Path.Combine(tempRoot, "base");
            var targetDir = Path.Combine(tempRoot, "data");
            Directory.CreateDirectory(workingDir);
            Directory.CreateDirectory(baseDir);

            var legacyPath = Path.Combine(workingDir, "zoe.db");
            var targetPath = Path.Combine(targetDir, "zoe.db");
            var expectedBytes = "legacy-sqlite-content"u8.ToArray();
            File.WriteAllBytes(legacyPath, expectedBytes);

            var logger = new CapturingLogger<LegacyDatabaseMover>();
            var mover = new LegacyDatabaseMover(logger);

            var movedFirst = mover.MoveIfNeeded(targetPath, [workingDir, baseDir]);

            Assert.True(movedFirst);
            Assert.True(File.Exists(targetPath));
            Assert.Equal(expectedBytes, File.ReadAllBytes(targetPath));
            Assert.False(File.Exists(legacyPath));
            Assert.True(File.Exists(Path.Combine(workingDir, "zoe.db.moved")));
            Assert.Single(logger.Messages);

            // A second run does not copy again even if another legacy file appears.
            File.WriteAllBytes(Path.Combine(baseDir, "zoe.db"), "other-content"u8.ToArray());
            var movedSecond = mover.MoveIfNeeded(targetPath, [workingDir, baseDir]);

            Assert.False(movedSecond);
            Assert.Equal(expectedBytes, File.ReadAllBytes(targetPath));
            Assert.True(File.Exists(Path.Combine(baseDir, "zoe.db")));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void LegacyDatabaseMover_FallsBackToSecondDirectoryWhenCurrentDirectoryHasNoDatabase()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"zoe-move-fallback-{Guid.NewGuid():N}");
        try
        {
            var workingDir = Path.Combine(tempRoot, "working");
            var baseDir = Path.Combine(tempRoot, "base");
            var targetDir = Path.Combine(tempRoot, "data");
            Directory.CreateDirectory(workingDir);
            Directory.CreateDirectory(baseDir);

            var baseLegacyPath = Path.Combine(baseDir, "zoe.db");
            var targetPath = Path.Combine(targetDir, "zoe.db");
            File.WriteAllText(baseLegacyPath, "from-base-dir");

            var mover = new LegacyDatabaseMover(new CapturingLogger<LegacyDatabaseMover>());

            var moved = mover.MoveIfNeeded(targetPath, [workingDir, baseDir]);

            Assert.True(moved);
            Assert.Equal("from-base-dir", File.ReadAllText(targetPath));
            Assert.False(File.Exists(baseLegacyPath));
            Assert.True(File.Exists(Path.Combine(baseDir, "zoe.db.moved")));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Zoe.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate repository root containing Zoe.sln.");
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Messages.Add(formatter(state, exception));
        }
    }
}
