namespace Netrix.Core.Cctv;

public enum VideoCodec { H264, H265, H265Plus }

/// <summary>A camera resolution with its usual main-stream bitrate at 25 fps, H.264, normal scene.</summary>
public sealed record Resolution(string Name, int H264Kbps)
{
    public override string ToString() => Name;
}

/// <summary>Storage, bandwidth and PoE sums for CCTV jobs. Bitrates are typical defaults, not guarantees.</summary>
public static class CctvCalc
{
    public static IReadOnlyList<Resolution> Resolutions { get; } =
    [
        new("2 MP (1080p)", 4096),
        new("3 MP", 5120),
        new("4 MP (1440p)", 6144),
        new("5 MP", 8192),
        new("6 MP", 9216),
        new("8 MP (4K)", 12288),
        new("960H / D1 (analog)", 1024),
    ];

    /// <summary>How much the codec shrinks H.264 (H.265 about half, H.265+/Smart codec about a quarter).</summary>
    public static double CodecFactor(VideoCodec codec) => codec switch
    {
        VideoCodec.H265 => 0.5,
        VideoCodec.H265Plus => 0.25,
        _ => 1.0,
    };

    /// <summary>Main-stream bitrate in kbps for a resolution, codec and frame rate.</summary>
    public static int SuggestKbps(Resolution resolution, VideoCodec codec, int fps)
    {
        fps = Math.Clamp(fps, 1, 30);
        var kbps = resolution.H264Kbps * CodecFactor(codec) * (0.4 + 0.6 * fps / 25.0);
        return (int)(Math.Round(kbps / 128) * 128);
    }

    /// <summary>Terabytes (10¹² bytes, as disks are sold) for the cameras over a number of days.</summary>
    public static double StorageTb(int cameras, int kbps, double days, double recordPercent = 100) =>
        cameras * (kbps * 1000.0 / 8) * 86_400 * days * Math.Clamp(recordPercent, 1, 100) / 100 / 1e12;

    /// <summary>Days of recording that fit on <paramref name="diskTb"/> after formatting overhead.</summary>
    public static double DaysOnDisk(double diskTb, int cameras, int kbps, double recordPercent = 100)
    {
        var perDay = StorageTb(cameras, kbps, 1, recordPercent);
        return perDay <= 0 ? 0 : diskTb * UsableFraction / perDay;
    }

    /// <summary>Formatted disks lose about 7% (TB vs TiB plus the file system).</summary>
    public const double UsableFraction = 0.93;

    /// <summary>Disk size to buy, rounded up to a common size, including formatting overhead.</summary>
    public static double SuggestDiskTb(double neededTb)
    {
        double[] sizes = [1, 2, 3, 4, 6, 8, 10, 12, 14, 16, 18, 20, 22, 24];
        var raw = neededTb / UsableFraction;
        foreach (var s in sizes) if (s >= raw) return s;
        return Math.Ceiling(raw);
    }

    /// <summary>Total megabits per second for <paramref name="cameras"/> streams.</summary>
    public static double TotalMbps(int cameras, int kbps) => cameras * kbps / 1000.0;

    /// <summary>
    /// Uplink sizing: link speed in Mbps; streams beyond about 70% of the link start to drop frames.
    /// Returns the percentage used.
    /// </summary>
    public static double LinkUsePercent(double totalMbps, double linkMbps) => linkMbps <= 0 ? 0 : totalMbps / linkMbps * 100;

    /// <summary>PoE power used and how much of the switch budget it takes.</summary>
    public static (double Watts, double Percent) PoeUse(IEnumerable<(int Count, double Watts)> loads, double budgetWatts)
    {
        var watts = loads.Sum(l => Math.Max(0, l.Count) * Math.Max(0, l.Watts));
        return (watts, budgetWatts <= 0 ? 0 : watts / budgetWatts * 100);
    }

    /// <summary>
    /// Rough longest run for PoE over copper before voltage drop matters (802.3 allows 100 m;
    /// beyond that use a PoE extender). Kept here so the UI says the same thing everywhere.
    /// </summary>
    public const int PoeMaxMetres = 100;
}
