using System.IO;
using System.Net.Http;
using System.Windows;
using Netrix.Core;
using Netrix.Devices.Biometrics;

namespace Netrix.App.Services;

/// <summary>Installs ZKTeco's SDK: the official files from ZKTeco's GitHub (hash-checked), or a folder the user picks.</summary>
public static class ZkSdkSetup
{
    public static string LogPath => Path.Combine(AppPaths.DataDirectory, "zksdk-install.log");

    /// <summary>The official SDK shipped next to Netrix.exe (copied in at build time from this PC's installed copy).</summary>
    public static string BundledFolder => Path.Combine(AppContext.BaseDirectory, "zksdk");

    public static bool HasBundled => ZkSdk.IsOfficialCopy(BundledFolder);

    /// <summary>Registers the bundled SDK when none is registered. Netrix runs as administrator, so no prompt is needed.</summary>
    public static async Task<string?> AutoInstallBundledAsync()
    {
        if (ZkSdk.Detect().Installed || !ZkSdk.IsAdministrator() || !await Task.Run(() => HasBundled)) return null;
        return await InstallAsync(BundledFolder);
    }

    /// <summary>Downloads (when <paramref name="folder"/> is null) and installs. Needs administrator rights.</summary>
    public static async Task<string> InstallAsync(string? folder, IProgress<string>? progress = null, CancellationToken ct = default)
    {
        string? temp = null;
        try
        {
            if (folder is null && HasBundled) folder = BundledFolder;
            if (folder is null)
            {
                temp = Path.Combine(Path.GetTempPath(), "Netrix-ZKSDK-" + Guid.NewGuid().ToString("N")[..8]);
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
                http.DefaultRequestHeaders.UserAgent.ParseAdd("Netrix");
                await ZkSdk.DownloadOfficialAsync(http, temp, progress, ct);
                folder = temp;
            }
            var path = await Task.Run(() => ZkSdk.Install(folder, progress), ct);
            var status = ZkSdk.Detect();
            Log($"OK {status.Summary} at {path}");
            return status.Summary;
        }
        catch (Exception ex)
        {
            Log("FAILED " + ex.Message);
            throw;
        }
        finally
        {
            if (temp is not null) try { Directory.Delete(temp, true); } catch { }
        }
    }

    public static async Task<int> RunFromCommandLineAsync(string? folder)
    {
        try
        {
            var summary = await InstallAsync(folder);
            MessageBox.Show($"{summary} is installed and registered.\n\nYou can now connect to eSSL / ZKTeco devices from the Biometrics page.",
                "Netrix", MessageBoxButton.OK, MessageBoxImage.Information);
            return 0;
        }
        catch (Exception ex)
        {
            MessageBox.Show("The ZKTeco SDK was not installed.\n\n" + ex.Message, "Netrix", MessageBoxButton.OK, MessageBoxImage.Error);
            return 1;
        }
    }

    private static void Log(string line)
    {
        try { File.AppendAllText(LogPath, $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss} {line}{Environment.NewLine}"); } catch { }
    }
}
