using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Xml.Linq;
using Netrix.Core.Brands;
using Netrix.Core.Models;
using Netrix.Devices.Http;
using static Netrix.Devices.Cameras.Hikvision.IsapiXml;

namespace Netrix.Devices.Cameras.Hikvision;

/// <summary>
/// Hikvision and Prama (same firmware family) over ISAPI. Settings are changed by reading the
/// device's own XML, editing only the fields Netrix manages, and sending the same document back.
/// </summary>
public sealed class HikvisionDriver : ICameraDriver
{
    private readonly DeviceHttp _http;
    private DeviceKind _kind = DeviceKind.Unknown;
    private string? _networkInterfaceId;

    public HikvisionDriver(DeviceEndpoint endpoint, HttpMessageHandler? handler = null)
    {
        Endpoint = endpoint;
        _http = new DeviceHttp(endpoint, handler);
    }

    public BrandFamily Family => BrandFamily.Hikvision;
    public string Protocol => "Hikvision ISAPI";
    public DeviceEndpoint Endpoint { get; }

    public CameraFeatures Features =>
        CameraFeatures.LiveView | CameraFeatures.Snapshot | CameraFeatures.TimeRead | CameraFeatures.TimeSet |
        CameraFeatures.NetworkRead | CameraFeatures.NetworkSet | CameraFeatures.StreamRead | CameraFeatures.StreamSet |
        CameraFeatures.Storage | CameraFeatures.ConfigBackup | CameraFeatures.FirmwareUpgrade | CameraFeatures.Reboot |
        CameraFeatures.Ptz | CameraFeatures.Users | (_kind is DeviceKind.Nvr or DeviceKind.Dvr ? CameraFeatures.NvrCameras : CameraFeatures.Image);

    // ---- Identity ------------------------------------------------------------------------

    public async Task<CameraInfo> GetInfoAsync(CancellationToken ct = default)
    {
        var doc = Parse(await _http.GetStringAsync("/ISAPI/System/deviceInfo", ct).ConfigureAwait(false));
        var model = Value(doc, "model");
        _kind = KindFrom(Value(doc, "deviceType"), model);
        return new CameraInfo(
            BrandFamily.Hikvision, Protocol, _kind,
            Value(doc, "deviceName"), "Hikvision", model, Value(doc, "serialNumber"),
            Netrix.Core.Networking.MacAddressFormat.Normalize(Value(doc, "macAddress")),
            Value(doc, "firmwareVersion"), Value(doc, "firmwareReleasedDate"), Value(doc, "hardwareVersion"));
    }

    internal static DeviceKind KindFrom(string? deviceType, string? model)
    {
        var t = (deviceType ?? "").ToUpperInvariant();
        var m = (model ?? "").ToUpperInvariant();
        if (t.Contains("NVR") || m.Contains("NVR") || m.StartsWith("DS-76") || m.StartsWith("DS-77") || m.StartsWith("DS-96")) return DeviceKind.Nvr;
        if (t.Contains("DVR") || t.Contains("DVS") || m.StartsWith("DS-72") || m.StartsWith("IDS-72") || m.StartsWith("DS-71")) return DeviceKind.Dvr;
        return DeviceKind.IpCamera;
    }

    // ---- Channels / live / snapshot ------------------------------------------------------

