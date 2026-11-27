using Zoe.Domain.Entities;

namespace Zoe.Application.Interfaces;

public interface IDataExportService
{
    // Exports everything, unencrypted. Same as ExportAsync(filePath, password: null).
    Task ExportEventsAsync(string filePath, CancellationToken cancellationToken = default);

    /// <summary>
    /// Writes every table to one JSON file tagged with the schema version. With a password the file
    /// is encrypted (AES-GCM, key from PBKDF2-SHA256) and should be saved as <c>.zoe-export</c>.
    /// </summary>
    Task ExportAsync(string filePath, string? password, CancellationToken cancellationToken = default);

    /// <summary>
    /// Loads an export into an empty database: migrates to the export's schema, inserts every row,
    /// then migrates to the latest schema. Refuses when the database already holds data.
    /// </summary>
    Task ImportAsync(string filePath, string? password, CancellationToken cancellationToken = default);

    // True when nothing but the default rules is stored, so an import may proceed.
    Task<bool> IsDatabaseEmptyAsync(CancellationToken cancellationToken = default);

    Task DeleteAllDataAsync(CancellationToken cancellationToken = default);
}

public sealed record BackupInfo(string Path, DateTimeOffset CreatedAt, bool IsEncrypted);

public interface IDatabaseRestoreService
{
    // Newest first.
    IReadOnlyList<BackupInfo> GetBackups();

    /// <summary>
    /// Replaces the live database with a backup (decrypting it first if needed), then brings its
    /// schema up to date. The caller confirms with the user first.
    /// </summary>
    Task RestoreAsync(string backupPath, CancellationToken cancellationToken = default);
}

public interface INotificationService
{
    Task ShowInterventionAsync(Intervention intervention, CancellationToken cancellationToken = default);

    Task ShowInfoAsync(string title, string message, CancellationToken cancellationToken = default);
}
