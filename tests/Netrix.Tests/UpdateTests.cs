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
        var script = ReleaseFeed.BuildScript(42, @"C:\Temp\it's\files", @"D:\Netrix", @"C:\logs\update.log");
        Assert.Contains("'C:\\Temp\\it''s\\files'", script);
        Assert.Contains("Wait-Process -Id 42", script);
        Assert.DoesNotContain("/MIR", script); // must not delete zksdk\ or other local files
        Assert.Contains("Netrix.exe", script);
    }
}
