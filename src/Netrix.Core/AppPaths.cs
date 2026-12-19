namespace Netrix.Core;

/// <summary>Where Netrix keeps its data for the current Windows user.</summary>
public static class AppPaths
{
    public static string DataDirectory { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Netrix");

    public static string DatabasePath => Path.Combine(DataDirectory, "netrix.db");
    public static string LogsDirectory => Path.Combine(DataDirectory, "logs");
    public static string BackupsDirectory => Path.Combine(DataDirectory, "backups");

    public static void EnsureCreated()
    {
        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(LogsDirectory);
        Directory.CreateDirectory(BackupsDirectory);
    }
}
