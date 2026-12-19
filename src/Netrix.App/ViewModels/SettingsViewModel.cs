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

    public SettingsViewModel(OuiService oui, SettingsStore settings)
    {
        _oui = oui;
        _settings = settings;
        _autoLock = AutoLockOptions.FirstOrDefault(o => o.Minutes == settings.Current.VaultAutoLockMinutes) ?? AutoLockOptions[1];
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
