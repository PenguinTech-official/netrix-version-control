using Netrix.Core.Brands;

namespace Netrix.Core.Models;

/// <summary>A device saved to a site (usually from a scan).</summary>
public class Device
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SiteId { get; set; }

    public string? DisplayName { get; set; }
    public string? IpAddress { get; set; }
    /// <summary>Normalised MAC, "AA:BB:CC:DD:EE:FF".</summary>
    public string? MacAddress { get; set; }

    public DeviceKind Kind { get; set; }
    /// <summary>Brand as shown to the user (e.g. "CP Plus").</summary>
    public string? Brand { get; set; }
    /// <summary>Protocol family used to talk to it (e.g. Dahua for CP Plus).</summary>
    public BrandFamily Family { get; set; }
    public string? Model { get; set; }
    public string? SerialNumber { get; set; }
    public string? Firmware { get; set; }
    /// <summary>Open TCP ports, comma separated.</summary>
    public string? OpenPorts { get; set; }
    public string? Location { get; set; }
    public string? Notes { get; set; }

    /// <summary>Optional credential from the site vault used to log in.</summary>
    public Guid? CredentialId { get; set; }

    public DateTimeOffset FirstSeenAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastSeenAt { get; set; } = DateTimeOffset.UtcNow;
}
