using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Netrix.Core.Models;
using Netrix.Data;
using Netrix.Data.Vault;
using Xunit;

namespace Netrix.Tests;

public class VaultBackupTests : IDisposable
{
    private static readonly VaultCrypto.KdfParameters Fast = new(8 * 1024, 1, 1);
    private readonly List<SqliteConnection> _connections = [];

    private (SiteRepository Repo, VaultService Vault) NewDatabase()
    {
        var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        _connections.Add(connection);
        var factory = new Factory(new DbContextOptionsBuilder<NetrixDbContext>().UseSqlite(connection).Options);
        using (var db = factory.CreateDbContext()) db.Database.Migrate();
        return (new SiteRepository(factory), new VaultService(factory));
    }

    [Fact]
    public async Task Backup_moves_sites_and_passwords_to_a_pc_with_another_master_password()
    {
        var (repoA, vaultA) = NewDatabase();
        await vaultA.SetUpAsync("laptop one master");
        var site = await repoA.SaveSiteAsync(new Site { Name = "Block A", ClientName = "Client", Subnets = ["192.168.1.0/24"] });
        var cred = new Credential { SiteId = site.Id, Title = "NVR admin", Kind = CredentialKind.Device, Username = "admin" };
        cred.EncryptedSecret = vaultA.EncryptSecret(cred.Id, "Nvr@12345");
        await repoA.SaveCredentialAsync(cred);
        await repoA.UpsertDevicesAsync(site.Id, [new Device { IpAddress = "192.168.1.64", MacAddress = "BC:AD:28:4A:1B:2C", Model = "DS-2CD2143G2-I", CredentialId = cred.Id }]);

        var (file, summary) = await new VaultBackup(repoA, vaultA).CreateAsync("backup password", Fast);
        Assert.Equal(new VaultBackup.Summary(1, 1, 1), summary);
        Assert.Equal(-1, IndexOf(file, "Nvr@12345"u8.ToArray()));

        var (repoB, vaultB) = NewDatabase();
        await vaultB.SetUpAsync("laptop two master");
        var result = await new VaultBackup(repoB, vaultB).RestoreAsync(file, "backup password");
        Assert.Equal(new VaultBackup.RestoreResult(1, 0, 1, 0, 1, 0), result);

        var restored = (await repoB.GetSiteAsync(site.Id))!;
        Assert.Equal("Block A", restored.Name);
        Assert.Equal(["192.168.1.0/24"], restored.Subnets);
        var restoredCred = Assert.Single(restored.Credentials);
        Assert.Equal("Nvr@12345", vaultB.DecryptSecret(restoredCred.Id, restoredCred.EncryptedSecret!));
        Assert.Equal(cred.Id, Assert.Single(restored.Devices).CredentialId);

        // Restoring again changes nothing that is already there.
        var again = await new VaultBackup(repoB, vaultB).RestoreAsync(file, "backup password");
        Assert.Equal(0, again.SitesAdded);
        Assert.Equal(1, again.PasswordsKept);
        Assert.Single((await repoB.GetSiteAsync(site.Id))!.Devices);
    }

    [Fact]
    public async Task Locked_vault_and_wrong_password_are_refused()
    {
        var (repo, vault) = NewDatabase();
        await vault.SetUpAsync("laptop one master");
        var (file, _) = await new VaultBackup(repo, vault).CreateAsync("backup password", Fast);

        Assert.ThrowsAny<CryptographicException>(() => VaultBackup.Inspect(file, "not the password"));
        vault.Lock();
        await Assert.ThrowsAsync<InvalidOperationException>(() => new VaultBackup(repo, vault).CreateAsync("backup password", Fast));
        await Assert.ThrowsAsync<InvalidOperationException>(() => new VaultBackup(repo, vault).RestoreAsync(file, "backup password"));
    }

    private static int IndexOf(byte[] haystack, byte[] needle)
    {
        for (var i = 0; i <= haystack.Length - needle.Length; i++)
            if (haystack.AsSpan(i, needle.Length).SequenceEqual(needle)) return i;
        return -1;
    }

    public void Dispose()
    {
        foreach (var c in _connections) c.Dispose();
    }

    private sealed class Factory(DbContextOptions<NetrixDbContext> options) : IDbContextFactory<NetrixDbContext>
    {
        public NetrixDbContext CreateDbContext() => new(options);
    }
}
