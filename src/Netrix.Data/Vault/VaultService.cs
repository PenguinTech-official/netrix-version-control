using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Netrix.Core.Models;

namespace Netrix.Data.Vault;

public enum VaultState { NotSetUp, Locked, Unlocked }

/// <summary>
/// Holds the vault key in memory while unlocked. Passwords are encrypted per credential
/// with AES-256-GCM using a key derived from the master password (Argon2id).
/// The master password itself is never stored. There is no recovery if it is lost.
/// </summary>
public sealed class VaultService(IDbContextFactory<NetrixDbContext> dbFactory)
{
    private static readonly byte[] VerifierPlaintext = "netrix-vault-v1"u8.ToArray();
    private static readonly byte[] VerifierAad = "verifier"u8.ToArray();

    private readonly object _gate = new();
    private byte[]? _key;

    public event Action<VaultState>? StateChanged;

    public DateTimeOffset LastActivity { get; private set; } = DateTimeOffset.Now;

    public bool IsUnlocked
    {
        get { lock (_gate) return _key is not null; }
    }

    public async Task<VaultState> GetStateAsync()
    {
        if (IsUnlocked) return VaultState.Unlocked;
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.VaultMeta.AnyAsync() ? VaultState.Locked : VaultState.NotSetUp;
    }

    /// <summary>Creates the vault with a new master password and leaves it unlocked.</summary>
    public async Task SetUpAsync(string masterPassword)
    {
        ValidateNewPassword(masterPassword);
        await using var db = await dbFactory.CreateDbContextAsync();
        if (await db.VaultMeta.AnyAsync())
            throw new InvalidOperationException("The vault is already set up.");

        var p = VaultCrypto.KdfParameters.Default;
        var salt = VaultCrypto.NewSalt();
        var key = await Task.Run(() => VaultCrypto.DeriveKey(masterPassword, salt, p));

        db.VaultMeta.Add(new VaultMeta
        {
            Salt = salt,
            MemoryKiB = p.MemoryKiB,
            Iterations = p.Iterations,
            Parallelism = p.Parallelism,
            Verifier = VaultCrypto.Encrypt(key, VerifierPlaintext, VerifierAad),
        });
        await db.SaveChangesAsync();
        SetKey(key);
    }

    /// <returns>False when the password is wrong.</returns>
    public async Task<bool> UnlockAsync(string masterPassword)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var meta = await db.VaultMeta.AsNoTracking().SingleOrDefaultAsync()
            ?? throw new InvalidOperationException("The vault has not been set up.");
        if (await TryKeyAsync(meta, masterPassword) is not { } key) return false;
        SetKey(key);
        return true;
    }

    /// <summary>
    /// Changes the master password: every saved password is encrypted again with the new key, in one transaction, so
    /// either all of it changes or nothing does. Returns null when <paramref name="current"/> is wrong, else how many
    /// damaged entries (already unreadable before) were left as they were.
    /// </summary>
    public async Task<int?> ChangePasswordAsync(string current, string next)
    {
        ValidateNewPassword(next);
        await using var db = await dbFactory.CreateDbContextAsync();
        var meta = await db.VaultMeta.SingleOrDefaultAsync() ?? throw new InvalidOperationException("The vault has not been set up.");
        if (await TryKeyAsync(meta, current) is not { } oldKey) return null;

        var p = VaultCrypto.KdfParameters.Default;
        var salt = VaultCrypto.NewSalt();
        var newKey = await Task.Run(() => VaultCrypto.DeriveKey(next, salt, p));
        var damaged = 0;
        try
        {
            foreach (var c in await db.Credentials.Where(c => c.EncryptedSecret != null).ToListAsync())
            {
                if (c.EncryptedSecret is not { Length: > 0 } blob) continue;
                var owner = c.Id.ToByteArray();
                byte[] plain;
                try { plain = VaultCrypto.Decrypt(oldKey, blob, owner); }
                catch (CryptographicException) { damaged++; continue; }
                c.EncryptedSecret = VaultCrypto.Encrypt(newKey, plain, owner);
                CryptographicOperations.ZeroMemory(plain);
            }
            meta.Salt = salt;
            meta.MemoryKiB = p.MemoryKiB;
            meta.Iterations = p.Iterations;
            meta.Parallelism = p.Parallelism;
            meta.Verifier = VaultCrypto.Encrypt(newKey, VerifierPlaintext, VerifierAad);
            await db.SaveChangesAsync(); // one transaction
        }
        catch
        {
            CryptographicOperations.ZeroMemory(newKey);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(oldKey);
        }
        SetKey(newKey);
        return damaged;
    }

    /// <summary>The key for this password, or null when it's wrong.</summary>
    private static async Task<byte[]?> TryKeyAsync(VaultMeta meta, string masterPassword)
    {
        var key = await Task.Run(() => VaultCrypto.DeriveKey(masterPassword, meta.Salt,
            new VaultCrypto.KdfParameters(meta.MemoryKiB, meta.Iterations, meta.Parallelism)));
        try
        {
            if (CryptographicOperations.FixedTimeEquals(VaultCrypto.Decrypt(key, meta.Verifier, VerifierAad), VerifierPlaintext)) return key;
        }
        catch (CryptographicException) { }
        CryptographicOperations.ZeroMemory(key);
        return null;
    }

    public void Lock()
    {
        lock (_gate)
        {
            if (_key is null) return;
            CryptographicOperations.ZeroMemory(_key);
            _key = null;
        }
        StateChanged?.Invoke(VaultState.Locked);
    }

    /// <summary>Call on user activity in the vault so auto-lock counts from the last use.</summary>
    public void Touch() => LastActivity = DateTimeOffset.Now;

    public byte[] EncryptSecret(Guid ownerId, string secret)
    {
        var plain = Encoding.UTF8.GetBytes(secret);
        try
        {
            // Inside the lock: Lock() wipes the key, and encrypting with a wiped key would lose the password.
            lock (_gate) return VaultCrypto.Encrypt(RequireKey(), plain, ownerId.ToByteArray());
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
            Touch();
        }
    }

    public string DecryptSecret(Guid ownerId, byte[] blob)
    {
        Touch();
        lock (_gate) return Encoding.UTF8.GetString(VaultCrypto.Decrypt(RequireKey(), blob, ownerId.ToByteArray()));
    }

    public static void ValidateNewPassword(string password)
    {
        if (string.IsNullOrEmpty(password) || password.Length < 8)
            throw new ArgumentException("Use at least 8 characters for the master password.");
    }

    private byte[] RequireKey()
    {
        lock (_gate)
            return _key ?? throw new InvalidOperationException("The vault is locked.");
    }

    private void SetKey(byte[] key)
    {
        lock (_gate)
        {
            if (_key is not null) CryptographicOperations.ZeroMemory(_key);
            _key = key;
        }
        Touch();
        StateChanged?.Invoke(VaultState.Unlocked);
    }
}
