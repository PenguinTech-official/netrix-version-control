using System.IO.Compression;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using Netrix.App.Services;
using Netrix.Core;
using Netrix.Discovery.Fingerprinting;
using Netrix.Discovery.Probes;

namespace Netrix.App.ViewModels;

public sealed record AutoLockOption(int Minutes, string Label);

public partial class SettingsViewModel : ObservableObject
{
    private readonly OuiService _oui;
    private readonly SettingsStore _settings;

    public SettingsViewModel(OuiService oui, SettingsStore settings, UpdateService updates)
    {
        Updates = updates;
        _updateRepo = settings.Current.UpdateRepo;
        _checkUpdatesAtStart = settings.Current.CheckUpdatesAtStart;
        _oui = oui;
        _settings = settings;
        _autoLock = AutoLockOptions.FirstOrDefault(o => o.Minutes == settings.Current.VaultAutoLockMinutes) ?? AutoLockOptions[1];
        _darkTheme = settings.Current.DarkTheme;
        Refresh();
    }

    public string Title => "Settings";

    public IReadOnlyList<AutoLockOption> AutoLockOptions { get; } =
    [
        new(1, "After 1 minute"), new(5, "After 5 minutes"), new(15, "After 15 minutes"),
        new(30, "After 30 minutes"), new(0, "Never (until Netrix closes)"),
    ];

    [ObservableProperty] private AutoLockOption _autoLock;
    [ObservableProperty] private string _vendorStatus = "";
    [ObservableProperty] private string _npcapStatus = "";
    [ObservableProperty] private string? _message;

    public string DataFolder => AppPaths.DataDirectory;
    public string Version => $"Netrix {typeof(SettingsViewModel).Assembly.GetName().Version?.ToString(3)}";

    // ---- Updates ---------------------------------------------------------------------------

    public UpdateService Updates { get; }
    public string CurrentVersion => $"This is Netrix {UpdateService.Current}.";

    [ObservableProperty] private string _updateRepo;
    [ObservableProperty] private bool _checkUpdatesAtStart;

    partial void OnUpdateRepoChanged(string value)
    {
        _settings.Current.UpdateRepo = value.Trim();
        _settings.Save();
    }

    partial void OnCheckUpdatesAtStartChanged(bool value)
    {
        _settings.Current.CheckUpdatesAtStart = value;
        _settings.Save();
    }

    [RelayCommand]
    private Task CheckUpdatesAsync() => Updates.CheckAsync();

