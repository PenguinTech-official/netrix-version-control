using System.Buffers.Binary;
using System.Net;
using System.Text;
using Netrix.Core.Models;
using Netrix.Core.Networking;
using Netrix.Discovery.Probes;
using Netrix.Discovery.Servers;
using Netrix.Discovery.Tools;
using Xunit;

namespace Netrix.Tests;

public class SsdpTests
{
    [Fact]
    public void Reply_gives_location_and_server()
    {
        var r = SsdpProbe.ParseReply("HTTP/1.1 200 OK\r\nCACHE-CONTROL: max-age=1800\r\nLOCATION: http://192.168.1.1:1900/igd.xml\r\nSERVER: Linux/3.10 UPnP/1.0 TP-LINK/1.0\r\nST: upnp:rootdevice\r\n\r\n");
        Assert.NotNull(r);
        Assert.Equal("http://192.168.1.1:1900/igd.xml", r!.Value.Location);
        Assert.Contains("TP-LINK", r.Value.Server);
        Assert.Null(SsdpProbe.ParseReply("M-SEARCH * HTTP/1.1\r\n\r\n"));
    }

    [Fact]
    public void Description_gives_maker_model_and_router_kind()
    {
        const string xml = """
            <root xmlns="urn:schemas-upnp-org:device-1-0"><device>
              <deviceType>urn:schemas-upnp-org:device:InternetGatewayDevice:1</deviceType>
              <friendlyName>Office router</friendlyName><manufacturer>TP-Link</manufacturer>
              <modelName>Archer</modelName><modelNumber>C6</modelNumber><serialNumber>12345</serialNumber>
            </device></root>
            """;
        var o = SsdpProbe.ParseDescription(xml, IPAddress.Parse("192.168.1.1"), "srv")!;
        Assert.Equal("TP-Link", o.Brand);
        Assert.Equal("Archer C6", o.Model);
        Assert.Equal("Office router", o.Hostname);
        Assert.Equal(DeviceKind.Router, o.Kind);
    }
}

public class RtspTests
{
    [Fact]
    public void Hikvision_paths_come_first_for_hikvision()
    {
        var paths = RtspFinder.CandidatePaths("Prama", 2);
        Assert.Equal("/Streaming/Channels/201", paths[0].Path);
        Assert.Contains(paths, p => p.Path == "/cam/realmonitor?channel=2&subtype=0");
    }

    [Fact]
    public void Dahua_paths_come_first_for_cp_plus()
    {
        Assert.StartsWith("/cam/realmonitor?channel=1", RtspFinder.CandidatePaths("CP Plus", 1)[0].Path);
    }