    public async Task<IReadOnlyList<VideoChannel>> GetChannelsAsync(CancellationToken ct = default)
    {
        if (_kind == DeviceKind.Unknown) await GetInfoAsync(ct).ConfigureAwait(false);
        var rtspPort = await TryGetRtspPortAsync(ct).ConfigureAwait(false);
        var channels = new SortedDictionary<int, VideoChannel>();

        // Analog inputs (DVR) and the camera's own sensor.
        var inputs = await TryGetAsync("/ISAPI/System/Video/inputs/channels", ct).ConfigureAwait(false);
        if (inputs is not null)
        {
            foreach (var ch in All(inputs, "VideoInputChannel"))
            {
                if (Int(ch, "id") is not { } id) continue;
                var res = Value(ch, "resDesc");
                bool? online = res is null ? null : !res.Contains("NO VIDEO", StringComparison.OrdinalIgnoreCase);
                channels[id] = MakeChannel(id, Value(ch, "name") ?? $"Camera {id:00}", online, null, rtspPort,
                    _kind == DeviceKind.Dvr ? "Analog" : null);
            }
        }

        // IP channels (NVR, hybrid DVR).
        if (_kind is DeviceKind.Nvr or DeviceKind.Dvr)
        {
            var list = await TryGetAsync("/ISAPI/ContentMgmt/InputProxy/channels", ct).ConfigureAwait(false);
            var status = await TryGetAsync("/ISAPI/ContentMgmt/InputProxy/channels/status", ct).ConfigureAwait(false);
            var online = status is null
                ? new Dictionary<int, bool>()
                : All(status, "InputProxyChannelStatus")
                    .Where(s => Int(s, "id") is not null)
                    .ToDictionary(s => Int(s, "id")!.Value, s => Bool(s, "online") ?? false);
            if (list is not null)
            {
                foreach (var ch in All(list, "InputProxyChannel"))
                {
                    if (Int(ch, "id") is not { } id) continue;
                    var ip = Value(ch, "sourceInputPortDescriptor", "ipAddress");
                    channels[id] = MakeChannel(id, Value(ch, "name") ?? $"IP camera D{id}", online.TryGetValue(id, out var o) ? o : null, ip, rtspPort,
                        Value(ch, "sourceInputPortDescriptor", "proxyProtocol"));
                }
            }
        }

        if (channels.Count == 0) channels[1] = MakeChannel(1, "Camera 1", true, null, rtspPort, null);
        return channels.Values.ToList();
    }

    private VideoChannel MakeChannel(int id, string name, bool? online, string? source, int rtspPort, string? note) =>
        new(id, name, online, source, StreamUri(id, true, rtspPort), StreamUri(id, false, rtspPort), note);

    internal Uri StreamUri(int channel, bool main, int rtspPort) =>
        new UriBuilder("rtsp", Endpoint.Host, rtspPort, $"/Streaming/Channels/{channel}0{(main ? 1 : 2)}").Uri;

    private async Task<int> TryGetRtspPortAsync(CancellationToken ct)
    {
        var doc = await TryGetAsync("/ISAPI/Security/adminAccesses", ct).ConfigureAwait(false);
        if (doc is null) return Endpoint.RtspPort;
        foreach (var p in All(doc, "AdminAccessProtocol"))
        {
            if (string.Equals(Value(p, "protocol"), "RTSP", StringComparison.OrdinalIgnoreCase) && Int(p, "portNo") is { } port)
                return port;
        }
        return Endpoint.RtspPort;
    }

    public Task<byte[]> GetSnapshotAsync(int channel, CancellationToken ct = default) =>
        _http.GetBytesAsync($"/ISAPI/Streaming/channels/{channel}01/picture", ct, TimeSpan.FromSeconds(20));

    // ---- Time ----------------------------------------------------------------------------

    public async Task<DateTime?> GetTimeAsync(CancellationToken ct = default)
    {
        var doc = Parse(await _http.GetStringAsync("/ISAPI/System/time", ct).ConfigureAwait(false));
        return ParseLocalTime(Value(doc, "localTime"));
    }

    internal static DateTime? ParseLocalTime(string? text)
    {
        if (text is null) return null;
        // "2024-03-05T14:22:10+05:30" — keep the wall-clock part as the device shows it.
        var wall = text.Length >= 19 ? text[..19] : text;
        return DateTime.TryParseExact(wall, "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t : null;
    }

    public async Task SetTimeAsync(DateTime localTime, CancellationToken ct = default)
    {
        var doc = Parse(await _http.GetStringAsync("/ISAPI/System/time", ct).ConfigureAwait(false));
        var root = doc.Root!;
        var current = Value(doc, "localTime");
        // Reuse the device's own UTC offset suffix so its time zone stays as configured.
        var suffix = current is { Length: > 19 } ? current[19..] : "";
        Set(root, "manual", "timeMode");
        Set(root, localTime.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture) + suffix, "localTime");
        await PutXmlAsync("/ISAPI/System/time", doc, ct).ConfigureAwait(false);
    }

