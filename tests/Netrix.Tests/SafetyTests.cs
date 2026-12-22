using System.Net;
using System.Security.Cryptography;
using System.Text;
using Netrix.Core.Networking;
using Netrix.Devices.Cameras;
using Netrix.Devices.Cameras.Dahua;
using Netrix.Discovery.Adapters;
using Xunit;

namespace Netrix.Tests;

/// <summary>Things that could harm a device or a site if they broke: double flashing, account lockouts, leaked passwords.</summary>
public class SafetyTests
{
    private sealed class Device(Func<HttpRequestMessage, string, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<string> Urls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : Encoding.Latin1.GetString(await request.Content.ReadAsByteArrayAsync(ct));
            Urls.Add(request.RequestUri!.PathAndQuery);
            return answer(request, body);
        }
    }

    private static readonly DeviceEndpoint Ep = new("192.168.1.108", "admin", "Wrong@123");

    private static HttpResponseMessage Text(string s, HttpStatusCode status = HttpStatusCode.OK) => new(status) { Content = new StringContent(s) };

    private static async Task<(int Uploads, Exception? Error)> Upgrade(Func<int, HttpResponseMessage> onUpload)
    {
        var uploads = 0;
        var dev = new Device((r, _) => r.RequestUri!.Query.Contains("uploadFirmware") ? onUpload(++uploads) : Text("", HttpStatusCode.NotFound));
        using var d = new DahuaDriver(Ep, dev);
        var error = await Record.ExceptionAsync(() => d.UpgradeFirmwareAsync(new MemoryStream(new byte[5000]), 5000, new SyncProgress<UpgradeProgress>(_ => { })));
        return (uploads, error);
    }

    [Fact]
    public async Task Firmware_is_not_sent_again_after_the_connection_drops()
    {
        var (uploads, error) = await Upgrade(_ => throw new HttpRequestException("connection reset"));
        Assert.Equal(1, uploads);
        Assert.Contains("may be installing", Assert.IsType<DeviceException>(error).Message);
    }

    [Fact]
    public async Task Firmware_is_not_sent_again_after_a_server_error()
    {
        var (uploads, error) = await Upgrade(_ => Text("", HttpStatusCode.InternalServerError));
        Assert.Equal(1, uploads);
        Assert.IsType<DeviceException>(error);
    }

    [Fact]
    public async Task Firmware_second_format_is_tried_when_the_first_is_refused()
    {
        var (uploads, error) = await Upgrade(n => n == 1 ? Text("", HttpStatusCode.BadRequest) : Text("Error\r\nBad file"));
        Assert.Equal(2, uploads);
        Assert.Contains("didn't take the firmware", Assert.IsType<DeviceException>(error).Message);
    }

    [Fact]
    public async Task Refused_setup_never_tries_the_password()
    {
        using var rsa = RSA.Create(1024);
        var k = rsa.ExportParameters(false);
        var logins = 0;
        HttpMessageHandler Make() => new Device((_, b) =>
        {
            if (b.Contains("getEncryptInfo"))
                return Text($"{{\"result\":true,\"params\":{{\"pub\":\"N:{Convert.ToHexString(k.Modulus!)},E:{Convert.ToHexString(k.Exponent!)}\"}}}}");
            if (b.Contains("global.login")) logins++;
            return Text("{\"result\":false,\"error\":{\"code\":1,\"message\":\"refused\"}}");
        });
        var result = await DahuaRpcSession.TryInitialiseAsync(Ep, Make);
        Assert.Equal(InitOutcome.Refused, result.Outcome);
        Assert.Contains("refused", result.Detail);
        Assert.Equal(0, logins);
    }

    [Fact]
    public async Task Https_only_device_is_found_without_trying_the_password()
    {
        var bodies = new List<string>();
        HttpMessageHandler Make() => new Device((r, b) =>
        {
            if (r.RequestUri!.Scheme == "http") throw new HttpRequestException("refused");
            bodies.Add(b);
            return Text("{\"result\":false,\"params\":{\"random\":\"1\",\"realm\":\"r\",\"encryption\":\"Default\"},\"session\":1}");
        });
        var web = await DahuaRpcSession.FindWebAsync("192.168.1.108", "Wrong@123", Make);
        Assert.True(web!.UseHttps);
        Assert.Equal(443, web.HttpPort);
        Assert.Contains("\"password\":\"\"", Assert.Single(bodies));
    }

    [Fact]
    public async Task Bare_password_is_not_sent_over_plain_http()
    {
        var sent = new List<string>();
        using var rpc = new DahuaRpcSession(Ep, new Device((_, b) =>
        {
            sent.Add(b);
            return Text("{\"result\":false,\"params\":{\"random\":\"1\",\"realm\":\"r\",\"encryption\":\"Basic\"},\"session\":1}");
        }));
        Assert.Equal(RpcLogin.NotSupported, await rpc.LoginAsync());
        Assert.DoesNotContain(sent, b => b.Contains(Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:Wrong@123"))) || b.Contains("Wrong@123"));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "Error")]
    [InlineData(HttpStatusCode.BadRequest, "")]
    public async Task Nvr_camera_password_never_goes_in_the_address(HttpStatusCode status, string reply)
    {
        var dev = new Device((r, _) => r.RequestUri!.Query.Contains("addCameras") ? Text(reply, status) : Text("camera[0].Channel=0\r\n"));
        using var d = new DahuaDriver(Ep, dev);
        await Assert.ThrowsAsync<DeviceException>(() => d.AddNvrCameraAsync(new NvrCameraSpec("192.168.1.50", 80, "admin", "S3cretCam", NvrCameraProtocol.Onvif)));
        Assert.Single(dev.Urls, u => u.Contains("addCameras"));
        Assert.DoesNotContain(dev.Urls, u => u.Contains("S3cretCam"));
    }

    [Theory]
    [InlineData("192.168.1.5", true)]
    [InlineData("10.4.0.1", true)]
    [InlineData("172.20.0.1", true)]
    [InlineData("169.254.3.4", true)]
    [InlineData("172.32.0.1", false)]
    [InlineData("8.8.8.8", false)]
    public void Private_addresses(string ip, bool expected) => Assert.Equal(expected, Reachability.IsPrivate(IPAddress.Parse(ip)));

    [Fact]
    public async Task Public_address_never_needs_a_temporary_ip() => Assert.True(await Reachability.IsRoutedAsync(IPAddress.Parse("203.0.113.9")));

    [Fact]
    public void Saved_host_names_sort_last_instead_of_throwing()
    {
        string?[] saved = ["nvr.local", "192.168.1.20", null, "fe80::1", "192.168.1.3"];
        Assert.Equal(["192.168.1.3", "192.168.1.20", "nvr.local", null, "fe80::1"], saved.OrderBy(Ipv4Subnet.SortKey));
    }
}
