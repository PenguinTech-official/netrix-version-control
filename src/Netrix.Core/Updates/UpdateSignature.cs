using System.Security.Cryptography;
using System.Text;

namespace Netrix.Core.Updates;

/// <summary>
/// Checks that a release was made with the owner's private key (kept off GitHub by tools\release.ps1). The version is
/// part of what is signed, so an old signed zip can't be offered again as a new release.
/// </summary>
public static class UpdateSignature
{
    /// <summary>X and Y of the P-256 public key, in hex. Printed by tools\new-signing-key.ps1.</summary>
    public const string PublicKey = "86709EF07E0B3DEA9F8F30F899C2618A1C231242B128F903B1446D7CB9D8C2775EBDA55DE531E2C40B6D70C8C1CF026E6C17DE62D370D1B81A79BF9E3E51067B";

    /// <summary>The exact text that is signed. tools\release.ps1 builds the same.</summary>
    public static string Message(Version version, string sha256) => $"Netrix update {version.ToString(3)} {sha256.ToLowerInvariant()}";

    public static bool IsValid(Version version, string sha256, string signature, string publicKey = PublicKey)
    {
        try
        {
            var xy = Convert.FromHexString(publicKey);
            if (xy.Length != 64) return false;
            using var key = ECDsa.Create(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, Q = new ECPoint { X = xy[..32], Y = xy[32..] } });
            return key.VerifyData(Encoding.UTF8.GetBytes(Message(version, sha256)), Convert.FromBase64String(signature.Trim()), HashAlgorithmName.SHA256);
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException) { return false; }
    }
}
