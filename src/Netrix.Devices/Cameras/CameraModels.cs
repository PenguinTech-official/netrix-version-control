using Netrix.Core.Brands;
using Netrix.Core.Models;

namespace Netrix.Devices.Cameras;

/// <summary>Where and how to log in to a device. The password lives only in memory while connected.</summary>
public sealed record DeviceEndpoint(string Host, string Username, string Password, int HttpPort = 80, bool UseHttps = false, int RtspPort = 554)
{
    public Uri BaseUri => new UriBuilder(UseHttps ? "https" : "http", Host, HttpPort).Uri;

    // Keep the password out of logs and debugger displays.
    public override string ToString() => $"{Username}@{Host}:{HttpPort}";
}

[Flags]
public enum CameraFeatures
{
    None = 0,
    LiveView = 1,
    Snapshot = 2,
    TimeRead = 4,
    TimeSet = 8,
    NetworkRead = 16,
    NetworkSet = 32,
    StreamRead = 64,
    StreamSet = 128,
    Storage = 256,
    ConfigBackup = 512,
    FirmwareUpgrade = 1024,
    Reboot = 2048,
}

public sealed record CameraInfo(
    BrandFamily Family,
    string Protocol,
    DeviceKind Kind,
    string? DeviceName,
    string? Manufacturer,
    string? Model,
    string? SerialNumber,
    string? MacAddress,
    string? Firmware,
    string? FirmwareDate,
    string? HardwareVersion);

/// <summary>A video channel: the camera itself, or one input of an NVR/DVR.</summary>
public sealed record VideoChannel(
    int Number,
    string Name,
    bool? Online,
    string? SourceAddress,
    Uri? MainStream,
    Uri? SubStream,
    string? Note = null);

public sealed record NetworkSettings(
    bool Dhcp,
    string? IpAddress,
    string? SubnetMask,
    string? Gateway,
    string? Dns1,
    string? Dns2);

public enum BitrateMode { Unknown, Constant, Variable }

/// <summary>Encoding of one stream (main or sub) of a channel.</summary>
public sealed record StreamSettings(
    int Channel,
    bool IsMain,
    string? Codec,
    int? Width,
    int? Height,
    int? FrameRate,
    BitrateMode BitrateMode,
    int? BitrateKbps,
    int? Gop,
    IReadOnlyList<string> CodecOptions,
    IReadOnlyList<(int Width, int Height)> ResolutionOptions)
{
    public string ResolutionText => Width is null || Height is null ? "—" : $"{Width}×{Height}";
}

public sealed record StorageDisk(
    string Id,
    string Name,
    string Status,
    bool IsHealthy,
    long? CapacityMb,
    long? FreeMb,
    string? Type);

public enum UpgradeStage { Uploading, Installing, Rebooting, Done }

public sealed record UpgradeProgress(UpgradeStage Stage, int Percent, string Message);

/// <summary>A device answered with an error. <see cref="Message"/> is written for the technician.</summary>
public sealed class DeviceException(string message, Exception? inner = null, bool isAuthFailure = false)
    : Exception(message, inner)
{
    public bool IsAuthFailure { get; } = isAuthFailure;
}
