using System.Net;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Netrix.Discovery.Switches;
using Netrix.Discovery.Tools;
using Xunit;

namespace Netrix.Tests;

public class NetworkMapTests
{
    /// <summary>A 3-port switch: camera on 1, AP with clients on 2, uplink with an LLDP neighbour on 3, plus a VLAN interface.</summary>
    private static readonly Dictionary<string, string> Agent = new()
    {
        ["1.3.6.1.2.1.1.1.0"] = "TP-Link JetStream", ["1.3.6.1.2.1.1.5.0"] = "Core-SW",
        [SwitchReader.IfDescr + ".1"] = "port 1", [SwitchReader.IfDescr + ".2"] = "port 2", [SwitchReader.IfDescr + ".3"] = "port 3", [SwitchReader.IfDescr + ".100"] = "Vlan1",
        [SwitchReader.IfType + ".1"] = "6", [SwitchReader.IfType + ".2"] = "6", [SwitchReader.IfType + ".3"] = "6", [SwitchReader.IfType + ".100"] = "136",
        [SwitchReader.IfOperStatus + ".1"] = "1", [SwitchReader.IfOperStatus + ".2"] = "1", [SwitchReader.IfOperStatus + ".3"] = "1",
        [SwitchReader.IfHighSpeed + ".1"] = "100", [SwitchReader.IfHighSpeed + ".3"] = "1000",
        [SwitchReader.IfInErrors + ".1"] = "7",
        [SwitchReader.BasePortIfIndex + ".1"] = "1", [SwitchReader.BasePortIfIndex + ".2"] = "2", [SwitchReader.BasePortIfIndex + ".3"] = "3",
        // Q-BRIDGE: vlan 1, MAC as six numbers → bridge port
        [SwitchReader.QFdbPort + ".1.188.173.40.0.0.1"] = "1",
        [SwitchReader.QFdbPort + ".1.180.251.228.34.144.10"] = "2",
        [SwitchReader.QFdbPort + ".1.216.31.18.58.136.1"] = "2",
        [SwitchReader.QFdbPort + ".1.28.191.206.29.111.68"] = "3",
        [SwitchReader.LldpLocPortDesc + ".3"] = "port 3",
        [SwitchReader.LldpRemSysName + ".0.3.1"] = "ER605",
        [SwitchReader.LldpRemPortDesc + ".0.3.1"] = "LAN1",
        [SwitchReader.LldpRemChassisId + ".0.3.1"] = "1CBFCE1D6F44",
        [SwitchReader.PoePortDetection + ".1.1"] = "3", [SwitchReader.PoePortDetection + ".1.2"] = "2",
        [SwitchReader.PoeMainPower + ".1"] = "120", [SwitchReader.PoeMainConsumption + ".1"] = "18",
    };

    private static async IAsyncEnumerable<SnmpValue> Walk(string root, [EnumeratorCancellation] CancellationToken ct)
    {
        await Task.Yield();
        foreach (var kv in Agent.Where(kv => kv.Key.StartsWith(root + ".", StringComparison.Ordinal)).OrderBy(kv => kv.Key, StringComparer.Ordinal))
            yield return new SnmpValue(kv.Key, kv.Value);
    }

    [Fact]
    public async Task Reads_ports_macs_lldp_and_poe()
    {
        var report = await SwitchReader.ReadAsync(IPAddress.Parse("192.168.1.4"), Walk);
        Assert.Equal("Core-SW", report.Name);
        Assert.Equal(3, report.Ports.Count); // the VLAN interface is left out
        var p1 = report.Ports[0];
        Assert.Equal(["BC:AD:28:00:00:01"], p1.Macs);
        Assert.Equal(100, p1.SpeedMbps);
        Assert.Equal(7, p1.Errors);
        Assert.True(p1.PoeDelivering);
        Assert.False(report.Ports[1].PoeDelivering);
        Assert.Equal(2, report.Ports[1].Macs.Count);
        Assert.Equal("ER605", report.Ports[2].Neighbor?.Name);
        Assert.Equal("1C:BF:CE:1D:6F:44", report.Ports[2].Neighbor?.ChassisMac);
        Assert.True(report.Ports[2].IsUplink);
        Assert.Equal(120, report.PoeBudgetWatts);
        Assert.Equal(18, report.PoeUsedWatts);
        Assert.Equal(1, report.PortFor("bc-ad-28-00-00-01")?.IfIndex);
    }

    [Fact]
    public void Mac_from_table_index() =>
        Assert.Equal("BC:AD:28:00:00:01", SwitchReader.MacFromIndex("1.188.173.40.0.0.1"));

    private static List<IPAddress?> Hops(params string?[] ips) => [.. ips.Select(i => i is null ? null : IPAddress.Parse(i))];

    [Fact]
    public void Cgnat_is_spotted() =>
        Assert.Equal(CheckState.Fail, NatCheck.Classify(Hops("192.168.1.1", "100.72.0.1", "49.44.1.1"), false).State);

    [Fact]
    public void Private_hop_right_after_gateway_is_double_nat() =>
        Assert.Contains("Double NAT", NatCheck.Classify(Hops("192.168.1.1", "192.168.0.1", "49.44.1.1"), false).Detail);

    [Fact]
    public void Private_hop_deep_in_a_mobile_network_is_carrier_nat()
    {
        // What this PC's phone hotspot showed: gateway, silent hops, then a private address.
        var step = NatCheck.Classify(Hops("172.26.58.82", null, null, null, "192.168.227.98"), false);
        Assert.Equal(CheckState.Fail, step.State);
        Assert.Contains("Carrier NAT", step.Detail);
    }

    [Fact]
    public void Public_path_is_ok() =>
        Assert.Equal(CheckState.Ok, NatCheck.Classify(Hops("192.168.1.1", "49.44.1.1", "8.8.8.8"), false).State);

    [Fact]
    public void Light_and_dark_colours_have_the_same_keys()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !Directory.Exists(Path.Combine(dir, "src"))) dir = Path.GetDirectoryName(dir);
        Assert.NotNull(dir);
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        HashSet<string> Keys(string file) => [.. XDocument.Load(Path.Combine(dir!, "src", "Netrix.App", "Themes", file))
            .Root!.Elements().Select(e => (string?)e.Attribute(x + "Key")).OfType<string>()];
        Assert.Equal(Keys("Colors.Light.xaml").Order(), Keys("Colors.Dark.xaml").Order());
    }
}
