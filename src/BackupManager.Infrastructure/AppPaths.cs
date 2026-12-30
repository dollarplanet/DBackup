using BackupManager.Application;

namespace BackupManager.Infrastructure;

public sealed class AppPaths : IAppPaths
{
    public AppPaths(string? appDataDirectory = null)
    {
        var root = appDataDirectory ?? GetDefaultRoot();
        AppDataDirectory = root;
        LogsDirectory = Path.Combine(root, "logs");
        DatabasePath = Path.Combine(root, "dbackup.db");
    }

    public string AppDataDirectory { get; }
    public string DatabasePath { get; }
    public string LogsDirectory { get; }

    public static string GetDefaultRoot()
    {
        if (OperatingSystem.IsWindows())
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DBackup");
        }

        if (OperatingSystem.IsLinux())
        {
            var xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            if (!string.IsNullOrWhiteSpace(xdg) && Path.IsPathFullyQualified(xdg))
            {
                return Path.Combine(xdg, "DBackup");
            }

            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(home, ".local", "share", "DBackup");
        }

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DBackup");
    }

    public void EnsureDirectories()
    {
        Directory.CreateDirectory(AppDataDirectory);
        Directory.CreateDirectory(LogsDirectory);
    }
}
