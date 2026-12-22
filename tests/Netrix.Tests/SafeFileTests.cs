using Netrix.Core;
using Xunit;

namespace Netrix.Tests;

public class SafeFileTests
{
    [Fact]
    public void Writes_whole_files_and_sets_damaged_ones_aside()
    {
        var dir = Path.Combine(Path.GetTempPath(), "netrix-safe-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "settings.json");
        Assert.True(SafeFile.TryWrite(path, "one"));
        Assert.True(SafeFile.TryWrite(path, "two"));
        Assert.Equal("two", File.ReadAllText(path));
        Assert.Single(Directory.GetFiles(dir)); // no temporary file left

        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.False(SafeFile.TryWrite(path, "three")); // in use: reported, not thrown
        Assert.Equal("two", File.ReadAllText(path));

        SafeFile.SetAside(path);
        Assert.False(File.Exists(path));
        Assert.True(File.Exists(path + ".damaged"));
        Directory.Delete(dir, true);
    }

    [Fact]
    public void Crash_log_keeps_the_details_and_stays_small()
    {
        var dir = Path.Combine(Path.GetTempPath(), "netrix-log-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "netrix.log");
        CrashLog.Write(path, "Start-up failed", new InvalidOperationException("no such table"));
        Assert.Contains("no such table", File.ReadAllText(path));
        File.WriteAllText(path, new string('x', 1_100_000));
        CrashLog.Write(path, "Next", new Exception("later"));
        Assert.True(new FileInfo(path).Length < 10_000);
        Assert.True(File.Exists(path + ".old"));
        Directory.Delete(dir, true);
    }
}