    // ---- Network -------------------------------------------------------------------------

    public bool NeedsReboot { get; private set; }

    public string? FirmwareNote => null;

    private async Task<string> NetworkPathAsync(CancellationToken ct)
    {
        if (_networkInterfaceId is null)
        {
            var list = await TryGetAsync("/ISAPI/System/Network/interfaces", ct).ConfigureAwait(false);
            _networkInterfaceId = list is null ? "1" : Value(list, "NetworkInterface", "id") ?? "1";
        }
        return $"/ISAPI/System/Network/interfaces/{_networkInterfaceId}/ipAddress";
    }

    public async Task<NetworkSettings> GetNetworkAsync(CancellationToken ct = default)
    {
        var doc = Parse(await _http.GetStringAsync(await NetworkPathAsync(ct).ConfigureAwait(false), ct).ConfigureAwait(false));
        return new NetworkSettings(
            string.Equals(Value(doc, "addressingType"), "dynamic", StringComparison.OrdinalIgnoreCase),
            Value(doc, "IPAddress", "ipAddress"), Value(doc, "subnetMask"),
            Value(doc, "DefaultGateway", "ipAddress"), Value(doc, "PrimaryDNS", "ipAddress"), Value(doc, "SecondaryDNS", "ipAddress"));
    }

    public async Task SetNetworkAsync(NetworkSettings s, CancellationToken ct = default)
    {
        var path = await NetworkPathAsync(ct).ConfigureAwait(false);
        var doc = Parse(await _http.GetStringAsync(path, ct).ConfigureAwait(false));
        var root = doc.Root!;
        Set(root, s.Dhcp ? "dynamic" : "static", "addressingType");
        if (!s.Dhcp)
        {
            Set(root, s.IpAddress ?? "", "ipAddress");
            Set(root, s.SubnetMask ?? "", "subnetMask");
            Set(root, s.Gateway ?? "0.0.0.0", "DefaultGateway", "ipAddress");
            if (!string.IsNullOrWhiteSpace(s.Dns1)) Set(root, s.Dns1, "PrimaryDNS", "ipAddress");
            if (!string.IsNullOrWhiteSpace(s.Dns2)) Set(root, s.Dns2, "SecondaryDNS", "ipAddress");
        }
        await PutXmlAsync(path, doc, ct).ConfigureAwait(false);
    }

    // ---- Streams -------------------------------------------------------------------------

    public async Task<IReadOnlyList<StreamSettings>> GetStreamsAsync(int channel, CancellationToken ct = default)
    {
        var result = new List<StreamSettings>();
        foreach (var main in new[] { true, false })
        {
            var id = $"{channel}0{(main ? 1 : 2)}";
            var doc = await TryGetAsync($"/ISAPI/Streaming/channels/{id}", ct).ConfigureAwait(false);
            if (doc is null) continue;
            var caps = await TryGetAsync($"/ISAPI/Streaming/channels/{id}/capabilities", ct).ConfigureAwait(false);
            result.Add(ReadStream(channel, main, doc, caps));
        }
        return result;
    }

    internal static StreamSettings ReadStream(int channel, bool main, XDocument doc, XDocument? caps)
    {
        var mode = Value(doc, "Video", "videoQualityControlType")?.ToUpperInvariant() switch
        {
            "CBR" => BitrateMode.Constant,
            "VBR" => BitrateMode.Variable,
            _ => BitrateMode.Unknown,
        };
        var bitrate = mode == BitrateMode.Variable
            ? Int(doc, "Video", "vbrUpperCap") ?? Int(doc, "Video", "constantBitRate")
            : Int(doc, "Video", "constantBitRate") ?? Int(doc, "Video", "vbrUpperCap");
        var fps = Int(doc, "Video", "maxFrameRate");

        var widths = Options(caps, "Video", "videoResolutionWidth");
        var heights = Options(caps, "Video", "videoResolutionHeight");
        var resolutions = new List<(int, int)>();
        for (var i = 0; i < Math.Min(widths.Count, heights.Count); i++)
            if (int.TryParse(widths[i], out var w) && int.TryParse(heights[i], out var h)) resolutions.Add((w, h));

        return new StreamSettings(
            channel, main, Value(doc, "Video", "videoCodecType"),
            Int(doc, "Video", "videoResolutionWidth"), Int(doc, "Video", "videoResolutionHeight"),
            fps is null ? null : fps / 100, mode, bitrate, Int(doc, "Video", "GovLength"),
            Options(caps, "Video", "videoCodecType"), resolutions);
    }

