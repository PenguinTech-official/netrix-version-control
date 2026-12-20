using Netrix.Core.Brands;

namespace Netrix.Devices.Cameras;

/// <summary>
/// Talks to one camera, NVR or DVR. Features a device or protocol can't do are absent from
/// <see cref="Features"/>, and calling them throws <see cref="NotSupportedException"/>.
/// </summary>
public interface ICameraDriver : IDisposable
{
    BrandFamily Family { get; }
    string Protocol { get; }
    CameraFeatures Features { get; }
    DeviceEndpoint Endpoint { get; }

    /// <summary>True after a settings change the device says needs a reboot to take effect.</summary>
    bool NeedsReboot { get; }

    /// <summary>Shown next to firmware upgrade when this protocol's upgrade path hasn't been proven on hardware.</summary>
    string? FirmwareNote { get; }

    Task<CameraInfo> GetInfoAsync(CancellationToken ct = default);
    Task<IReadOnlyList<VideoChannel>> GetChannelsAsync(CancellationToken ct = default);
    Task<byte[]> GetSnapshotAsync(int channel, CancellationToken ct = default);

    Task<DateTime?> GetTimeAsync(CancellationToken ct = default);
    /// <summary>Sets the device clock to this local wall-clock time (time zone left as configured).</summary>
    Task SetTimeAsync(DateTime localTime, CancellationToken ct = default);

    Task<NetworkSettings> GetNetworkAsync(CancellationToken ct = default);
    Task SetNetworkAsync(NetworkSettings settings, CancellationToken ct = default);

    Task<IReadOnlyList<StreamSettings>> GetStreamsAsync(int channel, CancellationToken ct = default);
    Task SetStreamAsync(StreamSettings settings, CancellationToken ct = default);

    Task<IReadOnlyList<StorageDisk>> GetStorageAsync(CancellationToken ct = default);

    /// <summary>Downloads the device's configuration file (for restore in the device's own web page).</summary>
    Task<byte[]> BackupConfigAsync(CancellationToken ct = default);

    Task UpgradeFirmwareAsync(Stream firmware, long length, IProgress<UpgradeProgress> progress, CancellationToken ct = default);

    Task RebootAsync(CancellationToken ct = default);
}