    [Fact]
    public void Digest_answer_matches_rfc_formula()
    {
        var auth = RtspFinder.BuildAuthorization(["Digest realm=\"IP Camera\", nonce=\"abc123\""], "rtsp://h/x", "admin", "pw")!;
        static string Md5(string s) => Convert.ToHexString(System.Security.Cryptography.MD5.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();
        var expected = Md5($"{Md5("admin:IP Camera:pw")}:abc123:{Md5("DESCRIBE:rtsp://h/x")}");
        Assert.Contains($"response=\"{expected}\"", auth);
        Assert.StartsWith("Basic ", RtspFinder.BuildAuthorization(["Basic realm=\"x\""], "u", "a", "b"));
    }

    [Fact]
    public void Sdp_gives_codec_and_size()
    {
        var s = RtspFinder.ParseSdp("rtsp://x", "Main", "v=0\r\nm=audio 0 RTP/AVP 0\r\nm=video 0 RTP/AVP 96\r\na=rtpmap:96 H265/90000\r\na=framesize:96 2560-1440\r\n");
        Assert.Equal("H.265", s.Codec);
        Assert.Equal("2560×1440", s.Resolution);
    }
}

public class SnmpTests
{
    [Fact]
    public void Oid_round_trips_including_large_parts()
    {
        const string oid = "1.3.6.1.4.1.39165.1.200";
        Assert.Equal(oid, Snmp.DecodeOid(Snmp.EncodeOid(oid)));
    }

    [Fact]
    public void Response_is_parsed()
    {
        // GetResponse for sysName.0 = "SW-1", request id 7.
        var oid = Snmp.EncodeOid("1.3.6.1.2.1.1.5.0");
        byte[] vb = [0x30, (byte)(2 + oid.Length + 6), 0x06, (byte)oid.Length, .. oid, 0x04, 0x04, .. "SW-1"u8.ToArray()];
        byte[] pdu = [0xA2, (byte)(9 + 2 + vb.Length), 0x02, 0x01, 0x07, 0x02, 0x01, 0x00, 0x02, 0x01, 0x00, 0x30, (byte)vb.Length, .. vb];
        byte[] msg = [0x30, (byte)(3 + 8 + pdu.Length), 0x02, 0x01, 0x01, 0x04, 0x06, .. "public"u8.ToArray(), .. pdu];
        var r = Snmp.ParseResponse(msg)!.Value;
        Assert.Equal(7, r.RequestId);
        Assert.Equal("1.3.6.1.2.1.1.5.0", r.Value.Oid);
        Assert.Equal("SW-1", r.Value.Value);
        Assert.Equal("sysName", Snmp.Label(r.Value.Oid));
    }

    [Fact]
    public void Request_is_well_formed()
    {
        var p = Snmp.BuildRequest(5, "public", "1.3.6.1.2.1.1", next: true, v1: false);
        Assert.Equal(0x30, p[0]);
        Assert.Equal(p.Length - 2, p[1]);
        Assert.Contains((byte)0xA1, p);
    }
}

public class DhcpServerTests
{
    private static byte[] Request(byte type, string mac, IPAddress? want = null, IPAddress? server = null)
    {
        var p = new byte[240];
        p[0] = 1; p[1] = 1; p[2] = 6;
        BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(4), 0x1234);
        Convert.FromHexString(mac.Replace(":", "")).CopyTo(p, 28);
        BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(236), 0x63825363);
        var o = new List<byte> { 53, 1, type };
        if (want is not null) o.AddRange([50, 4, .. want.GetAddressBytes()]);
        if (server is not null) o.AddRange([54, 4, .. server.GetAddressBytes()]);
        o.Add(255);
        return [.. p, .. o];
    }

    [Fact]
    public void Discover_then_request_leases_the_first_free_address()
    {
        var server = IPAddress.Parse("192.168.1.250");
        var s = new DhcpServer(new DhcpServerOptions(server, IPAddress.Parse("192.168.1.100"), IPAddress.Parse("192.168.1.110"),
            IPAddress.Parse("255.255.255.0"), IPAddress.Parse("192.168.1.1"), null)) { IsTaken = (_, _) => false };
        var offer = s.Handle(Request(1, "BC:AD:28:00:00:01"))!;
        Assert.Equal(2, offer[0]);
        Assert.Equal("192.168.1.100", new IPAddress(offer.AsSpan(16, 4)).ToString());
        Assert.Equal(2, DhcpServer.ParseOptions(offer)[53][0]);

        var ack = s.Handle(Request(3, "BC:AD:28:00:00:01", IPAddress.Parse("192.168.1.100"), server))!;
        Assert.Equal(5, DhcpServer.ParseOptions(ack)[53][0]);
        Assert.Equal("192.168.1.1", new IPAddress(DhcpServer.ParseOptions(ack)[3]).ToString());
        Assert.Single(s.Leases);

        // A second device gets the next address.
        var offer2 = s.Handle(Request(1, "BC:AD:28:00:00:02"))!;
        Assert.Equal("192.168.1.101", new IPAddress(offer2.AsSpan(16, 4)).ToString());
    }