    public async Task SetStreamAsync(StreamSettings s, CancellationToken ct = default)
    {
        var path = $"/ISAPI/Streaming/channels/{s.Channel}0{(s.IsMain ? 1 : 2)}";
        var doc = Parse(await _http.GetStringAsync(path, ct).ConfigureAwait(false));
        ApplyStream(doc, s);
        await PutXmlAsync(path, doc, ct).ConfigureAwait(false);
    }

    internal static void ApplyStream(XDocument doc, StreamSettings s)
    {
        var video = Find(doc, "Video") ?? throw new DeviceException("The device's stream settings have no Video section.");
        if (s.Codec is not null) Set(video, s.Codec, "videoCodecType");
        if (s.Width is { } w && s.Height is { } h)
        {
            Set(video, w.ToString(CultureInfo.InvariantCulture), "videoResolutionWidth");
            Set(video, h.ToString(CultureInfo.InvariantCulture), "videoResolutionHeight");
        }
        if (s.FrameRate is { } fps) Set(video, (fps * 100).ToString(CultureInfo.InvariantCulture), "maxFrameRate");
        if (s.BitrateMode != BitrateMode.Unknown) Set(video, s.BitrateMode == BitrateMode.Constant ? "CBR" : "VBR", "videoQualityControlType");
        if (s.BitrateKbps is { } kbps)
        {
            var text = kbps.ToString(CultureInfo.InvariantCulture);
            if (s.BitrateMode == BitrateMode.Variable) Set(video, text, "vbrUpperCap");
            else Set(video, text, "constantBitRate");
        }
        if (s.Gop is { } gop) Set(video, gop.ToString(CultureInfo.InvariantCulture), "GovLength");
    }

    // ---- Storage -------------------------------------------------------------------------

    public async Task<IReadOnlyList<StorageDisk>> GetStorageAsync(CancellationToken ct = default)
    {
        var doc = await TryGetAsync("/ISAPI/ContentMgmt/Storage", ct).ConfigureAwait(false);
        return doc is null ? [] : ReadStorage(doc);
    }

    internal static IReadOnlyList<StorageDisk> ReadStorage(XDocument doc) =>
        All(doc, "hdd").Concat(All(doc, "nas")).Select(d =>
        {
            var status = Value(d, "status") ?? "unknown";
            var healthy = status.ToLowerInvariant() is "ok" or "idle" or "sleeping" or "normal";
            return new StorageDisk(
                Value(d, "id") ?? "?", Value(d, "hddName") ?? Value(d, "nasName") ?? $"Disk {Value(d, "id")}",
                StorageStatusText(status), healthy, Long(d, "capacity"), Long(d, "freeSpace"),
                d.Name.LocalName == "nas" ? "NAS" : Value(d, "hddType"));
        }).ToList();

    private static string StorageStatusText(string status) => status.ToLowerInvariant() switch
    {
        "ok" or "normal" => "Normal",
        "unformatted" => "Not formatted — format it in the NVR",
        "idle" => "Idle",
        "sleeping" => "Sleeping",
        "error" => "Error — check or replace the disk",
        "smarterror" or "smartfailed" => "S.M.A.R.T. warning — replace soon",
        "abnormal" => "Abnormal",
        _ => status,
    };

    // ---- Recording check -----------------------------------------------------------------