    [RelayCommand]
    private async Task InstallUpdateAsync()
    {
        if (Updates.Available is not { } u) return;
        var devBuild = AppContext.BaseDirectory.Contains(@"\bin\Debug\", StringComparison.OrdinalIgnoreCase)
                       || AppContext.BaseDirectory.Contains(@"\bin\Release\", StringComparison.OrdinalIgnoreCase);
        var notes = string.IsNullOrWhiteSpace(u.Notes) ? "" : "\n\nWhat's new:\n" + (u.Notes!.Length > 600 ? u.Notes[..600] + "…" : u.Notes);
        if (!Views.Dialog.Confirm($"Install Netrix {u.Version}?",
                $"Netrix downloads {u.SizeText}, checks it, closes, updates this folder and starts again. Sites, passwords and settings are kept." +
                (devBuild ? "\n\nThis copy runs from a build folder; the update replaces it with the release build." : "") + notes,
                "Update now", Views.DialogKind.Info)) return;
        await Updates.InstallAsync();
    }

    // ---- Appearance ------------------------------------------------------------------------

    [ObservableProperty] private bool _darkTheme;
    [ObservableProperty] private bool _themeNeedsRestart;

    partial void OnDarkThemeChanged(bool value)
    {
        _settings.Current.DarkTheme = value;
        _settings.Save();
        ThemeNeedsRestart = true;
    }

    /// <summary>Starts a new Netrix (already elevated, so no prompt) and closes this one.</summary>
    [RelayCommand]
    private void Restart()
    {
        if (Environment.ProcessPath is not { } exe) return;
        // The new one waits for this one to close (only one Netrix runs at a time).
        Process.Start(new ProcessStartInfo(exe, "--restarted") { UseShellExecute = false });
        System.Windows.Application.Current.Shutdown();
    }

    // ---- Settings backup ---------------------------------------------------------------------

    /// <summary>Files that make up Netrix's settings (sites and passwords are in the vault backup).</summary>
    private static readonly string[] SettingsFiles = ["settings.json", "monitor.json", "activity.json", "oui.csv"];

    /// <summary>The first USB drive plugged in, to offer it as the backup location.</summary>
    public static string? UsbFolder() =>
        System.IO.DriveInfo.GetDrives().FirstOrDefault(d => d.DriveType == System.IO.DriveType.Removable && d.IsReady)?.RootDirectory.FullName;

    [RelayCommand]
    private void BackupSettings()
    {
        var dialog = new SaveFileDialog
        {
            Filter = "Netrix settings (*.zip)|*.zip",
            FileName = $"netrix-settings-{DateTime.Now:yyyyMMdd-HHmm}.zip",
            InitialDirectory = UsbFolder() ?? "",
        };
        if (dialog.ShowDialog() != true) return;
        try
        {
            _settings.Save();
            if (System.IO.File.Exists(dialog.FileName)) System.IO.File.Delete(dialog.FileName);
            using var zip = System.IO.Compression.ZipFile.Open(dialog.FileName, System.IO.Compression.ZipArchiveMode.Create);
            var count = 0;
            foreach (var name in SettingsFiles)
            {
                var path = System.IO.Path.Combine(DataFolder, name);
                if (!System.IO.File.Exists(path)) continue;
                zip.CreateEntryFromFile(path, name);
                count++;
            }
            Message = $"Saved {count} settings file(s) to {dialog.FileName}. Sites and passwords are backed up separately on Sites & vault.";
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            Message = "Couldn't save: " + ex.Message;
        }
    }

    [RelayCommand]
    private void RestoreSettings()
    {
        var dialog = new OpenFileDialog { Filter = "Netrix settings (*.zip)|*.zip", InitialDirectory = UsbFolder() ?? "" };
        if (dialog.ShowDialog() != true) return;
        try
        {
            using var zip = System.IO.Compression.ZipFile.OpenRead(dialog.FileName);
            var entries = zip.Entries.Where(e => SettingsFiles.Contains(e.FullName)).ToList();
            if (entries.Count == 0) { Message = "That file isn't a Netrix settings backup."; return; }
            if (!Views.Dialog.Confirm("Restore settings?",
                    $"This replaces {string.Join(", ", entries.Select(e => e.FullName))} on this PC, then restarts Netrix.", "Restore")) return;
            foreach (var entry in entries) entry.ExtractToFile(System.IO.Path.Combine(DataFolder, entry.FullName), overwrite: true);
            SafeFile.Suspended = true; // closing would write this session's settings over the restored ones
            Restart();
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.IO.InvalidDataException)
        {
            Message = "Couldn't restore: " + ex.Message;
        }
    }

    partial void OnAutoLockChanged(AutoLockOption value)
    {
        _settings.Current.VaultAutoLockMinutes = value.Minutes;
        _settings.Save();
    }

    private void Refresh()
    {
        VendorStatus = _oui.Database.Count > 0
            ? $"{_oui.Database.Count:N0} MAC prefixes loaded."
            : "Not imported yet — brands are still found by discovery protocols, web pages and ports.";
        NpcapStatus = NpcapProbe.IsAvailable()
            ? "Installed. Passive listening and probing of other IP series are available."
            : "Not installed. Install it to hear every device on the wire and probe unknown IP series.";
    }

    [RelayCommand]
    private void OpenIeeePage() => Shell.OpenUrl(OuiDatabase.IeeeDownloadPage);

    [RelayCommand]
    private async Task ImportVendorFileAsync()
    {
        var dialog = new OpenFileDialog { Filter = "IEEE OUI list (oui.csv)|*.csv|All files|*.*", Title = "Choose the oui.csv you downloaded" };
        if (dialog.ShowDialog() != true) return;
        try
        {
            var count = await _oui.ImportAsync(dialog.FileName);
            Message = $"Imported {count:N0} MAC prefixes. New scans will show the vendor of every MAC.";
        }
        catch (Exception ex)
        {
            Message = ex.Message;
        }
        Refresh();
    }

    [RelayCommand]
    private void GetNpcap() => Shell.OpenUrl("https://npcap.com/#download");

    [RelayCommand]
    private void RecheckNpcap() => Refresh();

    [RelayCommand]
    private void OpenDataFolder() => Process.Start(new ProcessStartInfo("explorer.exe", $"\"{DataFolder}\"") { UseShellExecute = true });
}
