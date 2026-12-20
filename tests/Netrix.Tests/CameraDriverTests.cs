using System.Net;
using System.Text;
using Netrix.Core.Models;
using Netrix.Devices.Cameras;
using Netrix.Devices.Cameras.Dahua;
using Netrix.Devices.Cameras.Hikvision;
using Xunit;

namespace Netrix.Tests;

/// <summary>Fake device: answers by "METHOD path" and records every request.</summary>
internal sealed class FakeDevice : HttpMessageHandler
{
    private readonly Dictionary<string, Func<HttpResponseMessage>> _routes = new(StringComparer.Ordinal);
    public List<(string Method, string PathAndQuery, string? Body)> Requests { get; } = [];

    public FakeDevice On(string method, string pathAndQuery, string body, HttpStatusCode status = HttpStatusCode.OK)
    {
        _routes[$"{method} {pathAndQuery}"] = () => new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8) };
        return this;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
        var key = $"{request.Method} {request.RequestUri!.PathAndQuery}";
        Requests.Add((request.Method.Method, request.RequestUri.PathAndQuery, body));
        return _routes.TryGetValue(key, out var make) ? make() : new HttpResponseMessage(HttpStatusCode.NotFound);
    }
}

public class HikvisionDriverTests
{
    private const string Ns = "xmlns=\"http://www.hikvision.com/ver20/XMLSchema\" version=\"2.0\"";
    private static readonly DeviceEndpoint Ep = new("192.168.1.64", "admin", "pw");

