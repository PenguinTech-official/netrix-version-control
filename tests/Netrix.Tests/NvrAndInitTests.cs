using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Netrix.Core.Models;
using Netrix.Devices.Cameras;
using Netrix.Devices.Cameras.Dahua;
using Netrix.Devices.Cameras.Hikvision;
using Netrix.Discovery.Model;
using Netrix.Discovery.Probes;
using Xunit;

namespace Netrix.Tests;

public class NvrAndInitTests
{
    private static byte[] Packet(string json) => new byte[32].Concat(Encoding.UTF8.GetBytes(json)).ToArray();

    [Theory]
    [InlineData("SerialNo")]
    [InlineData("SerialNumber")]
    [InlineData("DeviceSN")]
    [InlineData("SN")]
    public void Dahua_serial_is_read_from_any_known_field(string field)
    {
        var json = "{\"params\":{\"deviceInfo\":{\"DeviceType\":\"CP-UNR-108F1\",\"IPv4Address\":{\"IPAddress\":\"192.168.1.108\"},\"" + field + "\":\"ABC123\"}}}";
        var obs = DahuaProbe.Parse(Packet(json), IPAddress.Parse("192.168.1.108"))!;
        Assert.Equal("ABC123", obs.SerialNumber);
    }

    [Theory]
    [InlineData("false", true)]
    [InlineData("0", true)]
    [InlineData("\"false\"", true)]
    [InlineData("true", false)]
    [InlineData("1", false)]
    public void Dahua_not_initialised_flag_variants(string value, bool expected)
    {
        using var doc = JsonDocument.Parse("{\"Init\":" + value + "}");
        Assert.Equal(expected, DahuaProbe.NotInitialised(doc.RootElement));
    }

    [Fact]
    public void Login_fills_serial_and_firmware_but_keeps_scanned_brand()
    {
        var d = new DiscoveredDevice(IPAddress.Parse("10.0.0.5")) { Brand = "CP PLUS", Kind = DeviceKind.Unknown };
        d.LearnFromLogin("Dahua", "CP-UNR-108F1", "SN1", "4.0", DeviceKind.Nvr);
        Assert.Equal("CP PLUS", d.Brand);
        Assert.Equal("SN1", d.SerialNumber);
        Assert.Equal("4.0", d.Firmware);
        Assert.Equal(DeviceKind.Nvr, d.Kind);
    }

    [Fact]
    public void Encryption_info_public_key_is_parsed()
    {
        using var rsa = RSA.Create(1024);
        var p = rsa.ExportParameters(false);
        var pub = $"N:{Convert.ToHexString(p.Modulus!)},E:{Convert.ToHexString(p.Exponent!)}";
        var parsed = DahuaRpcSession.ParsePublicKey(pub)!.Value;
        Assert.Equal(p.Modulus, parsed.Modulus);
        Assert.Equal(p.Exponent, parsed.Exponent);
        Assert.Null(DahuaRpcSession.ParsePublicKey("garbage"));
    }

    [Fact]
    public void Init_content_round_trips_with_the_rsa_wrapped_key()
    {
        using var rsa = RSA.Create(1024);
        var body = new JsonObject { ["Pwd"] = "Netrix@2026" };
        var sent = DahuaRpcSession.Encrypt(body, rsa.ExportParameters(false), "AES-128");

        Assert.Equal("AES-128", sent["cipher"]!.GetValue<string>());
        var key = rsa.Decrypt(Convert.FromHexString(sent["salt"]!.GetValue<string>()), RSAEncryptionPadding.Pkcs1);
        Assert.Equal(16, key.Length);
        Assert.All(key, b => Assert.InRange(b, (byte)'0', (byte)'9'));
        var plain = DahuaRpcSession.Decrypt(sent["content"]!.GetValue<string>(), key);
        Assert.Equal(body.ToJsonString(), plain);
    }

    [Fact]
    public void Dahua_nvr_camera_list_is_read()
    {
        var all = DahuaText.Parse("""
            camera[0].Channel=0
            camera[0].DeviceInfo.Address=192.168.1.201
            camera[0].DeviceInfo.Port=37777
            camera[0].DeviceInfo.ProtocolType=Private
            camera[0].DeviceInfo.UserName=admin
            camera[0].DeviceInfo.Name=Gate
            camera[1].Channel=1
            camera[1].DeviceInfo.Address=
            camera[2].Channel=2
            camera[2].DeviceInfo.Address=192.168.1.203
            camera[2].DeviceInfo.ProtocolType=Onvif
            """);
        var state = DahuaText.Parse("""
            states[0].channel=0
            states[0].connectionState=Connected
            states[1].channel=2
            states[1].connectionState=Unconnect
            """);
        var cams = DahuaDriver.ReadNvrCameras(all, state);
        Assert.Equal(2, cams.Count);
        Assert.Equal(new NvrCamera(1, "Gate", "192.168.1.201", 37777, "Private", "admin", true), cams[0]);
        Assert.Equal(3, cams[1].Channel);
        Assert.False(cams[1].Online);
    }

    [Fact]
    public void Hikvision_nvr_channels_are_read_with_status()
    {
        const string ns = "xmlns=\"http://www.hikvision.com/ver20/XMLSchema\"";
        var list = XDocument.Parse($"""
            <InputProxyChannelList {ns}>
              <InputProxyChannel><id>1</id><name>Door</name>
                <sourceInputPortDescriptor><proxyProtocol>HIKVISION</proxyProtocol><ipAddress>192.168.1.65</ipAddress><managePortNo>8000</managePortNo><userName>admin</userName></sourceInputPortDescriptor>
              </InputProxyChannel>
            </InputProxyChannelList>
            """);
        var status = XDocument.Parse($"""<InputProxyChannelStatusList {ns}><InputProxyChannelStatus><id>1</id><online>true</online></InputProxyChannelStatus></InputProxyChannelStatusList>""");
        var cam = Assert.Single(HikvisionDriver.ReadNvrCameras(list, status));
        Assert.Equal(new NvrCamera(1, "Door", "192.168.1.65", 8000, "HIKVISION", "admin", true), cam);
    }

    [Fact]
    public void Hikvision_add_camera_xml_has_address_and_protocol()
    {
        var xml = HikvisionDriver.InputProxyXml(new NvrCameraSpec("192.168.1.70", 80, "admin", "pw", NvrCameraProtocol.Onvif, "Yard"), null);
        var s = xml.ToString();
        Assert.Contains("<proxyProtocol>ONVIF</proxyProtocol>", s);
        Assert.Contains("<ipAddress>192.168.1.70</ipAddress>", s);
        Assert.DoesNotContain("<id>", s);
    }
}
