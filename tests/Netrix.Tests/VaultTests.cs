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

    public void Dispose() => _connection.Dispose();

    private sealed class Factory(DbContextOptions<NetrixDbContext> options) : IDbContextFactory<NetrixDbContext>
    {
        public NetrixDbContext CreateDbContext() => new(options);
    }
}