    [Fact]
    public void Addresses_another_device_uses_are_skipped()
    {
        var used = new[] { "192.168.1.100", "192.168.1.101" };
        var s = new DhcpServer(new DhcpServerOptions(IPAddress.Parse("192.168.1.250"), IPAddress.Parse("192.168.1.100"), IPAddress.Parse("192.168.1.110"),
            IPAddress.Parse("255.255.255.0"), null, null)) { IsTaken = (ip, _) => used.Contains(ip.ToString()) };
        var offer = s.Handle(Request(1, "BC:AD:28:00:00:01"))!;
        Assert.Equal("192.168.1.102", new IPAddress(offer.AsSpan(16, 4)).ToString());
    }

    [Fact]
    public void Request_for_another_server_is_ignored_and_bad_pool_is_rejected()
    {
        var server = IPAddress.Parse("10.0.0.1");
        var o = new DhcpServerOptions(server, IPAddress.Parse("10.0.0.10"), IPAddress.Parse("10.0.0.20"), IPAddress.Parse("255.255.255.0"), null, null);
        Assert.Null(new DhcpServer(o).Handle(Request(3, "AA:BB:CC:DD:EE:FF", IPAddress.Parse("10.0.0.10"), IPAddress.Parse("10.0.0.2"))));
        Assert.NotNull((o with { PoolEnd = IPAddress.Parse("10.0.1.5") }).Validate());
        Assert.Null(o.Validate());
    }
}

public class TftpAndSyslogTests
{
    [Fact]
    public void Read_request_with_options_is_parsed()
    {
        byte[] p = [0, 1, .. "digicap.dav\0octet\0blksize\01468\0tsize\00\0"u8.ToArray()];
        var r = TftpServer.ParseRequest(p)!.Value;
        Assert.Equal(1, r.Op);
        Assert.Equal("digicap.dav", r.File);
        Assert.Equal("1468", r.Options["blksize"]);
    }

    [Fact]
    public void File_names_cannot_leave_the_folder()
    {
        var root = Path.Combine(Path.GetTempPath(), "netrix-tftp-test");
        var t = new TftpServer(IPAddress.Loopback, root, false);
        Assert.NotNull(t.Resolve("digicap.dav"));
        Assert.NotNull(t.Resolve("/fw/digicap.dav"));
        Assert.Null(t.Resolve("../secret.txt"));
        Assert.Null(t.Resolve("..\\..\\Windows\\win.ini"));
    }

