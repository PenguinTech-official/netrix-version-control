namespace Netrix.Core.Brands;

/// <summary>
/// The protocol family a brand speaks. OEM brands share their maker's family
/// so one driver serves them all (e.g. CP Plus uses the Dahua family).
/// </summary>
public enum BrandFamily
{
    Unknown = 0,
    Hikvision,
    Dahua,
    TpLink,
    ZkTeco,
    Sophos,
    Fortinet,
    Texecom,
    Dsc,
    Tuya,
    Onvif,
}

public sealed record BrandInfo(string Name, BrandFamily Family, bool IsOem);

/// <summary>Maps brand names (as reported by devices) to their protocol family.</summary>
public static class BrandCatalog
{
    private static readonly Dictionary<string, BrandInfo> Brands = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Hikvision"] = new("Hikvision", BrandFamily.Hikvision, false),
        ["Prama"] = new("Prama", BrandFamily.Hikvision, true),
        ["Prama Hikvision"] = new("Prama", BrandFamily.Hikvision, true),
        ["HiLook"] = new("HiLook", BrandFamily.Hikvision, true),
        ["Dahua"] = new("Dahua", BrandFamily.Dahua, false),
        ["CP Plus"] = new("CP Plus", BrandFamily.Dahua, true),
        ["CP-Plus"] = new("CP Plus", BrandFamily.Dahua, true),
        ["CPPLUS"] = new("CP Plus", BrandFamily.Dahua, true),
        ["Tapo"] = new("Tapo", BrandFamily.TpLink, false),
        ["TP-Link"] = new("TP-Link", BrandFamily.TpLink, false),
        ["ZKTeco"] = new("ZKTeco", BrandFamily.ZkTeco, false),
        ["eSSL"] = new("eSSL", BrandFamily.ZkTeco, true),
        ["Sophos"] = new("Sophos", BrandFamily.Sophos, false),
        ["Fortinet"] = new("Fortinet", BrandFamily.Fortinet, false),
        ["Texecom"] = new("Texecom", BrandFamily.Texecom, false),
        ["DSC"] = new("DSC", BrandFamily.Dsc, false),
        ["Tuya"] = new("Tuya", BrandFamily.Tuya, false),
    };

    /// <summary>Looks up a brand by name; unknown names map to <see cref="BrandFamily.Unknown"/>.</summary>
    public static BrandInfo Resolve(string? reportedName)
    {
        if (string.IsNullOrWhiteSpace(reportedName))
            return new BrandInfo("Unknown", BrandFamily.Unknown, false);

        var key = reportedName.Trim();
        return Brands.TryGetValue(key, out var info)
            ? info
            : new BrandInfo(key, BrandFamily.Unknown, false);
    }
}
