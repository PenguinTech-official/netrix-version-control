using System.Security.Cryptography;
using System.Text;
using Konscious.Security.Cryptography;

namespace Netrix.Data.Vault;

/// <summary>
/// Argon2id key derivation and AES-256-GCM encryption for saved passwords.
/// Blob format: [1 byte version][12 byte nonce][16 byte tag][ciphertext].
/// </summary>
public static class VaultCrypto
{
    public const byte FormatVersion = 1;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    public const int KeySize = 32;

    public sealed record KdfParameters(int MemoryKiB, int Iterations, int Parallelism)
    {
        /// <summary>~0.5 s on a typical laptop; strong against offline guessing.</summary>
        public static KdfParameters Default { get; } = new(64 * 1024, 3, 4);
    }

    public static byte[] NewSalt() => RandomNumberGenerator.GetBytes(16);

    public static byte[] DeriveKey(string password, byte[] salt, KdfParameters p)
    {
        var bytes = Encoding.UTF8.GetBytes(password);
        try
        {
            using var argon = new Argon2id(bytes)
            {
                Salt = salt,
                MemorySize = p.MemoryKiB,
                Iterations = p.Iterations,
                DegreeOfParallelism = p.Parallelism,
            };
            return argon.GetBytes(KeySize);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    /// <param name="associatedData">Binds the blob to its owner (e.g. the credential id) so blobs can't be swapped.</param>
    public static byte[] Encrypt(byte[] key, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData)
    {
        var blob = new byte[1 + NonceSize + TagSize + plaintext.Length];
        blob[0] = FormatVersion;
        var nonce = blob.AsSpan(1, NonceSize);
        var tag = blob.AsSpan(1 + NonceSize, TagSize);
        var cipher = blob.AsSpan(1 + NonceSize + TagSize);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(nonce, plaintext, cipher, tag, associatedData);
        return blob;
    }

    /// <exception cref="CryptographicException">Wrong key, tampered or swapped blob.</exception>
    public static byte[] Decrypt(byte[] key, byte[] blob, ReadOnlySpan<byte> associatedData)
    {
        if (blob.Length < 1 + NonceSize + TagSize || blob[0] != FormatVersion)
            throw new CryptographicException("Unknown vault data format.");

        var nonce = blob.AsSpan(1, NonceSize);
        var tag = blob.AsSpan(1 + NonceSize, TagSize);
        var cipher = blob.AsSpan(1 + NonceSize + TagSize);
        var plain = new byte[cipher.Length];
        using var aes = new AesGcm(key, TagSize);
        aes.Decrypt(nonce, cipher, tag, plain, associatedData);
        return plain;
    }
}
