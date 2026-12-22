using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Netrix.Core.Models;
using Netrix.Data;
using Netrix.Data.Vault;

namespace Netrix.Tests;

public class VaultTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly Factory _factory;

    public VaultTests()
    {
        _connection.Open();
        _factory = new Factory(new DbContextOptionsBuilder<NetrixDbContext>().UseSqlite(_connection).Options);
        using var db = _factory.CreateDbContext();
        db.Database.Migrate(); // also proves the migration applies cleanly
    }

    [Fact]
    public async Task Set_up_lock_and_unlock()
    {
        var vault = new VaultService(_factory);
        Assert.Equal(VaultState.NotSetUp, await vault.GetStateAsync());

        await vault.SetUpAsync("correct horse");
        Assert.Equal(VaultState.Unlocked, await vault.GetStateAsync());

        var id = Guid.NewGuid();
        var blob = vault.EncryptSecret(id, "admin@12345");
        Assert.DoesNotContain("admin@12345", System.Text.Encoding.UTF8.GetString(blob));

        vault.Lock();
        Assert.Equal(VaultState.Locked, await vault.GetStateAsync());
        Assert.Throws<InvalidOperationException>(() => vault.DecryptSecret(id, blob));

        Assert.False(await vault.UnlockAsync("wrong password"));
        Assert.True(await vault.UnlockAsync("correct horse"));
        Assert.Equal("admin@12345", vault.DecryptSecret(id, blob));
    }

    [Fact]
    public async Task Blob_cannot_be_moved_to_another_credential()
    {
        var vault = new VaultService(_factory);
        await vault.SetUpAsync("correct horse");
        var blob = vault.EncryptSecret(Guid.NewGuid(), "secret");
        Assert.ThrowsAny<CryptographicException>(() => vault.DecryptSecret(Guid.NewGuid(), blob));
    }

    [Fact]
    public async Task Short_master_password_is_rejected()
    {
        var vault = new VaultService(_factory);
        await Assert.ThrowsAsync<ArgumentException>(() => vault.SetUpAsync("short"));
    }

    [Fact]
    public async Task Scanned_devices_upsert_by_mac()
    {
        var repo = new SiteRepository(_factory);
        var site = new Site { Name = "Test site" };
        await repo.SaveSiteAsync(site);

        var first = await repo.UpsertDevicesAsync(site.Id,
        [
            new Device { IpAddress = "192.168.1.64", MacAddress = "BC:AD:28:00:00:01", Model = "DS-2CD2143G2-I" },
            new Device { IpAddress = "192.168.1.201" },
        ]);
        Assert.Equal((2, 0), first);

        // Camera moved to a new IP; biometric now has a MAC.
        var second = await repo.UpsertDevicesAsync(site.Id,
        [
            new Device { IpAddress = "192.168.1.65", MacAddress = "BC:AD:28:00:00:01" },
            new Device { IpAddress = "192.168.1.201", MacAddress = "00:17:61:00:00:01" },
        ]);
        Assert.Equal((0, 2), second);

        var loaded = (await repo.GetSiteAsync(site.Id))!;
        Assert.Equal(2, loaded.Devices.Count);
        var cam = loaded.Devices.Single(d => d.MacAddress == "BC:AD:28:00:00:01");
        Assert.Equal("192.168.1.65", cam.IpAddress);
        Assert.Equal("DS-2CD2143G2-I", cam.Model);
        Assert.NotNull(loaded.LastVisitAt);
    }

    [Fact]
    public async Task Changing_the_master_password_keeps_every_saved_password()
    {
        var vault = new VaultService(_factory);
        await vault.SetUpAsync("old password");
        var repo = new SiteRepository(_factory);
        var site = new Site { Name = "S" };
        await repo.SaveSiteAsync(site);
        var ids = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToList();
        foreach (var id in ids)
            await repo.SaveCredentialAsync(new Credential { Id = id, SiteId = site.Id, Title = "c", EncryptedSecret = vault.EncryptSecret(id, "pw-" + id) });
        var damaged = Guid.NewGuid();
        await repo.SaveCredentialAsync(new Credential { Id = damaged, SiteId = site.Id, Title = "bad", EncryptedSecret = vault.EncryptSecret(Guid.NewGuid(), "x") });
        await repo.SaveCredentialAsync(new Credential { Id = Guid.NewGuid(), SiteId = site.Id, Title = "none" });

        Assert.Null(await vault.ChangePasswordAsync("not it", "new password"));
        await Assert.ThrowsAsync<ArgumentException>(() => vault.ChangePasswordAsync("old password", "short"));
        Assert.Equal(1, await vault.ChangePasswordAsync("old password", "new password"));

        vault.Lock();
        Assert.False(await vault.UnlockAsync("old password"));
        Assert.True(await vault.UnlockAsync("new password"));
        var saved = (await repo.GetSiteAsync(site.Id))!.Credentials;
        foreach (var id in ids) Assert.Equal("pw-" + id, vault.DecryptSecret(id, saved.Single(c => c.Id == id).EncryptedSecret!));
    }

    [Fact]
    public void Database_backup_is_a_usable_copy_and_old_ones_are_dropped()
    {
        var dir = Path.Combine(Path.GetTempPath(), "netrix-dbbackup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "netrix.db");
        Assert.Null(DatabaseBackup.Create(path, Path.Combine(dir, "backups"), "x"));
        using (var c = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "CREATE TABLE t(v TEXT); INSERT INTO t VALUES('kept')";
            cmd.ExecuteNonQuery();
        }
        string? last = null;
        for (var i = 0; i < 7; i++) last = DatabaseBackup.Create(path, Path.Combine(dir, "backups"), "r" + i);
        Assert.Equal(DatabaseBackup.Keep, Directory.GetFiles(Path.Combine(dir, "backups")).Length);
        using (var c = new SqliteConnection($"Data Source={last};Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT v FROM t";
            Assert.Equal("kept", cmd.ExecuteScalar());
        }
        Directory.Delete(dir, true);
    }

    public void Dispose() => _connection.Dispose();

    private sealed class Factory(DbContextOptions<NetrixDbContext> options) : IDbContextFactory<NetrixDbContext>
    {
        public NetrixDbContext CreateDbContext() => new(options);
    }
}
