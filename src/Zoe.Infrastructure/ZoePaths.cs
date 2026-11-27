namespace Zoe.Infrastructure;

public static class ZoePaths
{
    private const string DataDirectoryEnvironmentVariable = "ZOE_DATA_DIR";

    public static string DataDirectory
    {
        get
        {
            var configured = Environment.GetEnvironmentVariable(DataDirectoryEnvironmentVariable);
            var directory = !string.IsNullOrWhiteSpace(configured)
                ? configured
                : Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "Zoe");

            Directory.CreateDirectory(directory);
            return directory;
        }
    }

    public static string DatabasePath => Path.Combine(DataDirectory, "zoe.db");

    public static string LogsDirectory
    {
        get
        {
            var directory = Path.Combine(DataDirectory, "logs");
            Directory.CreateDirectory(directory);
            return directory;
        }
    }

    public static string BackupsDirectory
    {
        get
        {
            var directory = Path.Combine(DataDirectory, "backups");
            Directory.CreateDirectory(directory);
            return directory;
        }
    }
}