    private static string DeviceInfo(string type, string model) => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <DeviceInfo {Ns}><deviceName>Gate</deviceName><model>{model}</model><serialNumber>DS-X20240101AAWR123</serialNumber>
        <macAddress>bc:ad:28:01:02:03</macAddress><firmwareVersion>V5.7.3</firmwareVersion><firmwareReleasedDate>build 220112</firmwareReleasedDate>
        <deviceType>{type}</deviceType></DeviceInfo>
        """;

    [Fact]
    public async Task Reads_device_info()
    {
        var dev = new FakeDevice().On("GET", "/ISAPI/System/deviceInfo", DeviceInfo("IPCamera", "DS-2CD2143G2-I"));
        using var d = new HikvisionDriver(Ep, dev);
        var info = await d.GetInfoAsync();
        Assert.Equal("DS-2CD2143G2-I", info.Model);
        Assert.Equal("BC:AD:28:01:02:03", info.MacAddress);
        Assert.Equal(DeviceKind.IpCamera, info.Kind);
        Assert.Equal("V5.7.3", info.Firmware);
    }

    [Fact]
    public async Task Nvr_channels_with_online_status_and_rtsp_port()
    {
        var dev = new FakeDevice()
            .On("GET", "/ISAPI/System/deviceInfo", DeviceInfo("NVR", "DS-7608NI-K2"))
            .On("GET", "/ISAPI/Security/adminAccesses", $"<AdminAccessProtocolList {Ns}><AdminAccessProtocol><protocol>RTSP</protocol><portNo>1554</portNo></AdminAccessProtocol></AdminAccessProtocolList>")
            .On("GET", "/ISAPI/ContentMgmt/InputProxy/channels", $"""
                <InputProxyChannelList {Ns}>
                  <InputProxyChannel><id>1</id><name>Gate</name><sourceInputPortDescriptor><ipAddress>192.168.1.64</ipAddress></sourceInputPortDescriptor></InputProxyChannel>
                  <InputProxyChannel><id>2</id><name>Lobby</name><sourceInputPortDescriptor><ipAddress>192.168.1.65</ipAddress></sourceInputPortDescriptor></InputProxyChannel>
                </InputProxyChannelList>
                """)
            .On("GET", "/ISAPI/ContentMgmt/InputProxy/channels/status", $"""
                <InputProxyChannelStatusList {Ns}>
                  <InputProxyChannelStatus><id>1</id><online>true</online></InputProxyChannelStatus>
                  <InputProxyChannelStatus><id>2</id><online>false</online></InputProxyChannelStatus>
                </InputProxyChannelStatusList>
                """);
        using var d = new HikvisionDriver(Ep, dev);
        var channels = await d.GetChannelsAsync();

        Assert.Equal(2, channels.Count);
        Assert.True(channels[0].Online);
        Assert.False(channels[1].Online);
        Assert.Equal("192.168.1.65", channels[1].SourceAddress);
        Assert.Equal("rtsp://192.168.1.64:1554/Streaming/Channels/201", channels[1].MainStream!.ToString());
        Assert.Equal("rtsp://192.168.1.64:1554/Streaming/Channels/202", channels[1].SubStream!.ToString());
    }

    [Fact]
    public async Task Set_time_keeps_device_offset_and_switches_to_manual()
    {
        var dev = new FakeDevice()
            .On("GET", "/ISAPI/System/time", $"<Time {Ns}><timeMode>NTP</timeMode><localTime>2020-01-01T00:00:00+05:30</localTime><timeZone>CST-5:30:00</timeZone></Time>")
            .On("PUT", "/ISAPI/System/time", $"<ResponseStatus {Ns}><statusCode>1</statusCode><statusString>OK</statusString></ResponseStatus>");
        using var d = new HikvisionDriver(Ep, dev);
        await d.SetTimeAsync(new DateTime(2026, 12, 20, 14, 5, 9));

        var put = dev.Requests.Single(r => r.Method == "PUT").Body!;
        Assert.Contains("<localTime>2026-12-20T14:05:09+05:30</localTime>", put);
        Assert.Contains("<timeMode>manual</timeMode>", put);
        Assert.Contains("<timeZone>CST-5:30:00</timeZone>", put); // untouched
    }

    [Fact]
    public async Task Set_network_edits_only_managed_fields()
    {
        var dev = new FakeDevice()
            .On("GET", "/ISAPI/System/Network/interfaces", $"<NetworkInterfaceList {Ns}><NetworkInterface><id>1</id></NetworkInterface></NetworkInterfaceList>")
            .On("GET", "/ISAPI/System/Network/interfaces/1/ipAddress", $"""
                <IPAddress {Ns}><ipVersion>dual</ipVersion><addressingType>static</addressingType><ipAddress>192.168.1.64</ipAddress>
                <subnetMask>255.255.255.0</subnetMask><DefaultGateway><ipAddress>192.168.1.1</ipAddress></DefaultGateway>
                <ipV6AddressingType>ra</ipV6AddressingType></IPAddress>
                """)
            .On("PUT", "/ISAPI/System/Network/interfaces/1/ipAddress", $"<ResponseStatus {Ns}><statusCode>7</statusCode><statusString>Reboot Required</statusString></ResponseStatus>");
        using var d = new HikvisionDriver(Ep, dev);
        await d.SetNetworkAsync(new NetworkSettings(false, "10.0.0.64", "255.255.255.0", "10.0.0.1", "8.8.8.8", null));

        var put = dev.Requests.Single(r => r.Method == "PUT").Body!;
        Assert.Contains("<ipAddress>10.0.0.64</ipAddress>", put);
        Assert.Contains("<DefaultGateway><ipAddress>10.0.0.1</ipAddress></DefaultGateway>", put);
        Assert.Contains("<PrimaryDNS><ipAddress>8.8.8.8</ipAddress></PrimaryDNS>", put);
        Assert.Contains("<ipV6AddressingType>ra</ipV6AddressingType>", put);
        Assert.Contains("hikvision.com/ver20", put);
        Assert.True(d.NeedsReboot);
    }

    [Fact]
    public async Task Stream_read_and_write()
    {
        var dev = new FakeDevice()
            .On("GET", "/ISAPI/Streaming/channels/101", $"""
                <StreamingChannel {Ns}><id>101</id><Video><videoCodecType>H.264</videoCodecType><videoResolutionWidth>2560</videoResolutionWidth>
                <videoResolutionHeight>1440</videoResolutionHeight><videoQualityControlType>VBR</videoQualityControlType><constantBitRate>4096</constantBitRate>
                <vbrUpperCap>6144</vbrUpperCap><maxFrameRate>2500</maxFrameRate><GovLength>50</GovLength></Video></StreamingChannel>
                """)
            .On("GET", "/ISAPI/Streaming/channels/101/capabilities", $"""
                <StreamingChannel {Ns}><Video><videoCodecType opt="H.264,H.265">H.264</videoCodecType>
                <videoResolutionWidth opt="2560,1920,1280">2560</videoResolutionWidth><videoResolutionHeight opt="1440,1080,720">1440</videoResolutionHeight></Video></StreamingChannel>
                """)
            .On("PUT", "/ISAPI/Streaming/channels/101", $"<ResponseStatus {Ns}><statusCode>1</statusCode></ResponseStatus>");
        using var d = new HikvisionDriver(Ep, dev);
        var main = (await d.GetStreamsAsync(1)).Single(s => s.IsMain);

        Assert.Equal(25, main.FrameRate);
        Assert.Equal(6144, main.BitrateKbps);
        Assert.Equal(BitrateMode.Variable, main.BitrateMode);
        Assert.Equal(["H.264", "H.265"], main.CodecOptions);
        Assert.Contains((1920, 1080), main.ResolutionOptions);

        await d.SetStreamAsync(main with { Codec = "H.265", Width = 1920, Height = 1080, FrameRate = 15, BitrateKbps = 2048 });
        var put = dev.Requests.Single(r => r.Method == "PUT").Body!;
        Assert.Contains("<videoCodecType>H.265</videoCodecType>", put);
        Assert.Contains("<maxFrameRate>1500</maxFrameRate>", put);
        Assert.Contains("<vbrUpperCap>2048</vbrUpperCap>", put);
        Assert.Contains("<constantBitRate>4096</constantBitRate>", put);
    }

    [Fact]
    public async Task Error_status_becomes_friendly_message()
    {
        var dev = new FakeDevice()
            .On("GET", "/ISAPI/System/time", $"<Time {Ns}><timeMode>manual</timeMode><localTime>2020-01-01T00:00:00Z</localTime></Time>")
            .On("PUT", "/ISAPI/System/time", $"<ResponseStatus {Ns}><statusCode>6</statusCode><statusString>Invalid Content</statusString><subStatusCode>badParameters</subStatusCode></ResponseStatus>");
        using var d = new HikvisionDriver(Ep, dev);
        var ex = await Assert.ThrowsAsync<DeviceException>(() => d.SetTimeAsync(DateTime.Now));
        Assert.Contains("rejected one of the values", ex.Message);
    }

    [Fact]
    public async Task Wrong_password_is_reported_as_auth_failure()
    {
        var dev = new FakeDevice().On("GET", "/ISAPI/System/deviceInfo", "", HttpStatusCode.Unauthorized);
        using var d = new HikvisionDriver(Ep, dev);
        var ex = await Assert.ThrowsAsync<DeviceException>(() => d.GetInfoAsync());
        Assert.True(ex.IsAuthFailure);
        Assert.Contains("lock", ex.Message);
    }

    [Fact]
    public async Task Firmware_upload_sends_whole_file_then_reboots()
    {
        var ok = $"<ResponseStatus {Ns}><statusCode>1</statusCode></ResponseStatus>";
        var dev = new FakeDevice()
            .On("PUT", "/ISAPI/System/updateFirmware", ok)
            .On("PUT", "/ISAPI/System/reboot", ok);
        using var d = new HikvisionDriver(Ep, dev);
        var file = new MemoryStream(new byte[300_000]);
        var reports = new List<UpgradeProgress>();
        await d.UpgradeFirmwareAsync(file, file.Length, new SyncProgress<UpgradeProgress>(reports.Add));

        Assert.Equal(300_000, dev.Requests.Single(r => r.PathAndQuery == "/ISAPI/System/updateFirmware").Body!.Length);
        Assert.Contains(dev.Requests, r => r.PathAndQuery == "/ISAPI/System/reboot");
        Assert.Equal(UpgradeStage.Done, reports[^1].Stage);
        Assert.Contains(reports, r => r.Stage == UpgradeStage.Uploading && r.Percent == 100);
    }

    [Fact]
    public async Task Storage_status()
    {
        var dev = new FakeDevice().On("GET", "/ISAPI/ContentMgmt/Storage", $"""
            <storage {Ns}><hddList><hdd><id>1</id><hddName>hdd1</hddName><hddType>SATA</hddType><status>ok</status><capacity>3815447</capacity><freeSpace>1024</freeSpace></hdd>
            <hdd><id>2</id><hddName>hdd2</hddName><status>unformatted</status><capacity>953869</capacity><freeSpace>0</freeSpace></hdd></hddList></storage>
            """);
        using var d = new HikvisionDriver(Ep, dev);
        var disks = await d.GetStorageAsync();
        Assert.True(disks[0].IsHealthy);
        Assert.Equal(3815447, disks[0].CapacityMb);
        Assert.False(disks[1].IsHealthy);
        Assert.Contains("format", disks[1].Status);
    }
}

public class DahuaDriverTests
{
    private static readonly DeviceEndpoint Ep = new("192.168.1.108", "admin", "pw");

    private static FakeDevice Identity(string cls, string type) => new FakeDevice()
        .On("GET", "/cgi-bin/magicBox.cgi?action=getSystemInfo", "deviceType=" + type + "\r\nserialNumber=6F0123PAZ12345\r\nhardwareVersion=1.00\r\n")
        .On("GET", "/cgi-bin/magicBox.cgi?action=getDeviceType", "type=" + type + "\r\n")
        .On("GET", "/cgi-bin/magicBox.cgi?action=getDeviceClass", "class=" + cls + "\r\n")
        .On("GET", "/cgi-bin/magicBox.cgi?action=getSoftwareVersion", "version=4.001.0000000.3.R,build:2022-04-20\r\n")
        .On("GET", "/cgi-bin/magicBox.cgi?action=getMachineName", "name=XVR-Office\r\n")
        .On("GET", "/cgi-bin/magicBox.cgi?action=getVendor", "vendor=General\r\n")
        .On("GET", "/cgi-bin/configManager.cgi?action=getConfig&name=Network",
            "table.Network.DefaultInterface=eth0\r\ntable.Network.eth0.IPAddress=192.168.1.108\r\ntable.Network.eth0.SubnetMask=255.255.255.0\r\n" +
            "table.Network.eth0.DefaultGateway=192.168.1.1\r\ntable.Network.eth0.DhcpEnable=false\r\ntable.Network.eth0.DnsServers[0]=8.8.8.8\r\n" +
            "table.Network.eth0.PhysicalAddress=3c:ef:8c:aa:bb:cc\r\n");

    [Fact]
    public async Task Cp_plus_identity()
    {
        using var d = new DahuaDriver(Ep, Identity("XVR", "CP-UVR-0801E1-CS"));
        var info = await d.GetInfoAsync();
        Assert.Equal("CP Plus", info.Manufacturer);
        Assert.Equal(DeviceKind.Dvr, info.Kind);
        Assert.Equal("4.001.0000000.3.R", info.Firmware);
        Assert.Equal("2022-04-20", info.FirmwareDate);
        Assert.Equal("3C:EF:8C:AA:BB:CC", info.MacAddress);
        Assert.Equal("XVR-Office", info.DeviceName);
    }

    [Fact]
    public async Task Channels_and_rtsp_urls()
    {
        var dev = Identity("NVR", "DHI-NVR4108HS")
            .On("GET", "/cgi-bin/configManager.cgi?action=getConfig&name=RTSP", "table.RTSP.Enable=true\r\ntable.RTSP.Port=554\r\n")
            .On("GET", "/cgi-bin/configManager.cgi?action=getConfig&name=ChannelTitle", "table.ChannelTitle[0].Name=Gate\r\ntable.ChannelTitle[1].Name=Lobby\r\n")
            .On("GET", "/cgi-bin/LogicDeviceManager.cgi?action=getCameraState&uniqueChannels[0]=-1",
                "states[0].channel=0\r\nstates[0].connectionState=Connected\r\nstates[1].channel=1\r\nstates[1].connectionState=Unconnect\r\n");
        using var d = new DahuaDriver(Ep, dev);
        var ch = await d.GetChannelsAsync();
        Assert.Equal(2, ch.Count);
        Assert.Equal("Gate", ch[0].Name);
        Assert.True(ch[0].Online);
        Assert.False(ch[1].Online);
        Assert.Equal("rtsp://192.168.1.108:554/cam/realmonitor?channel=2&subtype=1", ch[1].SubStream!.ToString());
    }

    [Fact]
    public void Network_query_is_escaped()
    {
        var q = DahuaDriver.BuildNetworkQuery("eth0", new NetworkSettings(false, "10.0.0.108", "255.255.255.0", "10.0.0.1", "8.8.8.8", null));
        Assert.StartsWith("/cgi-bin/configManager.cgi?action=setConfig&Network.eth0.DhcpEnable=false&Network.eth0.IPAddress=10.0.0.108", q);
        Assert.Contains("Network.eth0.DnsServers[0]=8.8.8.8", q);
        Assert.DoesNotContain("DnsServers[1]", q);
    }

    [Fact]
    public async Task Set_time_sends_ok()
    {
        var dev = new FakeDevice().On("GET", "/cgi-bin/global.cgi?action=setCurrentTime&time=2026-12-20%2014%3A05%3A09", "OK\r\n");
        using var d = new DahuaDriver(Ep, dev);
        await d.SetTimeAsync(new DateTime(2026, 12, 20, 14, 5, 9));
    }

    [Fact]
    public async Task Refused_change_throws()
    {
        var dev = new FakeDevice().On("GET", "/cgi-bin/magicBox.cgi?action=reboot", "Error\r\nBad Request!\r\n");
        using var d = new DahuaDriver(Ep, dev);
        await Assert.ThrowsAsync<DeviceException>(() => d.RebootAsync());
    }

    [Fact]
    public async Task Streams_with_caps()
    {
        var dev = new FakeDevice()
            .On("GET", "/cgi-bin/configManager.cgi?action=getConfig&name=Encode",
                "table.Encode[0].MainFormat[0].Video.Compression=H.265\r\ntable.Encode[0].MainFormat[0].Video.Width=1920\r\n" +
                "table.Encode[0].MainFormat[0].Video.Height=1080\r\ntable.Encode[0].MainFormat[0].Video.FPS=25.000000\r\n" +
                "table.Encode[0].MainFormat[0].Video.BitRate=2048\r\ntable.Encode[0].MainFormat[0].Video.BitRateControl=CBR\r\n" +
                "table.Encode[0].ExtraFormat[0].Video.Compression=H.264\r\ntable.Encode[0].ExtraFormat[0].Video.Width=704\r\n" +
                "table.Encode[0].ExtraFormat[0].Video.Height=576\r\n")
            .On("GET", "/cgi-bin/encode.cgi?action=getConfigCaps&channel=1",
                "caps[0].MainFormat[0].Video.CompressionTypes=H.264,H.265\r\ncaps[0].MainFormat[0].Video.ResolutionTypes=1920x1080,1280x720\r\n");
        using var d = new DahuaDriver(Ep, dev);
        var streams = await d.GetStreamsAsync(1);
        var main = streams.Single(s => s.IsMain);
        Assert.Equal(25, main.FrameRate);
        Assert.Equal(BitrateMode.Constant, main.BitrateMode);
        Assert.Equal([(1920, 1080), (1280, 720)], main.ResolutionOptions);
        Assert.Equal(704, streams.Single(s => !s.IsMain).Width);

        var q = DahuaDriver.BuildStreamQuery(main with { BitrateKbps = 1024 });
        Assert.Contains("Encode[0].MainFormat[0].Video.BitRate=1024", q);
    }

    [Fact]
    public void Storage()
    {
        var t = "list.info[0].Name=/dev/sda\r\nlist.info[0].State=Success\r\nlist.info[0].Detail[0].TotalBytes=2000398934016.000000\r\n" +
                "list.info[0].Detail[0].UsedBytes=1000199467008.000000\r\nlist.info[0].Detail[0].IsError=false\r\n";
        var disks = DahuaDriver.ReadStorage(DahuaText.Parse(t));
        Assert.Single(disks);
        Assert.True(disks[0].IsHealthy);
        Assert.Equal(1907729, disks[0].CapacityMb);
        Assert.Equal(953864, disks[0].FreeMb);
    }
}

/// <summary>IProgress that reports synchronously (Progress&lt;T&gt; posts to a context, which tests don't have).</summary>
internal sealed class SyncProgress<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}

/// <summary>Fake ONVIF device: routes by the SOAP body's first element and checks WS-Security is present.</summary>
internal sealed class FakeOnvif : HttpMessageHandler
{
    private readonly Dictionary<string, string> _answers = new(StringComparer.Ordinal);
    public List<string> Bodies { get; } = [];

    public FakeOnvif On(string action, string innerXml)
    {
        _answers[action] = innerXml;
        return this;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = await request.Content!.ReadAsStringAsync(ct);
        Bodies.Add(body);
        var doc = System.Xml.Linq.XDocument.Parse(body);
        var action = doc.Descendants().First(e => e.Name.LocalName == "Body").Elements().First().Name.LocalName;
        if (!_answers.TryGetValue(action, out var inner))
            return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent(Fault("ter:ActionNotSupported")) };
        if (inner == "NOTAUTH")
            return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent(Fault("ter:NotAuthorized")) };
        var xml = $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <SOAP-ENV:Envelope xmlns:SOAP-ENV="http://www.w3.org/2003/05/soap-envelope" xmlns:tt="http://www.onvif.org/ver10/schema"
              xmlns:tds="http://www.onvif.org/ver10/device/wsdl" xmlns:trt="http://www.onvif.org/ver10/media/wsdl">
              <SOAP-ENV:Body>{inner}</SOAP-ENV:Body></SOAP-ENV:Envelope>
            """;
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(xml, Encoding.UTF8, "application/soap+xml") };
    }

    private static string Fault(string sub) => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <env:Envelope xmlns:env="http://www.w3.org/2003/05/soap-envelope" xmlns:ter="http://www.onvif.org/ver10/error"><env:Body><env:Fault>
        <env:Code><env:Value>env:Sender</env:Value><env:Subcode><env:Value>{sub}</env:Value></env:Subcode></env:Code>
        <env:Reason><env:Text xml:lang="en">Sender not Authorized</env:Text></env:Reason></env:Fault></env:Body></env:Envelope>
        """;
}

public class OnvifDriverTests
{
    private static readonly DeviceEndpoint Ep = new("192.168.0.120", "camuser", "pw", HttpPort: 2020);

    private const string Clock = """
        <tds:GetSystemDateAndTimeResponse><tds:SystemDateAndTime><tt:DateTimeType>NTP</tt:DateTimeType>
        <tt:UTCDateTime><tt:Time><tt:Hour>8</tt:Hour><tt:Minute>30</tt:Minute><tt:Second>0</tt:Second></tt:Time><tt:Date><tt:Year>2026</tt:Year><tt:Month>12</tt:Month><tt:Day>20</tt:Day></tt:Date></tt:UTCDateTime>
        <tt:LocalDateTime><tt:Time><tt:Hour>14</tt:Hour><tt:Minute>0</tt:Minute><tt:Second>0</tt:Second></tt:Time><tt:Date><tt:Year>2026</tt:Year><tt:Month>12</tt:Month><tt:Day>20</tt:Day></tt:Date></tt:LocalDateTime>
        </tds:SystemDateAndTime></tds:GetSystemDateAndTimeResponse>
        """;

    private static FakeOnvif Tapo() => new FakeOnvif()
        .On("GetSystemDateAndTime", Clock)
        .On("GetDeviceInformation", "<tds:GetDeviceInformationResponse><tds:Manufacturer>tp-link</tds:Manufacturer><tds:Model>Tapo C200</tds:Model><tds:FirmwareVersion>1.3.6</tds:FirmwareVersion><tds:SerialNumber>ab12</tds:SerialNumber><tds:HardwareId>3.0</tds:HardwareId></tds:GetDeviceInformationResponse>")
        .On("GetNetworkInterfaces", "<tds:GetNetworkInterfacesResponse><tds:NetworkInterfaces token=\"eth0\"><tt:Enabled>true</tt:Enabled><tt:Info><tt:HwAddress>50-91-e3-01-02-03</tt:HwAddress></tt:Info><tt:IPv4><tt:Enabled>true</tt:Enabled><tt:Config><tt:Manual><tt:Address>192.168.0.120</tt:Address><tt:PrefixLength>24</tt:PrefixLength></tt:Manual><tt:DHCP>false</tt:DHCP></tt:Config></tt:IPv4></tds:NetworkInterfaces></tds:GetNetworkInterfacesResponse>")
        .On("GetCapabilities", "<tds:GetCapabilitiesResponse><tds:Capabilities><tt:Media><tt:XAddr>http://192.168.0.120:2020/onvif/service</tt:XAddr></tt:Media></tds:Capabilities></tds:GetCapabilitiesResponse>")
        .On("GetProfiles", """
            <trt:GetProfilesResponse>
              <trt:Profiles token="profile_1"><tt:Name>mainStream</tt:Name><tt:VideoSourceConfiguration token="vsc"><tt:SourceToken>vs1</tt:SourceToken></tt:VideoSourceConfiguration>
                <tt:VideoEncoderConfiguration token="main"><tt:Name>main</tt:Name><tt:Encoding>H264</tt:Encoding><tt:Resolution><tt:Width>1920</tt:Width><tt:Height>1080</tt:Height></tt:Resolution>
                <tt:Quality>4</tt:Quality><tt:RateControl><tt:FrameRateLimit>15</tt:FrameRateLimit><tt:EncodingInterval>1</tt:EncodingInterval><tt:BitrateLimit>2048</tt:BitrateLimit></tt:RateControl></tt:VideoEncoderConfiguration></trt:Profiles>
              <trt:Profiles token="profile_2"><tt:Name>minorStream</tt:Name><tt:VideoSourceConfiguration token="vsc"><tt:SourceToken>vs1</tt:SourceToken></tt:VideoSourceConfiguration></trt:Profiles>
            </trt:GetProfilesResponse>
            """)
        .On("GetStreamUri", "<trt:GetStreamUriResponse><trt:MediaUri><tt:Uri>rtsp://10.9.9.9:554/stream1</tt:Uri></trt:MediaUri></trt:GetStreamUriResponse>");

    [Fact]
    public void Password_digest_matches_onvif_programmers_guide_example()
    {
        var nonce = Convert.FromBase64String("LKqI6G/AikKCQrN0zqZFlg==");
        Assert.Equal("tuOSpGlFlIXsozq4HFNeeGeFLEI=",
            Netrix.Devices.Cameras.Onvif.OnvifSoap.PasswordDigest(nonce, "2010-09-16T07:50:45Z", "userpassword"));
    }

    [Fact]
    public async Task Tapo_identity_and_mac()
    {
        var dev = Tapo();
        using var d = new Netrix.Devices.Cameras.Onvif.OnvifDriver(Ep, dev);
        var info = await d.GetInfoAsync();
        Assert.Equal(Netrix.Core.Brands.BrandFamily.TpLink, info.Family);
        Assert.Equal("Tapo C200", info.Model);
        Assert.Equal("50:91:E3:01:02:03", info.MacAddress);
        // Signed calls carry a UsernameToken; the clock probe doesn't.
        Assert.DoesNotContain("UsernameToken", dev.Bodies[0]);
        Assert.Contains("PasswordDigest", dev.Bodies[1]);
        Assert.Contains("2026-12-20T08:30:0", dev.Bodies[1]); // created uses the device's clock
    }

    [Fact]
    public async Task Channels_group_profiles_and_fix_stream_host()
    {
        using var d = new Netrix.Devices.Cameras.Onvif.OnvifDriver(Ep, Tapo());
        var ch = Assert.Single(await d.GetChannelsAsync());
        Assert.Equal("rtsp://192.168.0.120:554/stream1", ch.MainStream!.ToString());
        Assert.NotNull(ch.SubStream);
        var main = Assert.Single(await d.GetStreamsAsync(1));
        Assert.Equal(15, main.FrameRate);
        Assert.Equal(2048, main.BitrateKbps);
    }

    [Fact]
    public async Task Network_prefix_becomes_mask()
    {
        using var d = new Netrix.Devices.Cameras.Onvif.OnvifDriver(Ep, Tapo());
        var n = await d.GetNetworkAsync();
        Assert.Equal("192.168.0.120", n.IpAddress);
        Assert.Equal("255.255.255.0", n.SubnetMask);
        Assert.False(n.Dhcp);
    }

    [Fact]
    public async Task Not_authorized_fault_is_auth_failure()
    {
        var dev = new FakeOnvif().On("GetSystemDateAndTime", Clock).On("GetDeviceInformation", "NOTAUTH");
        using var d = new Netrix.Devices.Cameras.Onvif.OnvifDriver(Ep, dev);
        var ex = await Assert.ThrowsAsync<DeviceException>(() => d.GetInfoAsync());
        Assert.True(ex.IsAuthFailure);
    }

    [Fact]
    public async Task Factory_stops_probing_on_wrong_password()
    {
        var calls = 0;
        var ex = await Assert.ThrowsAsync<DeviceException>(() => CameraDriverFactory.ConnectAsync(
            new DeviceEndpoint("192.168.1.64", "admin", "bad"), Netrix.Core.Brands.BrandFamily.Unknown,
            _ => { calls++; return new FakeDevice().On("GET", "/ISAPI/System/deviceInfo", "", HttpStatusCode.Unauthorized); }));
        Assert.True(ex.IsAuthFailure);
        Assert.Equal(1, calls);
    }
}

public class FirmwareCheckTests
{
    private static CameraInfo Hik(string model) => new(Netrix.Core.Brands.BrandFamily.Hikvision, "ISAPI", DeviceKind.IpCamera, null, "Hikvision", model, null, null, null, null, null);
    private const CameraFeatures All = CameraFeatures.FirmwareUpgrade;

    [Fact]
    public void Blocks_archives_tiny_files_and_unsupported_protocols()
    {
        Assert.False(FirmwareCheck.Check("fw.zip", 50_000_000, Hik("DS-2CD2143G2-I"), All).CanProceed);
        Assert.False(FirmwareCheck.Check("digicap.dav", 1000, Hik("DS-2CD2143G2-I"), All).CanProceed);
        Assert.False(FirmwareCheck.Check("digicap.dav", 50_000_000, Hik("DS-2CD2143G2-I"), CameraFeatures.None).CanProceed);
    }

    [Fact]
    public void Warns_on_wrong_extension_and_model_mismatch()
    {
        var r = FirmwareCheck.Check("NVR_K51_EN_STD_V4.30.bin", 60_000_000, Hik("DS-2CD2143G2-I"), All);
        Assert.True(r.CanProceed);
        Assert.Contains(r.Warnings, w => w.Contains(".dav"));
        Assert.Contains(r.Warnings, w => w.Contains("doesn't mention"));
    }

    [Fact]
    public void Matching_model_in_name_has_no_mismatch_warning()
    {
        var r = FirmwareCheck.Check("DS-2CD2143G2_V5.7.3.dav", 60_000_000, Hik("DS-2CD2143G2-I"), All);
        Assert.DoesNotContain(r.Warnings, w => w.Contains("doesn't mention"));
    }

    [Fact]
    public void Model_tokens()
    {
        Assert.Contains("2CD2143G2", FirmwareCheck.ModelTokens("DS-2CD2143G2-I"));
        Assert.Contains("2CD2143", FirmwareCheck.ModelTokens("DS-2CD2143G2-I"));
        Assert.DoesNotContain("DS", FirmwareCheck.ModelTokens("DS-2CD2143G2-I"));
    }
}
