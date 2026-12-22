using System.Security.Cryptography;
using System.Text;
using Netrix.Core.Updates;
using Xunit;

namespace Netrix.Tests;

public class UpdateTests
{
    private const string Release = """
        {"tag_name":"v0.2.0","draft":false,"body":"Network map","published_at":"2026-12-21T10:00:00Z",
         "assets":[
          {"name":"Netrix-0.2.0-win-x64.zip","size":94371840,"browser_download_url":"https://github.com/o/r/releases/download/v0.2.0/Netrix-0.2.0-win-x64.zip"},
          {"name":"Netrix-0.2.0-win-x64.zip.sha256","size":90,"browser_download_url":"https://github.com/o/r/releases/download/v0.2.0/Netrix-0.2.0-win-x64.zip.sha256"}]}
        """;

    [Fact]
    public void Reads_version_and_assets()
    {
        var info = ReleaseFeed.ParseRelease(Release);
        Assert.NotNull(info);
        Assert.Equal(new Version(0, 2, 0), info.Version);
        Assert.EndsWith(".zip", info.ZipUrl);
        Assert.EndsWith(".sha256", info.ShaUrl);
        Assert.Equal("90 MB", info.SizeText);
        Assert.True(info.Version > new Version(0, 1, 0));
    }

    [Fact]
    public void Release_without_checksum_is_ignored() =>
        Assert.Null(ReleaseFeed.ParseRelease(Release.Replace("win-x64.zip.sha256", "notes.txt")));

    [Fact]
    public void Assets_off_github_are_ignored() =>
        Assert.Null(ReleaseFeed.ParseRelease(Release.Replace("https://github.com/o/r/releases/download/v0.2.0/Netrix-0.2.0-win-x64.zip\"", "https://evil.example/x.zip\"")));

    [Fact]
    public void Odd_tag_is_ignored() =>
        Assert.Null(ReleaseFeed.ParseRelease(Release.Replace("v0.2.0\",\"draft", "latest\",\"draft")));

    [Theory]
    [InlineData("ABCDEF0123456789abcdef0123456789ABCDEF0123456789abcdef0123456789  Netrix.zip")]
    [InlineData("abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789\r\n")]
    [InlineData("abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789 *Netrix.zip")]
    public void Reads_sha256_file(string text) =>
        Assert.Equal("abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789", ReleaseFeed.ReadSha(text));

    [Fact]
    public void Script_quotes_paths_and_keeps_extra_files()
    {
        var script = ReleaseFeed.BuildScript(42, @"C:\Temp\it's", @"C:\Temp\it's\files", @"D:\Netrix", @"C:\logs\update.log");
        Assert.Contains("'C:\\Temp\\it''s\\files'", script);
        Assert.Contains("Wait-Process -Id 42", script);
        Assert.DoesNotContain("/MIR", script); // must not delete zksdk\ or other local files
        Assert.Contains("Netrix.exe", script);
    }

    [Fact]
    public void Signature_covers_the_file_and_the_version()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var q = key.ExportParameters(false).Q;
        var pub = Convert.ToHexString([.. q.X!, .. q.Y!]);
        var sha = new string('a', 64);
        var v = new Version(0, 3, 0);
        var sig = Convert.ToBase64String(key.SignData(Encoding.UTF8.GetBytes(UpdateSignature.Message(v, sha)), HashAlgorithmName.SHA256));

