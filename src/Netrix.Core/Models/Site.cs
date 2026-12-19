namespace Netrix.Core.Models;

/// <summary>A customer location: its devices, networks, notes and saved passwords.</summary>
public class Site
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public required string Name { get; set; }
    public string? ClientName { get; set; }
    public string? Address { get; set; }
    public string? Contact { get; set; }
    public string? Notes { get; set; }

    /// <summary>Known subnets at this site in CIDR form, e.g. "192.168.1.0/24".</summary>
    public List<string> Subnets { get; set; } = [];

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastVisitAt { get; set; }

    public List<Device> Devices { get; set; } = [];
    public List<Credential> Credentials { get; set; } = [];
}
