using Microsoft.EntityFrameworkCore;
using Netrix.Core.Models;

namespace Netrix.Data;

/// <summary>Site, device and credential storage used by the UI.</summary>
public sealed class SiteRepository(IDbContextFactory<NetrixDbContext> dbFactory)
{
    public async Task<List<Site>> ListSitesAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.Sites.AsNoTracking().OrderBy(s => s.Name).ToListAsync();
    }

    public async Task<Site?> GetSiteAsync(Guid id)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.Sites.AsNoTracking()
            .Include(s => s.Devices)
            .Include(s => s.Credentials)
            .SingleOrDefaultAsync(s => s.Id == id);
    }

    public async Task<Site> SaveSiteAsync(Site site)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var existing = await db.Sites.SingleOrDefaultAsync(s => s.Id == site.Id);
        if (existing is null)
        {
            var copy = new Site
            {
                Id = site.Id, Name = site.Name, ClientName = site.ClientName, Address = site.Address,
                Contact = site.Contact, Notes = site.Notes, Subnets = site.Subnets.ToList(),
                CreatedAt = site.CreatedAt, LastVisitAt = site.LastVisitAt,
            };
            db.Sites.Add(copy);
        }
        else
        {
            existing.Name = site.Name;
            existing.ClientName = site.ClientName;
            existing.Address = site.Address;
            existing.Contact = site.Contact;
            existing.Notes = site.Notes;
            existing.Subnets = site.Subnets.ToList();
            existing.LastVisitAt = site.LastVisitAt;
        }
        await db.SaveChangesAsync();
        return site;
    }

    public async Task DeleteSiteAsync(Guid id)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        await db.Sites.Where(s => s.Id == id).ExecuteDeleteAsync();
    }

    /// <summary>
    /// Adds scanned devices to a site, updating ones already saved (matched by MAC, else by IP
    /// when the saved one has no MAC). Returns (added, updated).
    /// </summary>
    public async Task<(int Added, int Updated)> UpsertDevicesAsync(Guid siteId, IEnumerable<Device> scanned)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var saved = await db.Devices.Where(d => d.SiteId == siteId).ToListAsync();
        int added = 0, updated = 0;

        foreach (var s in scanned)
        {
            var match = (s.MacAddress is not null ? saved.FirstOrDefault(d => d.MacAddress == s.MacAddress) : null)
                        ?? saved.FirstOrDefault(d => d.MacAddress is null && d.IpAddress == s.IpAddress);
            if (match is null)
            {
                s.Id = Guid.NewGuid();
                s.SiteId = siteId;
                db.Devices.Add(s);
                saved.Add(s);
                added++;
            }
            else
            {
                match.IpAddress = s.IpAddress;
                match.MacAddress ??= s.MacAddress;
                match.Kind = s.Kind != DeviceKind.Unknown ? s.Kind : match.Kind;
                match.Brand = s.Brand ?? match.Brand;
                match.Family = s.Family != default ? s.Family : match.Family;
                match.Model = s.Model ?? match.Model;
                match.SerialNumber = s.SerialNumber ?? match.SerialNumber;
                match.Firmware = s.Firmware ?? match.Firmware;
                match.OpenPorts = s.OpenPorts ?? match.OpenPorts;
                match.CredentialId = s.CredentialId ?? match.CredentialId;
                match.DisplayName = s.DisplayName ?? match.DisplayName;
                match.LastSeenAt = DateTimeOffset.UtcNow;
                updated++;
            }
        }

        var site = await db.Sites.SingleAsync(x => x.Id == siteId);
        site.LastVisitAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
        return (added, updated);
    }

    public async Task DeleteDeviceAsync(Guid deviceId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        await db.Devices.Where(d => d.Id == deviceId).ExecuteDeleteAsync();
    }

    public async Task SaveCredentialAsync(Credential credential)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var existing = await db.Credentials.SingleOrDefaultAsync(c => c.Id == credential.Id);
        if (existing is null)
        {
            db.Credentials.Add(credential);
        }
        else
        {
            existing.Title = credential.Title;
            existing.Kind = credential.Kind;
            existing.Username = credential.Username;
            existing.EncryptedSecret = credential.EncryptedSecret;
            existing.Url = credential.Url;
            existing.Notes = credential.Notes;
            existing.UpdatedAt = DateTimeOffset.UtcNow;
        }
        await db.SaveChangesAsync();
    }

    public async Task DeleteCredentialAsync(Guid credentialId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        await db.Credentials.Where(c => c.Id == credentialId).ExecuteDeleteAsync();
    }
}
