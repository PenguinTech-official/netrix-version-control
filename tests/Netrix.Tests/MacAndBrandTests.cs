using Netrix.Core.Brands;
using Netrix.Core.Networking;

namespace Netrix.Tests;

public class MacAddressFormatTests
{
    [Theory]
    [InlineData("bc-ad-28-4f-91-22")]
    [InlineData("BC:AD:28:4F:91:22")]
    [InlineData("bcad.284f.9122")]
    [InlineData("bcad284f9122")]
    public void Normalizes_common_notations(string input) =>
        Assert.Equal("BC:AD:28:4F:91:22", MacAddressFormat.Normalize(input));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("BC:AD:28:4F:91")]
    [InlineData("BC:AD:28:4F:91:22:33")]
    [InlineData("ZZ:AD:28:4F:91:22")]
    public void Rejects_invalid(string? input) => Assert.Null(MacAddressFormat.Normalize(input));

    [Fact]
    public void Oui_is_first_three_bytes() => Assert.Equal("BC:AD:28", MacAddressFormat.Oui("bcad284f9122"));

    [Theory]
    [InlineData("02:00:00:00:00:01", true)]
    [InlineData("BC:AD:28:4F:91:22", false)]
    public void Detects_locally_administered(string mac, bool expected) =>
        Assert.Equal(expected, MacAddressFormat.IsLocallyAdministered(mac));
}

public class BrandCatalogTests
{
    [Theory]
    [InlineData("CP Plus", "CP Plus", BrandFamily.Dahua, true)]
    [InlineData("cpplus", "CP Plus", BrandFamily.Dahua, true)]
    [InlineData("Prama", "Prama", BrandFamily.Hikvision, true)]
    [InlineData("HIKVISION", "Hikvision", BrandFamily.Hikvision, false)]
    [InlineData("Dahua", "Dahua", BrandFamily.Dahua, false)]
    [InlineData("Tapo", "Tapo", BrandFamily.TpLink, false)]
    [InlineData("eSSL", "eSSL", BrandFamily.ZkTeco, true)]
    public void Oem_brands_map_to_their_protocol_family(string reported, string name, BrandFamily family, bool oem)
    {
        var info = BrandCatalog.Resolve(reported);
        Assert.Equal(name, info.Name);
        Assert.Equal(family, info.Family);
        Assert.Equal(oem, info.IsOem);
    }

    [Fact]
    public void Unknown_brand_keeps_its_name() =>
        Assert.Equal(new BrandInfo("Ravoz", BrandFamily.Unknown, false), BrandCatalog.Resolve(" Ravoz "));
}
