using System.IO;
using System.Text.Json;
using Netrix.Core;

namespace Netrix.App.Services;

public sealed class AppSettings
{
    public Guid? ActiveSiteId { get; set; }
    public string? LastAdapterId { get; set; }
    public string ExtraRanges { get; set; } = "";
    public bool IncludeCommonDefaults { get; set; } = true;
    /// <summary>Lock the vault after this many idle minutes (0 = never).</summary>
    public int VaultAutoLockMinutes { get; set; } = 5;
    /// <summary>Saved laptop IP profiles; null until first saved, then the defaults are copied in.</summary>
    public List<Netrix.Discovery.Tools.IpProfile>? IpProfiles { get; set; }
    public string? ToolsAdapterId { get; set; }
    public string? TftpFolder { get; set; }
    public bool DarkTheme { get; set; }
    /// <summary>Public GitHub repo ("owner/name") whose releases carry Netrix updates.</summary>
    public string UpdateRepo { get; set; } = "PenguinTech-official/netrix-releases";
    public bool CheckUpdatesAtStart { get; set; } = true;
    public bool WatchDogAutoStart { get; set; }
    public int WatchDogIntervalSeconds { get; set; } = 30;
    /// <summary>Last window position and size (device-independent pixels); null until first closed.</summary>
    public WindowPlacement? Window { get; set; }
}

public sealed record WindowPlacement(double Left, double Top, double Width, double Height, bool Maximized);

/// <summary>Small JSON settings file in the user's data folder.</summary>
public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly string _path = Path.Combine(AppPaths.DataDirectory, "settings.json");

    public SettingsStore()
    {
        try
        {
            Current = File.Exists(_path) ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_path)) ?? new() : new();
        }
        catch (JsonException)
        {
            Current = new();
        }
    }

    public AppSettings Current { get; }

    public void Save()
    {
        Directory.CreateDirectory(AppPaths.DataDirectory);
        File.WriteAllText(_path, JsonSerializer.Serialize(Current, Json));
    }
}
