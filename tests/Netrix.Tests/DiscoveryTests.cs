using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using Netrix.Core.Brands;
using Netrix.Core.Models;
using Netrix.Core.Networking;
using Netrix.Discovery;
using Netrix.Discovery.Adapters;
using Netrix.Discovery.Conflicts;
using Netrix.Discovery.Fingerprinting;
using Netrix.Discovery.Model;
using Netrix.Discovery.Probes;

namespace Netrix.Tests;

public class ProtocolParserTests
{
    [Fact]
    public void Sadp_reply_gives_model_serial_firmware_and_network()
    {
        const string xml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <ProbeMatch><Uuid>ABC</Uuid><Types>inquiry</Types><DeviceType>139</DeviceType>
            <DeviceDescription>DS-2CD2143G2-I</DeviceDescription><DeviceSN>DS-2CD2143G2-I20220101AAWRG1234567</DeviceSN>
            <CommandPort>8000</CommandPort><HttpPort>80</HttpPort><MAC>bc-ad-28-4f-91-22</MAC>
            <IPv4Address>192.168.1.64</IPv4Address><IPv4SubnetMask>255.255.255.0</IPv4SubnetMask><IPv4Gateway>192.168.1.1</IPv4Gateway>
            <DHCP>false</DHCP><AnalogChannelNum>0</AnalogChannelNum><DigitalChannelNum>1</DigitalChannelNum>
            <SoftwareVersion>V5.7.3build 220112</SoftwareVersion><Activated>false</Activated></ProbeMatch>
            """;
        var obs = SadpProbe.Parse(xml)!;
        Assert.Equal(IPAddress.Parse("192.168.1.64"), obs.Ip);
        Assert.Equal("BC:AD:28:4F:91:22", obs.Mac);
        Assert.Equal("DS-2CD2143G2-I", obs.Model);
        Assert.Equal("DS-2CD2143G2-I20220101AAWRG1234567", obs.SerialNumber);
        Assert.Equal("V5.7.3build 220112", obs.Firmware);
        Assert.Equal(DeviceKind.IpCamera, obs.Kind);
        Assert.Equal(IPAddress.Parse("192.168.1.1"), obs.ReportedGateway);
        Assert.Contains("Not activated", obs.Note);
    }

    [Fact]
    public void Sadp_ignores_our_own_probe() =>
        Assert.Null(SadpProbe.Parse(SadpProbe.BuildProbe(Guid.NewGuid())));

    [Fact]
    public void Dahua_request_has_dhip_header_and_json_length()
    {
        var p = DahuaProbe.BuildRequest();
        Assert.Equal("DHIP", Encoding.ASCII.GetString(p, 4, 4));
        var len = BitConverter.ToInt32(p, 16);
        Assert.Equal(p.Length - 32, len);
        Assert.Contains("DHDiscover.search", Encoding.UTF8.GetString(p, 32, len));
    }

    [Fact]
    public void Dahua_reply_from_cp_plus_nvr_is_parsed()
    {
        var json = """
            {"method":"client.notifyDevInfo","params":{"deviceInfo":{"DeviceClass":"NVR","DeviceType":"CP-UNR-4K2082-V2",
            "IPv4Address":{"IPAddress":"192.168.100.20","SubnetMask":"255.255.255.0","DefaultGateway":"192.168.100.1"},
            "Mac":"3c:ef:8c:12:ab:90","SerialNo":"7G0ABC123","Version":"4.001.0000000.3","Vendor":"CPPLUS","Port":37777}}}
            """;
        var packet = new byte[32].Concat(Encoding.UTF8.GetBytes(json)).ToArray();
        var obs = DahuaProbe.Parse(packet, IPAddress.Parse("192.168.100.20"))!;
        Assert.Equal("CP-UNR-4K2082-V2", obs.Model);
        Assert.Equal("7G0ABC123", obs.SerialNumber);
        Assert.Equal("3C:EF:8C:12:AB:90", obs.Mac);
        Assert.Equal(DeviceKind.Nvr, obs.Kind);
        Assert.Equal("CPPLUS", obs.Brand);
    }

    [Fact]
    public void Onvif_probe_match_reads_ip_model_and_name()
    {
        const string xml = """
            <s:Envelope xmlns:s="http://www.w3.org/2003/05/soap-envelope" xmlns:d="http://schemas.xmlsoap.org/ws/2005/04/discovery">
              <s:Body><d:ProbeMatches><d:ProbeMatch>
                <d:Scopes>onvif://www.onvif.org/type/video_encoder onvif://www.onvif.org/hardware/C200 onvif://www.onvif.org/name/tp-link</d:Scopes>
                <d:XAddrs>http://10.0.0.15:2020/onvif/device_service</d:XAddrs>
              </d:ProbeMatch></d:ProbeMatches></s:Body></s:Envelope>
            """;
        var obs = Assert.Single(OnvifProbe.Parse(xml, IPAddress.Parse("10.0.0.99")));
        Assert.Equal(IPAddress.Parse("10.0.0.15"), obs.Ip);
        Assert.Equal("C200", obs.Model);
        Assert.Equal("tp-link", obs.Brand);
    }

    [Fact]
    public void Dhcp_discover_round_trips_through_offer_parser()
    {
        var mac = new byte[] { 1, 2, 3, 4, 5, 6 };
        var p = DhcpProbe.BuildDiscover(mac, 0x12345678);
        Assert.Equal(1, p[0]);
        // Turn it into an OFFER from 192.168.0.1 offering 192.168.0.50.
        p[0] = 2;
        new byte[] { 192, 168, 0, 50 }.CopyTo(p, 16);
        var opts = new byte[] { 53, 1, 2, 54, 4, 192, 168, 0, 1, 1, 4, 255, 255, 255, 0, 255 };
        opts.CopyTo(p, 240);
        var offer = DhcpProbe.ParseOffer(p, 0x12345678)!;
        Assert.Equal(IPAddress.Parse("192.168.0.1"), offer.ServerIp);
        Assert.Equal(IPAddress.Parse("192.168.0.50"), offer.OfferedIp);
        Assert.Null(DhcpProbe.ParseOffer(p, 0xDEADBEEF));
    }

    [Fact]
    public void Http_title_and_realm_are_extracted()
    {
        Assert.Equal("CP PLUS WEB", PortScanProbe.ParseTitle("<html><head><title>\n CP PLUS   WEB </title>"));
        Assert.Equal("DS-2CD2143G2-I", PortScanProbe.ParseRealm("realm=\"DS-2CD2143G2-I\", qop=\"auth\""));
    }
}

public class FingerprintTests
{
    private static DiscoveredDevice Run(params Observation[] obs)
    {
        var d = new DiscoveredDevice(obs[0].Ip) { };
        Fingerprinter.Apply(d, obs, OuiDatabase.Empty, isGateway: false);
        return d;
    }

    private static readonly IPAddress Ip = IPAddress.Parse("192.168.1.10");

    [Fact]
    public void Cp_plus_model_beats_dahua_protocol_brand()
    {
        var d = Run(new Observation(Ip, DiscoverySource.DahuaDiscovery) { Brand = "Dahua", Model = "CP-UNC-TA21PL3-0360" });
        Assert.Equal("CP Plus", d.Brand);
        Assert.Equal(BrandFamily.Dahua, d.Family);
        Assert.Equal(DeviceKind.IpCamera, d.Kind);
    }

    [Fact]
    public void Prama_model_maps_to_hikvision_family()
    {
        var d = Run(new Observation(Ip, DiscoverySource.Sadp) { Brand = "Hikvision", Model = "PT-NR104X4P" });
        Assert.Equal("Prama", d.Brand);
        Assert.Equal(BrandFamily.Hikvision, d.Family);
    }

    [Fact]
    public void Hikvision_nvr_model_code_sets_kind()
    {
        var d = Run(new Observation(Ip, DiscoverySource.Sadp) { Brand = "Hikvision", Model = "DS-7608NI-K2" });
        Assert.Equal(DeviceKind.Nvr, d.Kind);
    }

    [Fact]
    public void Fortigate_placeholder_server_header_is_a_firewall()
    {
        var d = Run(new Observation(Ip, DiscoverySource.PortScan) { HttpServer = "xxxxxxxx-xxxxx", OpenPorts = [443] });
        Assert.Equal(("Fortinet", DeviceKind.Firewall), (d.Brand, d.Kind));
    }

    [Fact]
    public void Lone_port_10001_is_a_texecom_smartcom()
    {
        var d = Run(new Observation(Ip, DiscoverySource.PortScan) { OpenPorts = [10001] });
        Assert.Equal((BrandFamily.Texecom, DeviceKind.AlarmPanel), (d.Family, d.Kind));
        var nvr = Run(new Observation(Ip, DiscoverySource.PortScan) { OpenPorts = [10001, 80, 554] });
        Assert.NotEqual(BrandFamily.Texecom, nvr.Family);
    }

    [Fact]
    public void Port_4370_means_zkteco_biometric()
    {
        var d = Run(new Observation(Ip, DiscoverySource.PortScan) { OpenPorts = [4370] });
        Assert.Equal(BrandFamily.ZkTeco, d.Family);
        Assert.Equal(DeviceKind.Biometric, d.Kind);
    }

    [Fact]
    public void Web_title_identifies_cp_plus()
    {
        var d = Run(
            new Observation(Ip, DiscoverySource.PortScan) { OpenPorts = [80, 554, 37777] },
            new Observation(Ip, DiscoverySource.Http) { HttpTitle = "CP PLUS" });
        Assert.Equal("CP Plus", d.Brand);
    }

    [Fact]
    public void Tapo_onvif_port_signature()
    {
        var d = Run(new Observation(Ip, DiscoverySource.PortScan) { OpenPorts = [443, 554, 2020] });
        Assert.Equal(BrandFamily.TpLink, d.Family);
        Assert.Equal(DeviceKind.IpCamera, d.Kind);
    }
}

public class ConflictAndMergeTests
{
    private static readonly NetworkAdapterInfo Adapter = new(
        "{TEST}", "Ethernet", "Test NIC", 7, "AA:BB:CC:00:00:01",
        [new AdapterAddress(IPAddress.Parse("192.168.1.50"), Ipv4Subnet.Parse("192.168.1.0/24"))],
        [IPAddress.Parse("192.168.1.1")], true, NetworkInterfaceType.Ethernet, true, []);

    private static ScanEngine EngineWith(params Observation[] obs)
    {
        var engine = new ScanEngine(OuiDatabase.Empty);
        // Seed local subnet/gateway state the way RunAsync would.
        typeof(ScanEngine).GetField("_localSubnets", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .SetValue(engine, Adapter.Subnets.ToList());
        foreach (var o in obs) engine.Merge(o);
        return engine;
    }

    [Fact]
    public void Two_macs_on_one_ip_are_two_devices_and_a_critical_conflict()
    {
        var ip = IPAddress.Parse("192.168.1.64");
        var engine = EngineWith(
            new Observation(ip, DiscoverySource.Sadp) { Mac = "BC:AD:28:00:00:01", Brand = "Hikvision", Model = "DS-2CD2143G2-I" },
            new Observation(ip, DiscoverySource.Sadp) { Mac = "BC:AD:28:00:00:02", Brand = "Hikvision", Model = "DS-2CD1023G0E-I" },
            new Observation(ip, DiscoverySource.Ping) { LatencyMs = 1 });

        var devices = engine.Snapshot();
        Assert.Equal(2, devices.Count);

        var conflicts = ConflictDetector.Detect(devices, [], Adapter);
        var dup = Assert.Single(conflicts, c => c.Kind == ConflictKind.DuplicateIp);
        Assert.Equal(ConflictSeverity.Critical, dup.Severity);
    }

    [Fact]
    public void Ping_then_arp_merge_into_one_device()
    {
        var ip = IPAddress.Parse("192.168.1.20");
        var engine = EngineWith(
            new Observation(ip, DiscoverySource.Ping) { LatencyMs = 2 },
            new Observation(ip, DiscoverySource.ArpProbe) { Mac = "00:17:61:10:3C:7D" },
            new Observation(ip, DiscoverySource.PortScan) { OpenPorts = [4370] });

        var d = Assert.Single(engine.Snapshot());
        Assert.Equal("00:17:61:10:3C:7D", d.Mac);
        Assert.True(d.IsOnLocalSubnet);
        Assert.Equal(DeviceKind.Biometric, d.Kind);
        Assert.Equal(DiscoverySource.Ping | DiscoverySource.ArpProbe | DiscoverySource.PortScan, d.Sources);
    }

    [Fact]
    public void Other_ip_series_and_second_dhcp_server_are_reported()
    {
        var engine = EngineWith(
            new Observation(IPAddress.Parse("192.168.1.10"), DiscoverySource.ArpProbe) { Mac = "00:00:00:00:00:10" },
            new Observation(IPAddress.Parse("192.168.100.50"), DiscoverySource.Sadp) { Mac = "C0:56:E3:AA:01:3B", ReportedMask = IPAddress.Parse("255.255.255.0") },
            new Observation(IPAddress.Parse("169.254.12.7"), DiscoverySource.Passive) { Mac = "A4:CF:12:9E:5D:01" });
        var devices = engine.Snapshot();
        DhcpServerInfo[] dhcp =
        [
            new(IPAddress.Parse("192.168.1.1"), null, IPAddress.Parse("192.168.1.120"), IPAddress.Parse("255.255.255.0"), null),
            new(IPAddress.Parse("192.168.0.1"), null, IPAddress.Parse("192.168.0.100"), IPAddress.Parse("255.255.255.0"), null),
        ];

        var subnets = ConflictDetector.Subnets(devices, dhcp, Adapter);
        Assert.Contains(subnets, s => s.Subnet.ToString() == "192.168.100.0/24" && !s.IsLocal && s.DeviceCount == 1);
        Assert.Contains(subnets, s => s.Subnet.ToString() == "192.168.0.0/24" && s.HasDhcpServer);
        Assert.Contains(subnets, s => s.IsLocal && s.Subnet.ToString() == "192.168.1.0/24");

        var conflicts = ConflictDetector.Detect(devices, dhcp, Adapter);
        Assert.Contains(conflicts, c => c.Kind == ConflictKind.MultipleDhcpServers);
        Assert.Contains(conflicts, c => c.Kind == ConflictKind.LinkLocal);
    }

    [Fact]
    public void Gateway_outside_subnet_is_flagged()
    {
        var engine = EngineWith(new Observation(IPAddress.Parse("192.168.1.108"), DiscoverySource.DahuaDiscovery)
        {
            Mac = "3C:EF:8C:00:00:01", ReportedMask = IPAddress.Parse("255.255.255.0"), ReportedGateway = IPAddress.Parse("192.168.0.1"),
        });
        var conflicts = ConflictDetector.Detect(engine.Snapshot(), [], Adapter);
        Assert.Contains(conflicts, c => c.Kind == ConflictKind.GatewayOutsideSubnet);
    }
}

public class OuiDatabaseTests
{
    [Fact]
    public void Loads_ieee_csv_and_looks_up_prefix()
    {
        const string csv = "Registry,Assignment,Organization Name,Organization Address\n" +
                           "MA-L,A8CDEF,\"Example Cameras, Inc.\",\"1 Road, City\"\n";
        var db = OuiDatabase.LoadCsv(new StringReader(csv));
        Assert.Equal(1, db.Count);
        Assert.Equal("Example Cameras, Inc.", db.Lookup("a8:cd:ef:01:02:03"));
        Assert.Null(db.Lookup("02:cd:ef:01:02:03")); // locally administered
    }
}