        Assert.True(UpdateSignature.IsValid(v, sha, sig + "\r\n", pub));
        Assert.False(UpdateSignature.IsValid(new Version(9, 0, 0), sha, sig, pub));   // an old zip under a new version
        Assert.False(UpdateSignature.IsValid(v, new string('b', 64), sig, pub));      // another file
        Assert.False(UpdateSignature.IsValid(v, sha, sig));                           // somebody else's key
        Assert.False(UpdateSignature.IsValid(v, sha, "not base64!", pub));
        Assert.False(UpdateSignature.IsValid(v, sha, "", pub));
    }

    [Fact]
    public void Built_in_public_key_is_usable()
    {
        var xy = Convert.FromHexString(UpdateSignature.PublicKey);
        Assert.Equal(64, xy.Length);
        using var key = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = xy[..32], Y = xy[32..] } }); // throws when not on the curve
    }

    [Fact]
    public void Signature_file_is_found_in_the_release()
    {
        Assert.Null(ReleaseFeed.ParseRelease(Release)!.SignatureUrl);
        var signed = Release.Replace("{\"name\":\"Netrix-0.2.0-win-x64.zip.sha256\"",
            "{\"name\":\"Netrix-0.2.0-win-x64.zip.sig\",\"size\":88,\"browser_download_url\":\"https://github.com/o/r/x.zip.sig\"},{\"name\":\"Netrix-0.2.0-win-x64.zip.sha256\"");
        Assert.Equal("https://github.com/o/r/x.zip.sig", ReleaseFeed.ParseRelease(signed)!.SignatureUrl);
    }
}

/// <summary>Runs the real update script on a pretend install folder.</summary>
public class UpdateScriptTests
{
    private static async Task<(string App, string Log, string Work)> Run(bool lockOneFile)
    {
        var dir = Path.Combine(Path.GetTempPath(), "netrix it's " + Guid.NewGuid().ToString("N"));
        string app = Path.Combine(dir, "app"), work = Path.Combine(dir, "work"), files = Path.Combine(work, "files"), log = Path.Combine(dir, "update.log");
        Directory.CreateDirectory(Path.Combine(app, "zksdk"));
        Directory.CreateDirectory(Path.Combine(files, "sub"));
        var harmless = Path.Combine(Environment.SystemDirectory, "whoami.exe"); // stands in for Netrix.exe: runs and exits
        File.Copy(harmless, Path.Combine(app, "Netrix.exe"));
        File.Copy(harmless, Path.Combine(files, "Netrix.exe"));
        File.WriteAllText(Path.Combine(app, "a.dll"), "old a");
        File.WriteAllText(Path.Combine(app, "z.dll"), "old z");
        File.WriteAllText(Path.Combine(app, "zksdk", "own.dll"), "own");
        File.WriteAllText(Path.Combine(files, "a.dll"), "new a!");
        File.WriteAllText(Path.Combine(files, "z.dll"), "new z!");
        File.WriteAllText(Path.Combine(files, "sub", "added.dll"), "added");
        var script = Path.Combine(work, "apply.ps1");
        File.WriteAllText(script, ReleaseFeed.BuildScript(999_999_996, work, files, app, log), Encoding.UTF8);

        using (lockOneFile ? new FileStream(Path.Combine(app, "z.dll"), FileMode.Open, FileAccess.Read, FileShare.Read) : null)
        {
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("powershell.exe",
                ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script]) { UseShellExecute = false, CreateNoWindow = true })!;
            await p.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(50)).Token);
        }
        return (app, File.ReadAllText(log), work);
    }

    [Fact]
    public async Task Update_replaces_files_keeps_extras_and_cleans_up()
    {
        var (app, log, work) = await Run(lockOneFile: false);
        Assert.Contains("Update copied.", log);
        Assert.Equal("new a!", File.ReadAllText(Path.Combine(app, "a.dll")));
        Assert.Equal("added", File.ReadAllText(Path.Combine(app, "sub", "added.dll")));
        Assert.Equal("own", File.ReadAllText(Path.Combine(app, "zksdk", "own.dll")));
        Assert.False(Directory.Exists(work));
    }

    [Fact]
    public async Task Failed_update_puts_the_old_files_back()
    {
        var (app, log, _) = await Run(lockOneFile: true);
        Assert.Contains("Update failed", log);
        Assert.Contains("previous version was put back", log);
        Assert.Equal("old a", File.ReadAllText(Path.Combine(app, "a.dll")));
        Assert.Equal("old z", File.ReadAllText(Path.Combine(app, "z.dll")));
    }
}