    [Theory]
    [InlineData(@"D:\")]
    [InlineData(@"C:\tftp\")]
    [InlineData(@"C:\tftp")]
    public void Any_folder_works_including_a_drive_root(string root)
    {
        var t = new TftpServer(IPAddress.Loopback, root, false);
        Assert.Equal(Path.Combine(root, "fw.bin"), t.Resolve("fw.bin"));
        Assert.Null(t.Resolve("../fw.bin"));
    }

    [Fact]
    public void Syslog_priority_becomes_severity()
    {
        var m = SyslogServer.Parse("<12>Port 7 link down"u8.ToArray(), IPAddress.Parse("192.168.1.4"));
        Assert.Equal("Warning", m.Severity);
        Assert.Equal("Port 7 link down", m.Text);
    }
}

public class SmallToolTests
{
    [Fact]
    public void Payload_text_escapes_and_hex()
    {
        Assert.Equal("GET /\r\n"u8.ToArray(), NetQueries.ParsePayload("GET /\\r\\n"));
        Assert.Equal(new byte[] { 0x01, 0x0A, 0xFF }, NetQueries.ParsePayload("hex: 01 0a ff"));
        Assert.Throws<FormatException>(() => NetQueries.ParsePayload("hex: 0"));
    }

    [Fact]
    public void Http_banner_shows_status_and_server()
    {
        Assert.Equal("HTTP/1.1 200 OK · App-webs/", NetQueries.SummariseBanner("HTTP/1.1 200 OK\r\nServer: App-webs/\r\n\r\n"));
        Assert.Equal("SSH-2.0-dropbear_2019.78", NetQueries.SummariseBanner("SSH-2.0-dropbear_2019.78\r\n"));
    }

    [Fact]
    public void Wifi_list_is_parsed_from_netsh()
    {
        const string text = """
            SSID 1 : Site-AP
                Network type            : Infrastructure
                Authentication          : WPA2-Personal
                BSSID 1                 : 8a:5a:56:f2:13:bf
                     Signal             : 82%
                     Radio type         : 802.11ac
                     Channel            : 36
                BSSID 2                 : 8a:5a:56:f2:13:c0
                     Signal             : 40%
                     Channel            : 6
            """;
        var list = PcNetwork.ParseWifi(text);
        Assert.Equal(2, list.Count);
        Assert.Equal("8A:5A:56:F2:13:BF", list[0].Bssid);
        Assert.Equal("5 GHz", list[0].Band);
        Assert.Equal("2.4 GHz", list[1].Band);
        Assert.All(list, n => Assert.Equal("Site-AP", n.Ssid));
    }

    [Fact]
    public void Prefix_from_mask() => Assert.Equal(20, Ipv4Subnet.PrefixFromMask(IPAddress.Parse("255.255.240.0")));
}

public class TftpLoopbackTests
{
    [Fact]
    public async Task Client_downloads_a_file_over_loopback()
    {
        var root = Path.Combine(Path.GetTempPath(), "netrix-tftp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var content = Enumerable.Range(0, 1300).Select(i => (byte)i).ToArray(); // three 512-byte blocks
        await File.WriteAllBytesAsync(Path.Combine(root, "fw.bin"), content);

        var server = new TftpServer(IPAddress.Loopback, root, false);
        try { server.Start(); }
        catch (System.Net.Sockets.SocketException) { return; } // port 69 busy on this machine: nothing to test

        using var client = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        byte[] rrq = [0, 1, .. "fw.bin\0octet\0"u8.ToArray()];
        await client.SendAsync(rrq, rrq.Length, new IPEndPoint(IPAddress.Loopback, 69));
        var received = new List<byte>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            var r = await client.ReceiveAsync(cts.Token);
            Assert.Equal(3, BinaryPrimitives.ReadUInt16BigEndian(r.Buffer));
            var block = BinaryPrimitives.ReadUInt16BigEndian(r.Buffer.AsSpan(2));
            received.AddRange(r.Buffer.AsSpan(4).ToArray());
            byte[] ack = [0, 4, (byte)(block >> 8), (byte)block];
            await client.SendAsync(ack, ack.Length, r.RemoteEndPoint);
            if (r.Buffer.Length - 4 < 512) break;
        }
        Assert.Equal(content, received.ToArray());

        // Upload with the same name: the earlier file is kept beside the new one.
        await server.DisposeAsync();
        await using var writable = new TftpServer(IPAddress.Loopback, root, true);
        writable.Start();
        using var up = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        byte[] wrq = [0, 2, .. "fw.bin\0octet\0"u8.ToArray()];
        await up.SendAsync(wrq, wrq.Length, new IPEndPoint(IPAddress.Loopback, 69));
        var ready = await up.ReceiveAsync(cts.Token);
        byte[] data = [0, 3, 0, 1, 7, 8, 9];
        await up.SendAsync(data, data.Length, ready.RemoteEndPoint);
        await up.ReceiveAsync(cts.Token);
        for (var i = 0; i < 50 && Directory.GetFiles(root).Length != 2; i++) await Task.Delay(50);
        await Task.Delay(100);
        Assert.Equal([7, 8, 9], await File.ReadAllBytesAsync(Path.Combine(root, "fw.bin")));
        Assert.Equal(content, await File.ReadAllBytesAsync(Assert.Single(Directory.GetFiles(root, "fw.bin.*.old"))));
        Directory.Delete(root, true);
    }
}
