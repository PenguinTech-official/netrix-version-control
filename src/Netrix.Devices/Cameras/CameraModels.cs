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
    Ptz = 4096,
    Image = 8192,
    Users = 16384,
    /// <summary>NVR / DVR: list, add and remove the IP cameras on its channels.</summary>
    NvrCameras = 32768,
}

/// <summary>Picture adjustments, each 0-100 (null when the device doesn't have it).</summary>
public sealed record ImageSettings(int Channel, int? Brightness, int? Contrast, int? Saturation, int? Sharpness);

public enum CameraUserLevel { Administrator, Operator, User }

/// <summary>A login on the camera/NVR. <see cref="Id"/> is the device's own key (Hikvision id, ONVIF/Dahua name).</summary>
public sealed record CameraUser(string Id, string Name, CameraUserLevel Level)
{
    public string LevelText => Level switch
    {
        CameraUserLevel.Administrator => "Administrator",
        CameraUserLevel.Operator => "Operator",
        _ => "User / viewer",
    };
}

/// <summary>Checks for a new camera user's name and password before sending them.</summary>
public static class CameraUserRules
{
    public static string? Validate(string name, string password)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 32) return "User name is required (up to 32 characters).";
        if (name.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.')))
            return "Use only letters, digits, _ - . in the user name.";
        if (password.Length < 8 || password.Length > 16)
            return "Password must be 8-16 characters (most cameras refuse others).";
        var kinds = new[] { password.Any(char.IsAsciiDigit), password.Any(char.IsAsciiLetterLower), password.Any(char.IsAsciiLetterUpper),
            password.Any(c => !char.IsAsciiLetterOrDigit(c)) }.Count(k => k);
        if (kinds < 2) return "Mix at least two of: digits, lowercase, uppercase, symbols (cameras reject weak passwords).";
        if (password.Contains(name, StringComparison.OrdinalIgnoreCase)) return "The password must not contain the user name.";
        return null;
    }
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
public sealed class DeviceException(string message, Exception? inner = null, bool isAuthFailure = false, int? httpStatus = null)
    : Exception(message, inner)
{
    /// <summary>The HTTP status the device answered with; null when it didn't answer at all.</summary>
    public int? HttpStatus { get; } = httpStatus;
    public bool IsAuthFailure { get; } = isAuthFailure;
}

/// <summary>How an NVR talks to the IP camera on one of its channels.</summary>
public enum NvrCameraProtocol { Hikvision, Dahua, Onvif }

/// <summary>An IP camera on one NVR channel (1-based).</summary>
public sealed record NvrCamera(int Channel, string? Name, string? Address, int? Port, string? Protocol, string? UserName, bool? Online)
{
    public string StatusText => Online switch { true => "Online", false => "Offline", _ => "–" };
}

/// <summary>A camera to add to an NVR.</summary>
public sealed record NvrCameraSpec(string Address, int Port, string UserName, string Password, NvrCameraProtocol Protocol, string? Name = null)
{
    public override string ToString() => $"{UserName}@{Address}:{Port} ({Protocol})"; // keeps the password out of logs

    /// <summary>The port an NVR uses for each protocol by default.</summary>
    public static int DefaultPort(NvrCameraProtocol p) => p switch { NvrCameraProtocol.Hikvision => 8000, NvrCameraProtocol.Dahua => 37777, _ => 80 };
}
