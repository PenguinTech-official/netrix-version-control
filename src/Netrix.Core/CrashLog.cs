namespace Netrix.Core;

/// <summary>Appends errors to logs\netrix.log, so a problem on site can be looked at later. Keeps the last 1-2 MB.</summary>
public static class CrashLog
{
    private const long MaxBytes = 1_000_000;
    private static readonly Lock Gate = new();

    public static string FilePath => Path.Combine(AppPaths.LogsDirectory, "netrix.log");

    public static void Write(string where, Exception ex) => Write(FilePath, where, ex);

    internal static void Write(string path, string where, Exception ex)
    {
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (File.Exists(path) && new FileInfo(path).Length > MaxBytes) File.Move(path, path + ".old", overwrite: true);
                File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {where}{Environment.NewLine}{ex}{Environment.NewLine}{Environment.NewLine}");
            }
            catch (Exception io) when (io is IOException or UnauthorizedAccessException) { }
        }
    }
}
