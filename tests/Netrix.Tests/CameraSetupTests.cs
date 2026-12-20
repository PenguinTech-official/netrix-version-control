using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Netrix.Core.Cctv;
using Netrix.Devices.Cameras;
using Netrix.Devices.Cameras.Hikvision;
using Netrix.Devices.Cameras.Setup;
using Xunit;

namespace Netrix.Tests;

public class CameraSetupTests
{
    [Theory]
    [InlineData("Field2026", null)]
    [InlineData("short1A", "8 to 16")]
    [InlineData("abcdefghijk", "two of")]
    [InlineData("Admin12345", "admin")]
    [InlineData("Pass word12", "spaces")]
    [InlineData("Toolongpassword123", "8 to 16")]
    public void Setup_password_rules(string password, string? problem)
    {
        var result = SetupPassword.Problem(password);
        if (problem is null) Assert.Null(result);
        else Assert.Contains(problem, result, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Setup_password_must_match_confirmation() =>
        Assert.Contains("match", SetupPassword.Problem("Field2026", "Field2027"));

    [Fact]
    public void Activate_status_is_read()
    {
        Assert.Equal(HikvisionActivation.Status.NotActivated, HikvisionActivation.ParseStatus("<?xml version=\"1.0\"?><ActivateStatus><Activated>false</Activated></ActivateStatus>"));
        Assert.Equal(HikvisionActivation.Status.Activated, HikvisionActivation.ParseStatus("<ActivateStatus><Activated>true</Activated></ActivateStatus>"));
        Assert.Equal(HikvisionActivation.Status.Unknown, HikvisionActivation.ParseStatus("not xml"));
    }

    [Fact]
    public void Challenge_round_trip_and_password_encryption()
    {
        using var rsa = RSA.Create(1024);
        var body = HikvisionActivation.BuildChallengeBody(rsa);
        var device = SimulatedHik.FromChallenge(body);
        var random = RandomNumberGenerator.GetHexString(32, lowercase: true);
        var reply = device.Challenge(random);

        Assert.Equal(random, HikvisionActivation.ReadChallenge(reply, rsa));
        var encrypted = HikvisionActivation.EncryptPassword(random, "Field2026");
        Assert.Equal("Field2026", SimulatedHik.Decrypt(random, encrypted));
    }

    [Fact]
    public async Task Activates_a_simulated_device_over_http()
    {
        using var device = new SimulatedHik();
        Assert.Equal(HikvisionActivation.Status.NotActivated, await HikvisionActivation.GetStatusAsync("localhost", device.Port));
        await HikvisionActivation.ActivateAsync("localhost", "Field2026", device.Port);
        Assert.Equal("Field2026", device.Password);
        Assert.Equal(HikvisionActivation.Status.Activated, await HikvisionActivation.GetStatusAsync("localhost", device.Port));
    }

    [Fact]
    public async Task Weak_password_is_refused_before_sending()
    {
        using var device = new SimulatedHik();
        await Assert.ThrowsAsync<DeviceException>(() => HikvisionActivation.ActivateAsync("localhost", "12345678", device.Port));
        Assert.Null(device.Password);
    }

    [Fact]
    public void Hikvision_record_search()
    {
        var xml = HikvisionDriver.BuildRecordSearch(3, new DateTime(2026, 12, 20, 10, 0, 0), new DateTime(2026, 12, 20, 12, 0, 0));
        Assert.Contains("<trackID>301</trackID>", xml);
        Assert.Contains("<startTime>2026-12-20T10:00:00Z</startTime>", xml);
        Assert.True(HikvisionDriver.ReadRecordSearch("<CMSearchResult><responseStatusStrg>MORE</responseStatusStrg><numOfMatches>1</numOfMatches></CMSearchResult>"));
        Assert.False(HikvisionDriver.ReadRecordSearch("<CMSearchResult><responseStatusStrg>NO MATCHES</responseStatusStrg><numOfMatches>0</numOfMatches></CMSearchResult>"));
        Assert.Null(HikvisionDriver.ReadRecordSearch("<html/>"));
    }

    [Fact]
    public void Storage_and_days()
    {
        // 8 × 4096 kbps for 30 days = 8 × 512,000 B/s × 2,592,000 s ≈ 10.6 TB.
        Assert.Equal(10.6, Math.Round(CctvCalc.StorageTb(8, 4096, 30), 1));
        Assert.Equal(12, CctvCalc.SuggestDiskTb(10.6));
        Assert.Equal(30, Math.Round(CctvCalc.DaysOnDisk(10.6 / CctvCalc.UsableFraction, 8, 4096)));
        Assert.Equal(5.3, Math.Round(CctvCalc.StorageTb(8, 4096, 30, 50), 1));
    }

    [Fact]
    public void Bitrate_suggestion_follows_codec_and_fps()
    {
        var twoMp = CctvCalc.Resolutions[0];
        Assert.Equal(4096, CctvCalc.SuggestKbps(twoMp, VideoCodec.H264, 25));
        Assert.Equal(2048, CctvCalc.SuggestKbps(twoMp, VideoCodec.H265, 25));
        Assert.True(CctvCalc.SuggestKbps(twoMp, VideoCodec.H265, 12) < 2048);
    }

    [Fact]
    public void Poe_budget()
    {
        var (watts, percent) = CctvCalc.PoeUse([(8, 6), (1, 25)], 120);
        Assert.Equal(73, watts);
        Assert.Equal(61, Math.Round(percent));
        Assert.Equal(32.8, CctvCalc.TotalMbps(8, 4096), 1);
    }

    /// <summary>A minimal not-yet-activated Hikvision: activateStatus, challenge and activate over HTTP.</summary>
    private sealed class SimulatedHik : IDisposable
    {
        private readonly HttpListener _listener = new();
        private RSA? _clientKey;
        private string? _random;

        public SimulatedHik()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            Port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            _listener.Prefixes.Add($"http://localhost:{Port}/");
            _listener.Start();
            _ = Task.Run(ServeAsync);
        }

        public int Port { get; }
        public string? Password { get; private set; }

        public static SimulatedHik FromChallenge(string body) => new(ReadKey(body));

        private SimulatedHik(RSA key) { _clientKey = key; Port = 0; }

        private static RSA ReadKey(string body)
        {
            var b64 = Regex.Match(body, "<key>(.*?)</key>").Groups[1].Value;
            var modulus = Convert.FromHexString(Encoding.ASCII.GetString(Convert.FromBase64String(b64)));
            var rsa = RSA.Create();
            rsa.ImportParameters(new RSAParameters { Modulus = modulus, Exponent = [1, 0, 1] });
            return rsa;
        }

        public string Challenge(string random)
        {
            _random = random;
            var cipher = _clientKey!.Encrypt(Encoding.UTF8.GetBytes(random), RSAEncryptionPadding.Pkcs1);
            var key = Convert.ToBase64String(Encoding.ASCII.GetBytes(Convert.ToHexStringLower(cipher)));
            return $"<?xml version=\"1.0\" encoding=\"UTF-8\"?><Challenge version=\"2.0\"><key>{key}</key></Challenge>";
        }

        public static string Decrypt(string random, string encrypted)
        {
            using var aes = Aes.Create();
            aes.Key = Convert.FromHexString(random);
            var cipher = Convert.FromHexString(Encoding.ASCII.GetString(Convert.FromBase64String(encrypted)));
            var plain = Encoding.ASCII.GetString(aes.DecryptEcb(cipher, PaddingMode.None)).TrimEnd('\0');
            Assert.StartsWith(random[..16], plain);
            return plain[16..];
        }

        private async Task ServeAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); }
                catch (Exception) { return; }
                using var reader = new StreamReader(ctx.Request.InputStream);
                var body = await reader.ReadToEndAsync();
                var path = ctx.Request.Url!.AbsolutePath;
                string reply;
                if (path == "/SDK/activateStatus")
                    reply = $"<ActivateStatus><Activated>{(Password is null ? "false" : "true")}</Activated></ActivateStatus>";
                else if (path == "/ISAPI/Security/challenge" && ctx.Request.HttpMethod == "POST")
                {
                    _clientKey = ReadKey(body);
                    reply = Challenge(RandomNumberGenerator.GetHexString(32, lowercase: true));
                }
                else if (path == "/ISAPI/System/activate" && ctx.Request.HttpMethod == "PUT")
                {
                    var enc = Regex.Match(body, "<password>(.*?)</password>").Groups[1].Value;
                    Password = Decrypt(_random!, enc);
                    reply = "<ResponseStatus><statusCode>1</statusCode><statusString>OK</statusString></ResponseStatus>";
                }
                else { ctx.Response.StatusCode = 404; reply = ""; }
                var bytes = Encoding.UTF8.GetBytes(reply);
                ctx.Response.ContentType = "application/xml";
                await ctx.Response.OutputStream.WriteAsync(bytes);
                ctx.Response.Close();
            }
        }

        public void Dispose()
        {
            if (_listener.IsListening) _listener.Stop();
            _listener.Close();
            _clientKey?.Dispose();
        }
    }
}
