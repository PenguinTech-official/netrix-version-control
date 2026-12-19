namespace Netrix.Core.Models;

/// <summary>
/// The vault's key-derivation settings and a verifier that proves a master password is
/// right without storing it. There is only ever one row.
/// </summary>
public class VaultMeta
{
    public int Id { get; set; } = 1;
    public required byte[] Salt { get; set; }
    public int MemoryKiB { get; set; }
    public int Iterations { get; set; }
    public int Parallelism { get; set; }
    /// <summary>A known value encrypted with the derived key.</summary>
    public required byte[] Verifier { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
