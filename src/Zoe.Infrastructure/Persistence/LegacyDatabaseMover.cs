using Microsoft.Extensions.Logging;

namespace Zoe.Infrastructure.Persistence;

/// <summary>
/// Copies a legacy zoe.db from the working or application directory into the fixed data
/// folder before the database is opened, renaming the original to zoe.db.moved.
/// </summary>
public sealed class LegacyDatabaseMover
{
    private const string LegacyFileName = "zoe.db";
    private const string ArchivedFileName = "zoe.db.moved";

    private readonly ILogger<LegacyDatabaseMover> _logger;

    public LegacyDatabaseMover(ILogger<LegacyDatabaseMover> logger)
    {
        _logger = logger;
    }

    public bool MoveIfNeeded() =>
        MoveIfNeeded(ZoePaths.DatabasePath, [Environment.CurrentDirectory, AppContext.BaseDirectory]);

    public bool MoveIfNeeded(string targetDatabasePath, IEnumerable<string> searchDirectories)
    {
        if (File.Exists(targetDatabasePath))
        {
            return false;
        }

        var fullTargetPath = Path.GetFullPath(targetDatabasePath);
        var pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        foreach (var directory in searchDirectories)
        {
            if (string.IsNullOrWhiteSpace(directory))
            {
                continue;
            }

            var sourcePath = Path.Combine(directory, LegacyFileName);
            var fullSourcePath = Path.GetFullPath(sourcePath);

            if (string.Equals(fullSourcePath, fullTargetPath, pathComparison))
            {
                continue;
            }

            if (!File.Exists(sourcePath))
            {
                continue;
            }

            var targetDirectory = Path.GetDirectoryName(fullTargetPath);
            if (!string.IsNullOrEmpty(targetDirectory))
            {
                Directory.CreateDirectory(targetDirectory);
            }

            File.Copy(sourcePath, fullTargetPath, overwrite: false);

            var archivedPath = Path.Combine(directory, ArchivedFileName);
            File.Move(sourcePath, archivedPath, overwrite: true);

            _logger.LogInformation(
                "Moved legacy database from {SourcePath} to {DestinationPath}; original renamed to {ArchivedPath}",
                fullSourcePath,
                fullTargetPath,
                Path.GetFullPath(archivedPath));

            return true;
        }

        return false;
    }
}
