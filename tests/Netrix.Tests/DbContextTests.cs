using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Netrix.Core.Brands;
using Netrix.Core.Models;
using Netrix.Data;

namespace Netrix.Tests;

public class DbContextTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");

    public DbContextTests() => _connection.Open();

    private NetrixDbContext NewContext()
    {
        var db = new NetrixDbContext(new DbContextOptionsBuilder<NetrixDbContext>().UseSqlite(_connection).Options);
        db.Database.EnsureCreated();
        return db;
    }

    [Fact]
    public async Task Site_with_devices_and_credentials_round_trips()
    {
        var site = new Site { Name = "Sunrise Mall", Subnets = ["192.168.1.0/24", "192.168.100.0/24"] };
        site.Devices.Add(new Device
        {
            IpAddress = "192.168.1.108", MacAddress = "3C:EF:8C:12:AB:90",
            Kind = DeviceKind.Dvr, Brand = "CP Plus", Family = BrandFamily.Dahua,
        });
        site.Credentials.Add(new Credential { Title = "XVR admin", Username = "admin", EncryptedSecret = [1, 2, 3] });

        await using (var db = NewContext())
        {
            db.Sites.Add(site);
            await db.SaveChangesAsync();
        }

        await using (var db = NewContext())
        {
            var loaded = await db.Sites.Include(s => s.Devices).Include(s => s.Credentials).SingleAsync();
            Assert.Equal(["192.168.1.0/24", "192.168.100.0/24"], loaded.Subnets);
            Assert.Equal(BrandFamily.Dahua, loaded.Devices.Single().Family);
            Assert.Equal(DeviceKind.Dvr, loaded.Devices.Single().Kind);
            Assert.Equal(new byte[] { 1, 2, 3 }, loaded.Credentials.Single().EncryptedSecret);
        }
    }

    public void Dispose() => _connection.Dispose();
}
