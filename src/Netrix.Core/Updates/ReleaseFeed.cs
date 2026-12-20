using System.Text.Json;

namespace Netrix.Core.Updates;

/// <summary>A newer release found on the update repo.</summary>
public sealed record UpdateInfo(Version Version, string Tag, string? Notes, string ZipUrl, string ShaUrl, long Size, DateTimeOffset? Published)
{
    public string SizeText => $"{Size / 1024.0 / 1024.0:0} MB";
}

/// <summary>Reads GitHub release replies and checksum files, and writes the script that swaps the files in.</summary>
public static class ReleaseFeed
{
    /// <summary>Reads a GitHub "latest release" reply; null when it has no Windows zip and checksum.</summary>
    public static UpdateInfo? ParseRelease(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        var tag = r.GetProperty("tag_name").GetString() ?? "";
        if (!Version.TryParse(tag.TrimStart('v', 'V'), out var version)) return null;
        if (r.TryGetProperty("draft", out var d) && d.GetBoolean()) return null;
        string? zip = null, sha = null;
        long size = 0;
        foreach (var asset in r.GetProperty("assets").EnumerateArray())
        {
            var name = asset.GetProperty("name").GetString() ?? "";
            var url = asset.GetProperty("browser_download_url").GetString() ?? "";
            if (!url.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase)) continue;
            if (name.EndsWith("-win-x64.zip", StringComparison.OrdinalIgnoreCase)) { zip = url; size = asset.GetProperty("size").GetInt64(); }
            else if (name.EndsWith("-win-x64.zip.sha256", StringComparison.OrdinalIgnoreCase)) sha = url;
        }
        if (zip is null || sha is null) return null;
        DateTimeOffset? published = r.TryGetProperty("published_at", out var p) && p.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(p.GetString(), out var when) ? when : null;
        return new UpdateInfo(new Version(version.Major, version.Minor, Math.Max(0, version.Build)), tag,
            r.TryGetProperty("body", out var b) ? b.GetString() : null, zip, sha, size, published);
    }

    /// <summary>The first 64 hex digits of a .sha256 file ("hash  filename" or just the hash).</summary>
    public static string? ReadSha(string text) =>
        text.Split([' ', '\t', '\r', '\n', '*'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(t => t.Length == 64 && t.All(Uri.IsHexDigit))?.ToLowerInvariant();

    /// <summary>Waits for Netrix to exit, copies the new files over the install folder, starts Netrix, logs what happened.</summary>
    public static string BuildScript(int pid, string staging, string installDir, string log)
    {
        static string Q(string s) => "'" + s.Replace("'", "''") + "'";
        return $$"""
            $ErrorActionPreference = 'Stop'
            $log = {{Q(log)}}
            function Log($m) { Add-Content -Path $log -Value ("{0:yyyy-MM-dd HH:mm:ss}  {1}" -f (Get-Date), $m) }
            try {
                Wait-Process -Id {{pid}} -Timeout 60 -ErrorAction SilentlyContinue
                Start-Sleep -Milliseconds 500
                Log ('Updating ' + {{Q(installDir)}})
                # /E copies everything in the release; files only in the install folder (zksdk\) stay.
                robocopy {{Q(staging)}} {{Q(installDir)}} /E /R:5 /W:1 /NFL /NDL /NJH /NP | Out-Null
                if ($LASTEXITCODE -ge 8) { throw "robocopy failed with code $LASTEXITCODE" }
                Log 'Update copied.'
            } catch {
                Log ('Update failed: ' + $_.Exception.Message)
            }
            Start-Process -FilePath (Join-Path {{Q(installDir)}} 'Netrix.exe')
            """;
    }
}
