namespace Netrix.Core.Models;

public enum CredentialKind
{
    Device = 0,
    DeviceGroup,
    App,
    Cloud,
    Other,
}

/// <summary>
/// A saved password for a device or app at a site. The secret is stored only
/// in encrypted form; encryption is done by the vault service (Phase 1).
/// </summary>
public class Credential
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid SiteId { get; set; }

    public required string Title { get; set; }
    public CredentialKind Kind { get; set; }
    public string? Username { get; set; }
    /// <summary>Encrypted password blob (nonce + ciphertext + tag). Never plaintext.</summary>
    public byte[]? EncryptedSecret { get; set; }
    public string? Url { get; set; }
    public string? Notes { get; set; }

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
