using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Netrix.Core.Models;

namespace Netrix.Data;

public class NetrixDbContext(DbContextOptions<NetrixDbContext> options) : DbContext(options)
{
    public DbSet<Site> Sites => Set<Site>();
    public DbSet<Device> Devices => Set<Device>();
    public DbSet<Credential> Credentials => Set<Credential>();
    public DbSet<VaultMeta> VaultMeta => Set<VaultMeta>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Site>(e =>
        {
            e.Property(s => s.Name).HasMaxLength(200);
            e.HasIndex(s => s.Name);
            e.Property(s => s.Subnets)
                .HasConversion(
                    v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
                    v => JsonSerializer.Deserialize<List<string>>(v, (JsonSerializerOptions?)null) ?? new List<string>(),
                    new ValueComparer<List<string>>(
                        (a, c) => a!.SequenceEqual(c!),
                        v => v.Aggregate(0, (h, s) => HashCode.Combine(h, s.GetHashCode())),
                        v => v.ToList()));
            e.HasMany(s => s.Devices).WithOne().HasForeignKey(d => d.SiteId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(s => s.Credentials).WithOne().HasForeignKey(c => c.SiteId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<Device>(e =>
        {
            e.HasIndex(d => new { d.SiteId, d.MacAddress });
            e.HasIndex(d => new { d.SiteId, d.IpAddress });
            e.Property(d => d.Kind).HasConversion<string>();
            e.Property(d => d.Family).HasConversion<string>();
        });

        b.Entity<VaultMeta>(e => e.Property(v => v.Id).ValueGeneratedNever());

        b.Entity<Credential>(e =>
        {
            e.Property(c => c.Title).HasMaxLength(200);
            e.Property(c => c.Kind).HasConversion<string>();
        });

        // SQLite can't order/compare DateTimeOffset natively; store as UTC ticks.
        foreach (var entity in b.Model.GetEntityTypes())
        foreach (var prop in entity.GetProperties())
        {
            if (prop.ClrType == typeof(DateTimeOffset))
                prop.SetValueConverter(new Microsoft.EntityFrameworkCore.Storage.ValueConversion.DateTimeOffsetToBinaryConverter());
            else if (prop.ClrType == typeof(DateTimeOffset?))
                prop.SetValueConverter(new Microsoft.EntityFrameworkCore.Storage.ValueConversion.DateTimeOffsetToBinaryConverter());
        }
    }
}
