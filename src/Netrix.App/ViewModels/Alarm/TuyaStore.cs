using System.Text.Json;
using Netrix.Core.Models;
using Netrix.Data;
using Netrix.Data.Vault;
using Netrix.Devices.Tuya;

namespace Netrix.App.ViewModels.Alarm;

/// <summary>Non-secret details kept beside a Tuya device's local key (in the credential's notes).</summary>
public sealed record TuyaMeta(string Name, string? Version, string? Cid, string? Gateway, string? Product, string? Category, string? Mac, string? Ip)
{
    public int Tuya { get; init; } = 1;
}

/// <summary>
/// Tuya local keys live in the vault as device credentials of the active site: user name = device id,
/// secret = local key, notes = <see cref="TuyaMeta"/> JSON. The cloud project's Access ID/Secret is an app credential.
/// </summary>
public static class TuyaStore
{
    public const string CloudTitle = "Tuya IoT cloud project";
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    public static bool IsTuya(Credential c) => c.Notes?.StartsWith("{\"tuya\":", StringComparison.Ordinal) == true || c.Title == CloudTitle;

    public static TuyaMeta? Meta(Credential c)
    {
        if (c.Title == CloudTitle || c.Notes is null || !c.Notes.StartsWith("{\"tuya\":", StringComparison.Ordinal)) return null;
        try { return JsonSerializer.Deserialize<TuyaMeta>(c.Notes, Json); }
        catch (JsonException) { return null; }
    }

    public static string Serialize(TuyaMeta meta)
    {
        // "tuya" first so IsTuya can recognise the notes without parsing.
        var o = new System.Text.Json.Nodes.JsonObject { ["tuya"] = 1 };
        foreach (var (k, v) in JsonSerializer.SerializeToNode(meta, Json)!.AsObject())
            if (k != "tuya") o[k] = v?.DeepClone();
        return o.ToJsonString();
    }

    public static async Task<int> SaveCloudDevicesAsync(SiteRepository repo, VaultService vault, Guid siteId, IReadOnlyList<TuyaCloudDevice> devices)
    {
        var site = await repo.GetSiteAsync(siteId) ?? throw new InvalidOperationException("The site no longer exists.");
        var saved = 0;
        foreach (var d in devices.Where(d => d.LocalKey.Length > 0 || d.IsSubDevice))
        {
            var existing = site.Credentials.FirstOrDefault(c => c.Username == d.Id && Meta(c) is not null);
            var old = existing is null ? null : Meta(existing);
            var c = existing ?? new Credential { SiteId = siteId, Title = "", Kind = CredentialKind.Device, Username = d.Id };
            c.Title = "Tuya: " + d.Name;
            c.Notes = Serialize(new TuyaMeta(d.Name, old?.Version, d.NodeId ?? old?.Cid, d.GatewayId ?? old?.Gateway, d.Product, d.Category, d.Mac ?? old?.Mac, old?.Ip ?? d.Ip));
            if (d.LocalKey.Length > 0) c.EncryptedSecret = vault.EncryptSecret(c.Id, d.LocalKey);
            c.UpdatedAt = DateTimeOffset.UtcNow;
            await repo.SaveCredentialAsync(c);
            saved++;
        }
        return saved;
    }

    public static async Task UpdateMetaAsync(SiteRepository repo, Credential c, TuyaMeta meta)
    {
        c.Notes = Serialize(meta);
        c.UpdatedAt = DateTimeOffset.UtcNow;
        await repo.SaveCredentialAsync(c);
    }
}
