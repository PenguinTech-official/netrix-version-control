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

    /// <summary>
    /// True when the device has a recording on <paramref name="channel"/> between the two local
    /// times, false when it searched and found none, null when this protocol can't search.
    /// </summary>
    Task<bool?> HasRecordingAsync(int channel, DateTime from, DateTime to, CancellationToken ct = default) =>
        Task.FromResult<bool?>(null);

    // ---- PTZ (speeds -1..1; zoom > 0 = in) --------------------------------------------------

    Task PtzMoveAsync(int channel, double pan, double tilt, double zoom, CancellationToken ct = default) =>
        throw new NotSupportedException("PTZ isn't available over " + Protocol + ".");

    Task PtzStopAsync(int channel, CancellationToken ct = default) =>
        throw new NotSupportedException("PTZ isn't available over " + Protocol + ".");

    Task PtzGotoPresetAsync(int channel, int preset, CancellationToken ct = default) =>
        throw new NotSupportedException("PTZ isn't available over " + Protocol + ".");

    // ---- Image (0-100) -------------------------------------------------------------------

    Task<ImageSettings> GetImageAsync(int channel, CancellationToken ct = default) =>
        throw new NotSupportedException("Image settings aren't available over " + Protocol + ".");

    Task SetImageAsync(ImageSettings settings, CancellationToken ct = default) =>
        throw new NotSupportedException("Image settings aren't available over " + Protocol + ".");

    // ---- Device users --------------------------------------------------------------------

    Task<IReadOnlyList<CameraUser>> GetUsersAsync(CancellationToken ct = default) =>
        throw new NotSupportedException("User management isn't available over " + Protocol + ".");

    Task AddUserAsync(string name, string password, CameraUserLevel level, CancellationToken ct = default) =>
        throw new NotSupportedException("User management isn't available over " + Protocol + ".");

    Task SetUserPasswordAsync(CameraUser user, string newPassword, CancellationToken ct = default) =>
        throw new NotSupportedException("User management isn't available over " + Protocol + ".");

    Task DeleteUserAsync(CameraUser user, CancellationToken ct = default) =>
        throw new NotSupportedException("User management isn't available over " + Protocol + ".");

    // ---- NVR channels ----------------------------------------------------------------------

    /// <summary>The IP cameras added to this NVR / DVR, one per channel.</summary>
    Task<IReadOnlyList<NvrCamera>> GetNvrCamerasAsync(CancellationToken ct = default) =>
        throw new NotSupportedException("Adding cameras isn't available over " + Protocol + ".");

    Task AddNvrCameraAsync(NvrCameraSpec camera, CancellationToken ct = default) =>
        throw new NotSupportedException("Adding cameras isn't available over " + Protocol + ".");

    Task RemoveNvrCameraAsync(NvrCamera camera, CancellationToken ct = default) =>
        throw new NotSupportedException("Removing cameras isn't available over " + Protocol + ".");
}
