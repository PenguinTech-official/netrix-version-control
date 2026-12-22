using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using Netrix.Core;
using Netrix.Core.Updates;

namespace Netrix.App.Services;

/// <summary>
/// Updates from the latest release of a public GitHub repo. A release carries
/// Netrix-&lt;version&gt;-win-x64.zip with a .sha256 and a .sig file next to it; the zip is only installed when its
/// SHA-256 matches and was signed with the owner's key. Installing: extract beside, then a small script waits for Netrix to close, copies the
/// new files over this folder (files that aren't in the zip, such as zksdk\, are kept) and starts Netrix again.
/// </summary>
public sealed partial class UpdateService(SettingsStore settings) : ObservableObject
{
    private static readonly HttpClient Http = CreateClient();

    public static Version Current { get; } = typeof(UpdateService).Assembly.GetName().Version is { } v ? new Version(v.Major, v.Minor, Math.Max(0, v.Build)) : new Version(0, 0, 0);

    [ObservableProperty] private UpdateInfo? _available;
    [ObservableProperty] private string? _status;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private double _progress;

    private static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Netrix-Updater");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return http;
    }

    /// <summary>Asks the update repo for its latest release. Quiet mode (start-up) doesn't report "up to date" or errors.</summary>
    public async Task CheckAsync(bool quiet = false, CancellationToken ct = default)
    {
        var repo = settings.Current.UpdateRepo?.Trim();
        if (string.IsNullOrEmpty(repo) || repo.Count(c => c == '/') != 1) { if (!quiet) Status = "Set the update repo as owner/name."; return; }
        IsBusy = true;
        try
        {
            using var response = await Http.GetAsync($"https://api.github.com/repos/{repo}/releases/latest", ct);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                if (!quiet) Status = $"No release found on {repo}. Is the repo public, with a published release?";
                return;
            }
            response.EnsureSuccessStatusCode();
            var info = ReleaseFeed.ParseRelease(await response.Content.ReadAsStringAsync(ct));
            Available = info is not null && info.Version > Current ? info : null;
            if (Available is { SignatureUrl: null } unsigned)
            {
                Available = null;
                Status = $"Netrix {unsigned.Version} is on {repo}, but it isn't signed, so Netrix won't install it. Publish it with tools\\release.ps1.";
                return;
            }
            if (!quiet || Available is not null)
                Status = Available is { } a ? $"Netrix {a.Version} is available ({a.SizeText})." : $"Netrix {Current} is the latest version.";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or FormatException)
        {
            if (!quiet) Status = "Couldn't check for updates: " + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Downloads, checks and stages the update, then hands over to the copy script and closes Netrix.</summary>
    public async Task InstallAsync(CancellationToken ct = default)
    {
        if (Available is not { SignatureUrl: { } signatureUrl } update) return;
        IsBusy = true;
        Progress = 0;
        try
        {
            // Program Files, not Temp: only administrators can write there, so nothing can swap the files after the check.
            var work = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Netrix update");
            if (Directory.Exists(work)) Directory.Delete(work, recursive: true);
            Directory.CreateDirectory(work);
            var zipPath = Path.Combine(work, "netrix.zip");

            Status = "Downloading the checksum…";
            var expected = ReleaseFeed.ReadSha(await Http.GetStringAsync(update.ShaUrl, ct))
                ?? throw new InvalidDataException("The release's .sha256 file has no SHA-256 in it.");
            if (!UpdateSignature.IsValid(update.Version, expected, await Http.GetStringAsync(signatureUrl, ct)))
                throw new InvalidDataException("The release isn't signed with your Netrix key. Nothing was changed.");

            Status = $"Downloading Netrix {update.Version}…";
            using (var response = await Http.GetAsync(update.ZipUrl, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                response.EnsureSuccessStatusCode();
                var total = response.Content.Headers.ContentLength ?? update.Size;
                await using var source = await response.Content.ReadAsStreamAsync(ct);
                await using var target = File.Create(zipPath);
                var buffer = new byte[81920];
                long done = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, ct)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, read), ct);
                    done += read;
                    if (total > 0) Progress = done * 100.0 / total;
                }
            }

            Status = "Checking the download…";
            string actual;
            await using (var file = File.OpenRead(zipPath)) actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct));
            if (actual != expected) throw new InvalidDataException("The download doesn't match the release's SHA-256. Nothing was changed.");

            var staging = Path.Combine(work, "files");
            ZipFile.ExtractToDirectory(zipPath, staging);
            if (!File.Exists(Path.Combine(staging, "Netrix.exe"))) throw new InvalidDataException("The release zip has no Netrix.exe at its top level.");

            Status = "Backing up your data…";
            await Task.Run(() => Netrix.Data.DatabaseBackup.Create(AppPaths.DatabasePath, AppPaths.BackupsDirectory, "before-" + update.Version), ct);

            var installDir = AppContext.BaseDirectory.TrimEnd('\\');
            var script = Path.Combine(work, "apply-update.ps1");
            await File.WriteAllTextAsync(script, ReleaseFeed.BuildScript(Environment.ProcessId, work, staging, installDir, Path.Combine(AppPaths.LogsDirectory, "update.log")), Encoding.UTF8, ct);

            Status = "Restarting to finish the update…";
            Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
                $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{script}\"")
            { UseShellExecute = false, CreateNoWindow = true });
            System.Windows.Application.Current.Shutdown();
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or UnauthorizedAccessException or TaskCanceledException or Microsoft.Data.Sqlite.SqliteException)
        {
            Status = "Update failed: " + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

}
