using System.IO;
using Netrix.Core;
using Netrix.Discovery.Fingerprinting;

namespace Netrix.App.Services;

/// <summary>The MAC vendor list imported from the IEEE file.</summary>
public sealed class OuiService
{
    public static string FilePath => Path.Combine(AppPaths.DataDirectory, "oui.csv");

    public OuiDatabase Database { get; private set; } = OuiDatabase.Empty;

    public Task LoadAsync() => Task.Run(() => Database = OuiDatabase.LoadFile(FilePath));

    /// <summary>Copies a downloaded IEEE oui.csv into the data folder and loads it.</summary>
    public async Task<int> ImportAsync(string sourcePath)
    {
        if (!OuiDatabase.LooksLikeIeeeCsv(sourcePath))
            throw new InvalidDataException("That file isn't the IEEE oui.csv list (first line should start with \"Registry,Assignment,Organization Name\").");

        Directory.CreateDirectory(AppPaths.DataDirectory);
        File.Copy(sourcePath, FilePath, overwrite: true);
        await LoadAsync();
        return Database.Count;
    }
}
