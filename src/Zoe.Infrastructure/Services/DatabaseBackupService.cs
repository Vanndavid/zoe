using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Zoe.Application.Interfaces;

namespace Zoe.Infrastructure.Services;

/// <summary>
/// Periodically backs up the live SQLite database using the online backup API, encrypts the copy
/// (DPAPI on Windows, as <c>.db.dpapi</c>) and prunes old backups.
/// </summary>
public sealed class DatabaseBackupService : BackgroundService
{
    public static readonly TimeSpan DefaultCheckInterval = TimeSpan.FromHours(6);
    public static readonly TimeSpan DefaultMaxBackupAge = TimeSpan.FromHours(24);
    public const int DefaultRetainedBackups = 7;

    private const string BackupPrefix = "zoe-";
    private const string TimestampFormat = "yyyyMMdd-HHmm";

    // Older backups are plain .db files; newer ones on Windows are DPAPI-encrypted.
    private static readonly string[] KnownExtensions = [".db.dpapi", ".db"];

    private readonly TimeProvider _timeProvider;
    private readonly ILogger<DatabaseBackupService> _logger;
    private readonly IBackupProtector _protector;
    private readonly TimeSpan _checkInterval;
    private readonly TimeSpan _maxBackupAge;
    private readonly int _retainedBackups;

    public DatabaseBackupService(
        TimeProvider timeProvider,
        ILogger<DatabaseBackupService> logger,
        IBackupProtector protector)
        : this(timeProvider, logger, protector, DefaultCheckInterval, DefaultMaxBackupAge, DefaultRetainedBackups)
    {
    }

    public DatabaseBackupService(
        TimeProvider timeProvider,
        ILogger<DatabaseBackupService> logger,
        IBackupProtector protector,
        TimeSpan checkInterval,
        TimeSpan maxBackupAge,
        int retainedBackups)
    {
        _timeProvider = timeProvider;
        _logger = logger;
        _protector = protector;
        _checkInterval = checkInterval;
        _maxBackupAge = maxBackupAge;
        _retainedBackups = retainedBackups;
    }

    public async Task RunOnceAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            var sourcePath = ZoePaths.DatabasePath;
            if (!File.Exists(sourcePath))
            {
                _logger.LogDebug("Skipping database backup because {DatabasePath} does not exist yet", sourcePath);
                return;
            }

            var backupsDirectory = ZoePaths.BackupsDirectory;
            var now = _timeProvider.GetUtcNow();
            var existingBackups = GetExistingBackups(backupsDirectory);

            if (existingBackups.Count > 0 && now - existingBackups[0].Timestamp < _maxBackupAge)
            {
                return;
            }

            var destinationPath = Path.Combine(
                backupsDirectory,
                $"{BackupPrefix}{now.UtcDateTime.ToString(TimestampFormat, CultureInfo.InvariantCulture)}{_protector.Extension}");
            var tempPath = $"{destinationPath}.{Guid.NewGuid():N}.tmp";
            var encryptedTempPath = $"{tempPath}.enc";

            try
            {
                var sourceConnectionString = new SqliteConnectionStringBuilder
                {
                    DataSource = sourcePath,
                    Mode = SqliteOpenMode.ReadWrite,
                    Pooling = false
                }.ToString();

                var destinationConnectionString = new SqliteConnectionStringBuilder
                {
                    DataSource = tempPath,
                    Mode = SqliteOpenMode.ReadWriteCreate,
                    Pooling = false
                }.ToString();

                await using (var source = new SqliteConnection(sourceConnectionString))
                await using (var destination = new SqliteConnection(destinationConnectionString))
                {
                    await source.OpenAsync(cancellationToken);
                    await destination.OpenAsync(cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    source.BackupDatabase(destination);
                }

                if (_protector.IsEncrypting)
                {
                    var encrypted = _protector.Protect(await File.ReadAllBytesAsync(tempPath, cancellationToken));
                    await File.WriteAllBytesAsync(encryptedTempPath, encrypted, cancellationToken);
                    File.Move(encryptedTempPath, destinationPath, overwrite: true);
                    File.Delete(tempPath);
                }
                else
                {
                    File.Move(tempPath, destinationPath, overwrite: true);
                }
            }
            catch
            {
                TryDeleteFile(tempPath);
                TryDeleteFile(encryptedTempPath);
                throw;
            }

            _logger.LogInformation("Backed up database to {BackupPath}", destinationPath);

            PruneOldBackups(backupsDirectory);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Database backup failed; retrying on the next tick");
        }
    }

    // Run off the caller's synchronization context so a UI host's dispatcher never runs backups.
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.Run(() => LoopAsync(stoppingToken), CancellationToken.None);

    private async Task LoopAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("Database backup loop started (every {Interval})", _checkInterval);
        using var timer = new PeriodicTimer(_checkInterval, _timeProvider);

        try
        {
            await RunOnceAsync(stoppingToken);

            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await RunOnceAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private void PruneOldBackups(string backupsDirectory)
    {
        var backups = GetExistingBackups(backupsDirectory);
        for (var i = _retainedBackups; i < backups.Count; i++)
        {
            var oldBackup = backups[i];
            File.Delete(oldBackup.Path);
            _logger.LogInformation("Deleted old database backup {BackupPath}", oldBackup.Path);
        }
    }

    /// <summary>All backups in the directory, encrypted or not, newest first.</summary>
    public static IReadOnlyList<BackupInfo> ListBackups(string backupsDirectory) =>
        GetExistingBackups(backupsDirectory)
            .Select(backup => new BackupInfo(
                backup.Path,
                backup.Timestamp,
                IsEncrypted: !backup.Path.EndsWith(".db", StringComparison.OrdinalIgnoreCase)))
            .ToList();

    private static List<(string Path, DateTimeOffset Timestamp)> GetExistingBackups(string backupsDirectory)
    {
        var results = new List<(string Path, DateTimeOffset Timestamp)>();
        if (!Directory.Exists(backupsDirectory))
        {
            return results;
        }

        foreach (var filePath in Directory.EnumerateFiles(backupsDirectory, $"{BackupPrefix}*"))
        {
            var fileName = Path.GetFileName(filePath);
            if (TryParseBackupTimestamp(fileName, out var timestamp))
            {
                results.Add((filePath, timestamp));
            }
        }

        results.Sort((left, right) => right.Timestamp.CompareTo(left.Timestamp));
        return results;
    }

    private static bool TryParseBackupTimestamp(string fileName, out DateTimeOffset timestamp)
    {
        timestamp = default;

        var extension = KnownExtensions.FirstOrDefault(ext => fileName.EndsWith(ext, StringComparison.OrdinalIgnoreCase));
        if (extension is null || !fileName.StartsWith(BackupPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var stamp = fileName[BackupPrefix.Length..^extension.Length];
        return DateTimeOffset.TryParseExact(
            stamp,
            TimestampFormat,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out timestamp);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup of partial backup file.
        }
    }
}