    public async Task<bool?> HasRecordingAsync(int channel, DateTime from, DateTime to, CancellationToken ct = default)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/ISAPI/ContentMgmt/search")
        {
            Content = new StringContent(BuildRecordSearch(channel, from, to), Encoding.UTF8, "application/xml"),
        };
        string reply;
        try
        {
            reply = await _http.SendStringAsync(request, ct).ConfigureAwait(false);
        }
        catch (DeviceException ex) when (!ex.IsAuthFailure)
        {
            return null;
        }
        return ReadRecordSearch(reply);
    }

    /// <summary>Main-stream track (channel × 100 + 1), at most one result, device local time.</summary>
    internal static string BuildRecordSearch(int channel, DateTime from, DateTime to) =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
        "<CMSearchDescription version=\"2.0\" xmlns=\"http://www.hikvision.com/ver20/XMLSchema\">" +
        $"<searchID>{Guid.NewGuid().ToString().ToUpperInvariant()}</searchID>" +
        $"<trackList><trackID>{channel * 100 + 1}</trackID></trackList>" +
        $"<timeSpanList><timeSpan><startTime>{from:yyyy-MM-ddTHH:mm:ss}Z</startTime><endTime>{to:yyyy-MM-ddTHH:mm:ss}Z</endTime></timeSpan></timeSpanList>" +
        "<maxResults>1</maxResults><searchResultPostion>0</searchResultPostion>" +
        "<metadataList><metadataDescriptor>//recordType.meta.std-cgi.com</metadataDescriptor></metadataList>" +
        "</CMSearchDescription>";

    internal static bool? ReadRecordSearch(string xml)
    {
        XDocument doc;
        try { doc = XDocument.Parse(xml); }
        catch (System.Xml.XmlException) { return null; }
        var status = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "responseStatusStrg")?.Value.Trim().ToUpperInvariant();
        var matches = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "numOfMatches")?.Value.Trim();
        if (status is "OK" or "MORE") return true;
        if (status == "NO MATCHES") return false;
        return int.TryParse(matches, out var n) ? n > 0 : null;
    }

    // ---- Maintenance ---------------------------------------------------------------------

    public Task<byte[]> BackupConfigAsync(CancellationToken ct = default) =>
        _http.GetBytesAsync("/ISAPI/System/configurationData", ct, TimeSpan.FromMinutes(3));

    public async Task UpgradeFirmwareAsync(Stream firmware, long length, IProgress<UpgradeProgress> progress, CancellationToken ct = default)
    {
        var body = new ProgressStream(firmware, length, (done, total) =>
            progress.Report(new UpgradeProgress(UpgradeStage.Uploading, total == 0 ? 0 : (int)(done * 100 / total), $"Uploading {done / 1048576.0:0.0} / {total / 1048576.0:0.0} MB")));
        var request = new HttpRequestMessage(HttpMethod.Put, "/ISAPI/System/updateFirmware")
        {
            Content = new StreamContent(body, 64 * 1024),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Content.Headers.ContentLength = length;
        request.Headers.ExpectContinue = true; // get the Digest challenge before sending 50+ MB

        progress.Report(new UpgradeProgress(UpgradeStage.Uploading, 0, "Uploading firmware…"));
        var response = await _http.SendStringAsync(request, ct, TimeSpan.FromMinutes(20)).ConfigureAwait(false);
        EnsureOk(response);

        // Some models flash after the upload returns; follow upgradeStatus until it settles.
        for (var i = 0; i < 180; i++)
        {
            var status = await TryGetAsync("/ISAPI/System/upgradeStatus", ct).ConfigureAwait(false);
            if (status is null || Bool(status, "upgrading") != true) break;
            var pct = Int(status, "percent") ?? 0;
            progress.Report(new UpgradeProgress(UpgradeStage.Installing, pct, $"Installing… {pct}%"));
            await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        }

        progress.Report(new UpgradeProgress(UpgradeStage.Rebooting, 100, "Rebooting to finish. It's back in 2–5 minutes."));
        try
        {
            await RebootAsync(ct).ConfigureAwait(false);
        }
        catch (DeviceException)
        {
            // Many models reboot on their own after flashing and drop the connection; that's fine.
        }
        progress.Report(new UpgradeProgress(UpgradeStage.Done, 100, "Firmware sent. Reconnect after the device restarts and check the version."));
    }

    public async Task RebootAsync(CancellationToken ct = default)
    {
        var response = await _http.SendStringAsync(new HttpRequestMessage(HttpMethod.Put, "/ISAPI/System/reboot"), ct).ConfigureAwait(false);
        EnsureOk(response);
    }

    // ---- PTZ -----------------------------------------------------------------------------

    private static readonly XNamespace Hik = "http://www.hikvision.com/ver20/XMLSchema";

    /// <summary>NVRs forward PTZ to the camera on that channel through PTZCtrlProxy.</summary>
    internal string PtzPath(int channel) =>
        _kind is DeviceKind.Nvr or DeviceKind.Dvr ? $"/ISAPI/ContentMgmt/PTZCtrlProxy/channels/{channel}" : $"/ISAPI/PTZCtrl/channels/{channel}";

    private static int Speed(double v) => (int)Math.Round(Math.Clamp(v, -1, 1) * 100);

    public Task PtzMoveAsync(int channel, double pan, double tilt, double zoom, CancellationToken ct = default) =>
        SendXmlAsync(HttpMethod.Put, PtzPath(channel) + "/continuous",
            new XElement(Hik + "PTZData", new XAttribute("version", "2.0"),
                new XElement(Hik + "pan", Speed(pan)), new XElement(Hik + "tilt", Speed(tilt)), new XElement(Hik + "zoom", Speed(zoom))), ct);

    public Task PtzStopAsync(int channel, CancellationToken ct = default) => PtzMoveAsync(channel, 0, 0, 0, ct);

    public Task PtzGotoPresetAsync(int channel, int preset, CancellationToken ct = default) =>
        SendXmlAsync(HttpMethod.Put, $"{PtzPath(channel)}/presets/{preset}/goto", null, ct);

    // ---- Image ---------------------------------------------------------------------------

    public async Task<ImageSettings> GetImageAsync(int channel, CancellationToken ct = default)
    {
        EnsureCameraForImage();
        var color = await TryGetAsync($"/ISAPI/Image/channels/{channel}/color", ct).ConfigureAwait(false)
                    ?? throw new NotSupportedException("This camera doesn't offer colour settings over ISAPI.");
        var sharp = await TryGetAsync($"/ISAPI/Image/channels/{channel}/sharpness", ct).ConfigureAwait(false);
        return ReadImage(channel, color, sharp);
    }

    internal static ImageSettings ReadImage(int channel, XDocument color, XDocument? sharp) =>
        new(channel, Int(color, "brightnessLevel"), Int(color, "contrastLevel"), Int(color, "saturationLevel"),
            sharp is null ? null : Int(sharp, "SharpnessLevel"));

    public async Task SetImageAsync(ImageSettings s, CancellationToken ct = default)
    {
        EnsureCameraForImage();
        var path = $"/ISAPI/Image/channels/{s.Channel}";
        var color = await TryGetAsync(path + "/color", ct).ConfigureAwait(false) ?? throw new NotSupportedException("No colour settings on this camera.");
        if (s.Brightness is { } b) Set(color.Root!, b.ToString(), "brightnessLevel");
        if (s.Contrast is { } c) Set(color.Root!, c.ToString(), "contrastLevel");
        if (s.Saturation is { } sa) Set(color.Root!, sa.ToString(), "saturationLevel");
        await PutXmlAsync(path + "/color", color, ct).ConfigureAwait(false);
        if (s.Sharpness is { } sh && await TryGetAsync(path + "/sharpness", ct).ConfigureAwait(false) is { } sharp)
        {
            Set(sharp.Root!, sh.ToString(), "SharpnessLevel");
            await PutXmlAsync(path + "/sharpness", sharp, ct).ConfigureAwait(false);
        }
    }

    private void EnsureCameraForImage()
    {
        if (_kind is DeviceKind.Nvr or DeviceKind.Dvr)
            throw new NotSupportedException("Change picture settings on the camera itself: add the camera's own IP and connect to it.");
    }

    // ---- NVR channels (InputProxy) ----------------------------------------------------------

    public async Task<IReadOnlyList<NvrCamera>> GetNvrCamerasAsync(CancellationToken ct = default)
    {
        var list = Parse(await _http.GetStringAsync("/ISAPI/ContentMgmt/InputProxy/channels", ct).ConfigureAwait(false));
        var status = await TryGetAsync("/ISAPI/ContentMgmt/InputProxy/channels/status", ct).ConfigureAwait(false);
        return ReadNvrCameras(list, status);
    }

    internal static IReadOnlyList<NvrCamera> ReadNvrCameras(XDocument list, XDocument? status)
    {
        var online = status is null ? [] : All(status, "InputProxyChannelStatus")
            .Where(s => Int(s, "id") is not null)
            .GroupBy(s => Int(s, "id")!.Value).ToDictionary(g => g.Key, g => Bool(g.First(), "online"));
        return All(list, "InputProxyChannel").Select(c =>
        {
            var id = Int(c, "id") ?? 0;
            var src = Find(c, "sourceInputPortDescriptor") ?? c;
            return new NvrCamera(id, Value(c, "name"), Value(src, "ipAddress") ?? Value(src, "hostName"), Int(src, "managePortNo"),
                Value(src, "proxyProtocol"), Value(src, "userName"), online.TryGetValue(id, out var o) ? o : null);
        }).Where(c => c.Channel > 0).OrderBy(c => c.Channel).ToList();
    }

    public async Task AddNvrCameraAsync(NvrCameraSpec camera, CancellationToken ct = default)
    {
        var existing = await GetNvrCamerasAsync(ct).ConfigureAwait(false);
        var id = existing.Select(c => c.Channel).DefaultIfEmpty(0).Max() + 1;
        try
        {
            await SendXmlAsync(HttpMethod.Post, "/ISAPI/ContentMgmt/InputProxy/channels", InputProxyXml(camera, null), ct).ConfigureAwait(false);
        }
        catch (DeviceException ex) when (ex.HttpStatus == 400)
        {
            // Some firmware wants the channel id in the body.
            await SendXmlAsync(HttpMethod.Post, "/ISAPI/ContentMgmt/InputProxy/channels", InputProxyXml(camera, id), ct).ConfigureAwait(false);
        }
    }

    internal static XElement InputProxyXml(NvrCameraSpec c, int? id) =>
        new(Hik + "InputProxyChannel", new XAttribute("version", "2.0"),
            id is null ? null : new XElement(Hik + "id", id),
            string.IsNullOrWhiteSpace(c.Name) ? null : new XElement(Hik + "name", c.Name),
            new XElement(Hik + "sourceInputPortDescriptor",
                new XElement(Hik + "proxyProtocol", c.Protocol switch { NvrCameraProtocol.Hikvision => "HIKVISION", NvrCameraProtocol.Dahua => "DAHUA", _ => "ONVIF" }),
                new XElement(Hik + "addressingFormatType", "ipaddress"),
                new XElement(Hik + "ipAddress", c.Address),
                new XElement(Hik + "managePortNo", c.Port),
                new XElement(Hik + "srcInputPort", 1),
                new XElement(Hik + "userName", c.UserName),
                new XElement(Hik + "password", c.Password),
                new XElement(Hik + "streamType", "auto")));

    public Task RemoveNvrCameraAsync(NvrCamera camera, CancellationToken ct = default) =>
        SendXmlAsync(HttpMethod.Delete, $"/ISAPI/ContentMgmt/InputProxy/channels/{camera.Channel}", null, ct);

    // ---- Users ---------------------------------------------------------------------------

    public async Task<IReadOnlyList<CameraUser>> GetUsersAsync(CancellationToken ct = default) =>
        ReadUsers(Parse(await _http.GetStringAsync("/ISAPI/Security/users", ct).ConfigureAwait(false)));

    internal static IReadOnlyList<CameraUser> ReadUsers(XDocument doc) =>
        All(doc, "User").Select(u => new CameraUser(
            Value(u, "id") ?? "", Value(u, "userName") ?? "",
            (Value(u, "userLevel") ?? "").ToLowerInvariant() switch
            {
                "administrator" => CameraUserLevel.Administrator,
                "operator" => CameraUserLevel.Operator,
                _ => CameraUserLevel.User,
            })).Where(u => u.Id.Length > 0).ToList();

    private static string LevelName(CameraUserLevel level) => level switch
    {
        CameraUserLevel.Administrator => "Administrator",
        CameraUserLevel.Operator => "Operator",
        _ => "Viewer",
    };

    public async Task AddUserAsync(string name, string password, CameraUserLevel level, CancellationToken ct = default)
    {
        if (level == CameraUserLevel.Administrator)
            throw new NotSupportedException("Hikvision devices have one administrator (admin). Add the user as Operator or Viewer.");
        var users = await GetUsersAsync(ct).ConfigureAwait(false);
        if (users.Any(u => string.Equals(u.Name, name, StringComparison.OrdinalIgnoreCase)))
            throw new DeviceException($"A user called {name} already exists.");
        var id = users.Select(u => int.TryParse(u.Id, out var n) ? n : 0).DefaultIfEmpty(0).Max() + 1;
        await SendUserAsync(HttpMethod.Post, "/ISAPI/Security/users",
            UserXml(id.ToString(), name, password, LevelName(level)), ct).ConfigureAwait(false);
    }

    public Task SetUserPasswordAsync(CameraUser user, string newPassword, CancellationToken ct = default) =>
        SendUserAsync(HttpMethod.Put, $"/ISAPI/Security/users/{user.Id}", UserXml(user.Id, user.Name, newPassword, LevelName(user.Level)), ct);

    public Task DeleteUserAsync(CameraUser user, CancellationToken ct = default)
    {
        if (user.Level == CameraUserLevel.Administrator || user.Id == "1")
            throw new NotSupportedException("The admin user can't be deleted.");
        return SendXmlAsync(HttpMethod.Delete, $"/ISAPI/Security/users/{user.Id}", null, ct);
    }

    internal XElement UserXml(string id, string name, string password, string level) =>
        new(Hik + "User", new XAttribute("version", "2.0"),
            new XElement(Hik + "id", id), new XElement(Hik + "userName", name), new XElement(Hik + "password", password),
            new XElement(Hik + "userLevel", level),
            // Newer firmware wants the logged-in admin's password to confirm user changes.
            new XElement(Hik + "loginPassword", Endpoint.Password));

    /// <summary>Sends a user change; older firmware rejects the loginPassword field, so retry once without it.</summary>
    private async Task SendUserAsync(HttpMethod method, string path, XElement body, CancellationToken ct)
    {
        try
        {
            await SendXmlAsync(method, path, body, ct).ConfigureAwait(false);
        }
        catch (DeviceException ex) when (!ex.IsAuthFailure && body.Elements().Any(e => e.Name.LocalName == "loginPassword"))
        {
            body.Elements().Where(e => e.Name.LocalName == "loginPassword").Remove();
            await SendXmlAsync(method, path, body, ct).ConfigureAwait(false);
        }
    }

    // ---- Helpers -------------------------------------------------------------------------

    private async Task SendXmlAsync(HttpMethod method, string path, XElement? body, CancellationToken ct)
    {
        var request = new HttpRequestMessage(method, path);
        if (body is not null)
            request.Content = new StringContent(Serialize(new XDocument(new XDeclaration("1.0", "UTF-8", null), body)), Encoding.UTF8, "application/xml");
        var response = await _http.SendStringAsync(request, ct).ConfigureAwait(false);
        if (response.Length > 0) EnsureOk(response);
    }

    private async Task PutXmlAsync(string path, XDocument doc, CancellationToken ct)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, path)
        {
            Content = new StringContent(Serialize(doc), Encoding.UTF8, "application/xml"),
        };
        var response = await _http.SendStringAsync(request, ct).ConfigureAwait(false);
        EnsureOk(response);
        NeedsReboot = RebootRequired(response);
    }

    /// <summary>GET that returns null when the endpoint doesn't exist on this model.</summary>
    private async Task<XDocument?> TryGetAsync(string path, CancellationToken ct)
    {
        try
        {
            return Parse(await _http.GetStringAsync(path, ct).ConfigureAwait(false));
        }
        catch (DeviceException ex) when (!ex.IsAuthFailure)
        {
            return null;
        }
    }

    public void Dispose() => _http.Dispose();
}
