using System.Text.Json;

namespace Netrix.Core.Updates;

/// <summary>A newer release found on the update repo.</summary>
public sealed record UpdateInfo(Version Version, string Tag, string? Notes, string ZipUrl, string ShaUrl, long Size, DateTimeOffset? Published, string? SignatureUrl = null)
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
        string? zip = null, sha = null, sig = null;
        long size = 0;
        foreach (var asset in r.GetProperty("assets").EnumerateArray())
        {
            var name = asset.GetProperty("name").GetString() ?? "";
            var url = asset.GetProperty("browser_download_url").GetString() ?? "";
            if (!url.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase)) continue;
            if (name.EndsWith("-win-x64.zip", StringComparison.OrdinalIgnoreCase)) { zip = url; size = asset.GetProperty("size").GetInt64(); }
            else if (name.EndsWith("-win-x64.zip.sha256", StringComparison.OrdinalIgnoreCase)) sha = url;
            else if (name.EndsWith("-win-x64.zip.sig", StringComparison.OrdinalIgnoreCase)) sig = url;
        }
        if (zip is null || sha is null) return null;
        DateTimeOffset? published = r.TryGetProperty("published_at", out var p) && p.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(p.GetString(), out var when) ? when : null;
        return new UpdateInfo(new Version(version.Major, version.Minor, Math.Max(0, version.Build)), tag,
            r.TryGetProperty("body", out var b) ? b.GetString() : null, zip, sha, size, published, sig);
    }

    /// <summary>The first 64 hex digits of a .sha256 file ("hash  filename" or just the hash).</summary>
    public static string? ReadSha(string text) =>
        text.Split([' ', '\t', '\r', '\n', '*'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(t => t.Length == 64 && t.All(Uri.IsHexDigit))?.ToLowerInvariant();

    /// <summary>
    /// Waits for Netrix to exit, copies the new files over the install folder and starts Netrix. Files it replaces are
    /// kept first and put back if the copy fails. <paramref name="work"/> (which holds staging) is deleted at the end.
    /// </summary>
    public static string BuildScript(int pid, string work, string staging, string installDir, string log)
    {
        static string Q(string s) => "'" + s.Replace("'", "''") + "'";
        return $$"""
            $ErrorActionPreference = 'Stop'
            $log = {{Q(log)}}
            $new = {{Q(staging)}}
            $app = {{Q(installDir)}}
            $old = Join-Path {{Q(work)}} 'replaced'
            function Log($m) { Add-Content -LiteralPath $log -Value ("{0:yyyy-MM-dd HH:mm:ss}  {1}" -f (Get-Date), $m) }
            function CopyTree($from, $to) {
                # /E copies everything in the release; files only in the install folder (zksdk\) stay.
                robocopy $from $to /E /R:5 /W:1 /NFL /NDL /NJH /NP | Out-Null
                if ($LASTEXITCODE -ge 8) { throw "copy failed (robocopy code $LASTEXITCODE)" }
            }
            $changing = $false
            try {
                Wait-Process -Id {{pid}} -Timeout 60 -ErrorAction SilentlyContinue
                if (Get-Process -Id {{pid}} -ErrorAction SilentlyContinue) { throw 'Netrix did not close, so nothing was changed.' }
                Start-Sleep -Milliseconds 500
                Log ('Updating ' + $app)
                New-Item -ItemType Directory -Force $old | Out-Null
                Get-ChildItem -LiteralPath $new -Recurse -File | ForEach-Object {
                    $relative = $_.FullName.Substring($new.Length).TrimStart('\')
                    $current = Join-Path $app $relative
                    if (Test-Path -LiteralPath $current) {
                        $keep = Join-Path $old $relative
                        New-Item -ItemType Directory -Force (Split-Path -Parent $keep) | Out-Null
                        Copy-Item -LiteralPath $current -Destination $keep -Force
                    }
                }
                $changing = $true
                CopyTree $new $app
                Log 'Update copied.'
            } catch {
                Log ('Update failed: ' + $_.Exception.Message)
                if ($changing) {
                    try { CopyTree $old $app; Log 'The previous version was put back.' }
                    catch { Log ('Could not put the previous version back: ' + $_.Exception.Message) }
                }
            }
            if (-not (Get-Process -Id {{pid}} -ErrorAction SilentlyContinue)) { Start-Process -FilePath (Join-Path $app 'Netrix.exe') }
            Remove-Item -LiteralPath {{Q(work)}} -Recurse -Force -ErrorAction SilentlyContinue
            """;
    }
}
