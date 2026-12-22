namespace Netrix.Core;

/// <summary>Writes small state files so that a power cut or full disk never leaves a half-written one.</summary>
public static class SafeFile
{
    private static readonly Lock Gate = new();

    /// <summary>Set just before a restart that swaps the files (settings restore), so closing Netrix doesn't write the old ones back.</summary>
    public static bool Suspended { get; set; }

    /// <summary>Writes beside the file, then swaps it in. False when the disk refused it; the old file is still there then.</summary>
    public static bool TryWrite(string path, string text)
    {
        if (Suspended) return false;
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var temp = path + ".tmp";
                File.WriteAllText(temp, text);
                File.Move(temp, path, overwrite: true);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }
    }

    /// <summary>Keeps an unreadable file as "name.damaged" instead of letting the next save destroy it.</summary>
    public static void SetAside(string path)
    {
        try { File.Move(path, path + ".damaged", overwrite: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
