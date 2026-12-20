using System.Security.Cryptography;
using System.Text;

namespace Netrix.Data.Vault;

/// <summary>
/// Password-protected file: magic + KDF settings + salt + AES-256-GCM blob (Argon2id key, same as the vault).
/// Used for vault backups and biometric user backups (fingerprint templates are personal data).
/// </summary>
public static class EncryptedFile
{
    private const int Version = 1;

    public static byte[] Protect(string magic, string password, byte[] content, VaultCrypto.KdfParameters? kdf = null)
    {
        if (password.Length < 8) throw new ArgumentException("Use a backup password of at least 8 characters.", nameof(password));
        kdf ??= VaultCrypto.KdfParameters.Default;
        var salt = VaultCrypto.NewSalt();
        var key = VaultCrypto.DeriveKey(password, salt, kdf);
        try
        {
            var header = Header(magic, kdf, salt);
            var blob = VaultCrypto.Encrypt(key, content, header);
            return [.. header, .. blob];
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <exception cref="InvalidDataException">Not this kind of file.</exception>
    /// <exception cref="CryptographicException">Wrong password or damaged file.</exception>
    public static byte[] Unprotect(string magic, string password, byte[] file)
    {
        var m = Encoding.ASCII.GetBytes(magic);
        if (file.Length < m.Length + 1 + 12 + 16 || !file.AsSpan(0, m.Length).SequenceEqual(m))
            throw new InvalidDataException("This isn't a Netrix backup of the expected kind.");
        using var ms = new MemoryStream(file, m.Length, file.Length - m.Length);
        using var br = new BinaryReader(ms);
        if (br.ReadByte() != Version) throw new InvalidDataException("This backup was made by a newer Netrix.");
        var kdf = new VaultCrypto.KdfParameters(br.ReadInt32(), br.ReadInt32(), br.ReadInt32());
        if (kdf.MemoryKiB is < 8 * 1024 or > 1024 * 1024 || kdf.Iterations is < 1 or > 20 || kdf.Parallelism is < 1 or > 16)
            throw new InvalidDataException("The backup header is damaged.");
        var salt = br.ReadBytes(16);
        var headerLength = (int)ms.Position + m.Length;
        var key = VaultCrypto.DeriveKey(password, salt, kdf);
        try
        {
            return VaultCrypto.Decrypt(key, file[headerLength..], file.AsSpan(0, headerLength));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static byte[] Header(string magic, VaultCrypto.KdfParameters kdf, byte[] salt)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write(Encoding.ASCII.GetBytes(magic));
        bw.Write((byte)Version);
        bw.Write(kdf.MemoryKiB);
        bw.Write(kdf.Iterations);
        bw.Write(kdf.Parallelism);
        bw.Write(salt);
        bw.Flush();
        return ms.ToArray();
    }
}
