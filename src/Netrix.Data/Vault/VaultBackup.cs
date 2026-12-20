using System.Security.Cryptography;
using System.Text.Json;
using Netrix.Core.Models;

namespace Netrix.Data.Vault;

/// <summary>
/// Whole-database backup: every site with its devices and saved passwords, in one password-protected file.
/// Passwords are decrypted from this PC's vault and re-encrypted under the backup password, so the file can be
/// restored on another PC with a different vault master password.
/// </summary>
public sealed class VaultBackup(SiteRepository repo, VaultService vault)
{
    public const string Magic = "NETRIXVLT";
    public const string Extension = ".nxvault";

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    internal sealed record CredentialDto(Guid Id, string Title, CredentialKind Kind, string? Username, string? Password, string? Url, string? Notes,
        DateTimeOffset UpdatedAt);

    internal sealed record SiteDto(Site Site, List<Device> Devices, List<CredentialDto> Credentials);

    internal sealed record BackupDto(int Version, DateTimeOffset Created, string Machine, List<SiteDto> Sites);

    public sealed record Summary(int Sites, int Devices, int Passwords);

    public sealed record RestoreResult(int SitesAdded, int SitesKept, int DevicesAdded, int DevicesUpdated, int PasswordsAdded, int PasswordsKept);

    public async Task<(byte[] File, Summary Summary)> CreateAsync(string backupPassword, VaultCrypto.KdfParameters? kdf = null)
    {
        if (!vault.IsUnlocked) throw new InvalidOperationException("Unlock the vault first: saved passwords are included in the backup.");
        var dto = new BackupDto(1, DateTimeOffset.Now, Environment.MachineName, []);
        foreach (var summary in await repo.ListSitesAsync())
        {
            var site = await repo.GetSiteAsync(summary.Id);
            if (site is null) continue;
            var creds = site.Credentials.Select(c => new CredentialDto(c.Id, c.Title, c.Kind, c.Username,
                c.EncryptedSecret is { Length: > 0 } blob ? vault.DecryptSecret(c.Id, blob) : null, c.Url, c.Notes, c.UpdatedAt)).ToList();
            var devices = site.Devices.ToList();
            site.Devices = [];
            site.Credentials = [];
            dto.Sites.Add(new SiteDto(site, devices, creds));
        }
        vault.Touch();
        var json = JsonSerializer.SerializeToUtf8Bytes(dto, Json);
        try
        {
            var file = EncryptedFile.Protect(Magic, backupPassword, json, kdf);
            return (file, new Summary(dto.Sites.Count, dto.Sites.Sum(s => s.Devices.Count), dto.Sites.Sum(s => s.Credentials.Count(c => c.Password is not null))));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(json);
        }
    }

    /// <summary>Reads a backup without changing anything (to show what it holds before restoring).</summary>
    public static Summary Inspect(byte[] file, string backupPassword)
    {
        var dto = Read(file, backupPassword);
        return new Summary(dto.Sites.Count, dto.Sites.Sum(s => s.Devices.Count), dto.Sites.Sum(s => s.Credentials.Count));
    }

    /// <summary>
    /// Merges a backup into this PC: new sites, devices and passwords are added; sites and passwords that already
    /// exist here (same ID) are kept as they are, so a restore never overwrites newer work.
    /// </summary>
    public async Task<RestoreResult> RestoreAsync(byte[] file, string backupPassword)
    {
        if (!vault.IsUnlocked) throw new InvalidOperationException("Unlock (or create) the vault first, so restored passwords can be encrypted.");
        var dto = Read(file, backupPassword);
        int sitesAdded = 0, sitesKept = 0, devAdded = 0, devUpdated = 0, pwAdded = 0, pwKept = 0;
        var existingSites = (await repo.ListSitesAsync()).Select(s => s.Id).ToHashSet();
        foreach (var s in dto.Sites)
        {
            Site? current = null;
            if (existingSites.Contains(s.Site.Id))
            {
                sitesKept++;
                current = await repo.GetSiteAsync(s.Site.Id);
            }
            else
            {
                await repo.SaveSiteAsync(s.Site);
                sitesAdded++;
            }

            var knownCreds = current?.Credentials.Select(c => c.Id).ToHashSet() ?? [];
            foreach (var c in s.Credentials)
            {
                if (knownCreds.Contains(c.Id))
                {
                    pwKept++;
                    continue;
                }
                await repo.SaveCredentialAsync(new Credential
                {
                    Id = c.Id, SiteId = s.Site.Id, Title = c.Title, Kind = c.Kind, Username = c.Username, Url = c.Url, Notes = c.Notes,
                    UpdatedAt = c.UpdatedAt, EncryptedSecret = c.Password is null ? null : vault.EncryptSecret(c.Id, c.Password),
                });
                pwAdded++;
            }

            foreach (var d in s.Devices) d.Id = Guid.NewGuid(); // ids are local; devices merge by MAC/IP
            var (added, updated) = await repo.UpsertDevicesAsync(s.Site.Id, s.Devices);
            devAdded += added;
            devUpdated += updated;
        }
        vault.Touch();
        return new RestoreResult(sitesAdded, sitesKept, devAdded, devUpdated, pwAdded, pwKept);
    }

    private static BackupDto Read(byte[] file, string password)
    {
        var json = EncryptedFile.Unprotect(Magic, password, file);
        try
        {
            var dto = JsonSerializer.Deserialize<BackupDto>(json, Json) ?? throw new InvalidDataException("The backup is empty.");
            if (dto.Version != 1) throw new InvalidDataException("This backup was made by a newer Netrix.");
            return dto;
        }
        catch (JsonException)
        {
            throw new InvalidDataException("The backup is damaged.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(json);
        }
    }
}
