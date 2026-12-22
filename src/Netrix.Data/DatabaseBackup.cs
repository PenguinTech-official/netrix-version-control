using Microsoft.Data.Sqlite;

namespace Netrix.Data;

/// <summary>Copies the database before anything that could damage it. Passwords in the copy stay encrypted.</summary>
public static class DatabaseBackup
{
    public const int Keep = 5;

    /// <summary>Makes a consistent copy and drops the oldest ones. Returns its path, or null when there is no database yet.</summary>
    public static string? Create(string databasePath, string backupsDirectory, string reason)
    {
        if (!File.Exists(databasePath)) return null;
        Directory.CreateDirectory(backupsDirectory);
        var target = Path.Combine(backupsDirectory, $"netrix-{DateTime.Now:yyyyMMdd-HHmmss}-{reason}.db");
        using (var source = new SqliteConnection($"Data Source={databasePath};Mode=ReadOnly;Pooling=False"))
        using (var copy = new SqliteConnection($"Data Source={target};Pooling=False"))
        {
            source.Open();
            copy.Open();
            source.BackupDatabase(copy);
        }
        foreach (var old in Directory.GetFiles(backupsDirectory, "netrix-????????-??????-*.db").OrderDescending(StringComparer.OrdinalIgnoreCase).Skip(Keep))
            File.Delete(old);
        return target;
    }
}
