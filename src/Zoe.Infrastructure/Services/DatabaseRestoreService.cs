using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Zoe.Application.Interfaces;
using Zoe.Infrastructure.Persistence;

namespace Zoe.Infrastructure.Services;

/// <summary>
/// Restores the live database from one of the daily backups. The backup is decrypted to a temporary
/// file, checked, and copied over the live database with SQLite's online backup API, so the app can
/// keep its connections open. The schema is then migrated, since a backup may be older than the app.
/// </summary>
public sealed class DatabaseRestoreService : IDatabaseRestoreService
{
    private readonly IDbContextFactory<ZoeDbContext> _dbContextFactory;
    private readonly IBackupProtector _protector;
    private readonly IActivityClassifier? _classifier;
    private readonly ILogger<DatabaseRestoreService> _logger;
    private readonly Func<string> _backupsDirectory;

    public DatabaseRestoreService(
        IDbContextFactory<ZoeDbContext> dbContextFactory,
        IBackupProtector protector,
        ILogger<DatabaseRestoreService> logger,
        IActivityClassifier? classifier = null)
        : this(dbContextFactory, protector, logger, classifier, () => ZoePaths.BackupsDirectory)
    {
    }

    public DatabaseRestoreService(
        IDbContextFactory<ZoeDbContext> dbContextFactory,
        IBackupProtector protector,
        ILogger<DatabaseRestoreService> logger,
        IActivityClassifier? classifier,
        Func<string> backupsDirectory)
    {
        _dbContextFactory = dbContextFactory;
        _protector = protector;
        _logger = logger;
        _classifier = classifier;
        _backupsDirectory = backupsDirectory;
    }

    public IReadOnlyList<BackupInfo> GetBackups() => DatabaseBackupService.ListBackups(_backupsDirectory());

    public async Task RestoreAsync(string backupPath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backupPath);

        var contents = await File.ReadAllBytesAsync(backupPath, cancellationToken);
        if (!backupPath.EndsWith(".db", StringComparison.OrdinalIgnoreCase))
        {
            if (!_protector.IsEncrypting)
            {
                throw new InvalidOperationException("Encrypted backups can only be restored on Windows.");
            }

            contents = _protector.Unprotect(contents);
        }

        var tempPath = Path.Combine(Path.GetTempPath(), $"zoe-restore-{Guid.NewGuid():N}.db");
        try
        {
            await File.WriteAllBytesAsync(tempPath, contents, cancellationToken);
            await using var source = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = tempPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString());
            await source.OpenAsync(cancellationToken);
            await EnsureLooksLikeZoeAsync(source, cancellationToken);

            await using (var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken))
            {
                var liveDataSource = new SqliteConnectionStringBuilder(dbContext.Database.GetConnectionString()).DataSource;
                await using var destination = new SqliteConnection(new SqliteConnectionStringBuilder
                {
                    DataSource = liveDataSource,
                    Mode = SqliteOpenMode.ReadWrite,
                    Pooling = false
                }.ToString());
                await destination.OpenAsync(cancellationToken);
                source.BackupDatabase(destination);
            }

            SqliteConnection.ClearAllPools();

            await using (var dbContext = await _dbContextFactory.CreateDbContextAsync(cancellationToken))
            {
                await dbContext.Database.MigrateAsync(cancellationToken);
            }

            _classifier?.Invalidate();
            _logger.LogInformation("Restored the database from {BackupPath}", backupPath);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            try
            {
                File.Delete(tempPath);
            }
            catch (IOException)
            {
            }
        }
    }

    private static async Task EnsureLooksLikeZoeAsync(SqliteConnection connection, CancellationToken ct)
    {
        try
        {
            await using var integrity = connection.CreateCommand();
            integrity.CommandText = "PRAGMA integrity_check;";
            var result = await integrity.ExecuteScalarAsync(ct) as string;

            await using var tables = connection.CreateCommand();
            tables.CommandText =
                "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name IN ('ActivityEvents', '__EFMigrationsHistory');";
            var count = Convert.ToInt64(await tables.ExecuteScalarAsync(ct));

            if (result != "ok" || count != 2)
            {
                throw new InvalidDataException("This backup isn't a usable Zoe database.");
            }
        }
        catch (SqliteException ex)
        {
            throw new InvalidDataException("This backup isn't a usable Zoe database.", ex);
        }
    }
}
