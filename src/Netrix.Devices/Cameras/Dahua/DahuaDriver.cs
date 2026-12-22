using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using Netrix.Core.Brands;
using Netrix.Core.Models;
using Netrix.Devices.Http;

namespace Netrix.Devices.Cameras.Dahua;

/// <summary>
/// Dahua and its OEMs (CP Plus, and others on the same firmware) over the Dahua HTTP CGI API.
/// Channel numbers are 1-based in URLs and 0-based in config tables.
/// </summary>
public sealed partial class DahuaDriver : ICameraDriver
{
    private readonly DeviceHttp _http;
    private DeviceKind _kind = DeviceKind.Unknown;
    private string _interface = "eth0";

    public DahuaDriver(DeviceEndpoint endpoint, HttpMessageHandler? handler = null)
    {
        Endpoint = endpoint;
        _http = new DeviceHttp(endpoint, handler);
    }

    public BrandFamily Family => BrandFamily.Dahua;
    public string Protocol => "Dahua HTTP API";
    public DeviceEndpoint Endpoint { get; }
    public bool NeedsReboot => false;

    public string? FirmwareNote =>
        "Dahua / CP Plus upgrade over HTTP isn't proven on hardware yet. If it fails, upgrade from the device's web page or ConfigTool.";

    public CameraFeatures Features =>
        CameraFeatures.LiveView | CameraFeatures.Snapshot | CameraFeatures.TimeRead | CameraFeatures.TimeSet |
        CameraFeatures.NetworkRead | CameraFeatures.NetworkSet | CameraFeatures.StreamRead | CameraFeatures.StreamSet |
        CameraFeatures.Storage | CameraFeatures.ConfigBackup | CameraFeatures.FirmwareUpgrade | CameraFeatures.Reboot |
        CameraFeatures.Ptz | CameraFeatures.Image | CameraFeatures.Users |
        (_kind is DeviceKind.Nvr or DeviceKind.Dvr ? CameraFeatures.NvrCameras : CameraFeatures.None);

    // ---- Identity ------------------------------------------------------------------------

    public async Task<CameraInfo> GetInfoAsync(CancellationToken ct = default)
    {
        var system = await GetTextAsync("/cgi-bin/magicBox.cgi?action=getSystemInfo", ct).ConfigureAwait(false);
        var type = await TryTextAsync("/cgi-bin/magicBox.cgi?action=getDeviceType", ct).ConfigureAwait(false);
        var cls = await TryTextAsync("/cgi-bin/magicBox.cgi?action=getDeviceClass", ct).ConfigureAwait(false);
        var version = await TryTextAsync("/cgi-bin/magicBox.cgi?action=getSoftwareVersion", ct).ConfigureAwait(false);
        var name = await TryTextAsync("/cgi-bin/magicBox.cgi?action=getMachineName", ct).ConfigureAwait(false);
        var vendor = await TryTextAsync("/cgi-bin/magicBox.cgi?action=getVendor", ct).ConfigureAwait(false);
        var network = await TryTextAsync("/cgi-bin/configManager.cgi?action=getConfig&name=Network", ct).ConfigureAwait(false);

        if (network?.Get("Network.DefaultInterface") is { } iface) _interface = iface;
        var model = type?.Get("type") ?? system.Get("deviceType");
        _kind = KindFrom(cls?.Get("class"), model);

        var (fw, fwDate) = SplitVersion(version?.Get("version"));
        var manufacturer = vendor?.Get("vendor") is { } v && !v.Equals("General", StringComparison.OrdinalIgnoreCase) ? v : null;
        if (manufacturer is null && model?.StartsWith("CP-", StringComparison.OrdinalIgnoreCase) == true) manufacturer = "CP Plus";

        return new CameraInfo(
            BrandFamily.Dahua, Protocol, _kind, name?.Get("name"), manufacturer ?? "Dahua", model,
            system.Get("serialNumber"), Netrix.Core.Networking.MacAddressFormat.Normalize(network?.Get($"Network.{_interface}.PhysicalAddress")),
            fw, fwDate, system.Get("hardwareVersion"));
    }

    internal static DeviceKind KindFrom(string? deviceClass, string? model)
    {
        var c = (deviceClass ?? "").ToUpperInvariant();
        var m = (model ?? "").ToUpperInvariant();
        if (c.Contains("NVR") || m.Contains("NVR") || m.Contains("-UNR-")) return DeviceKind.Nvr;
        if (c.Contains("DVR") || c.Contains("XVR") || c.Contains("HCVR") || m.Contains("XVR") || m.Contains("DVR") || m.Contains("-UVR-"))
            return DeviceKind.Dvr;
        return DeviceKind.IpCamera;
    }

    /// <summary>"2.800.0000000.25.R,build:2021-08-10" → ("2.800.0000000.25.R", "2021-08-10").</summary>
    internal static (string? Version, string? Date) SplitVersion(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return (null, null);
        var parts = text.Split(",build:", 2, StringSplitOptions.TrimEntries);
        return (parts[0], parts.Length > 1 ? parts[1] : null);
    }

    // ---- Channels / live / snapshot ------------------------------------------------------

    public async Task<IReadOnlyList<VideoChannel>> GetChannelsAsync(CancellationToken ct = default)
    {
        if (_kind == DeviceKind.Unknown) await GetInfoAsync(ct).ConfigureAwait(false);
        var rtsp = await TryTextAsync("/cgi-bin/configManager.cgi?action=getConfig&name=RTSP", ct).ConfigureAwait(false);
        var rtspPort = rtsp?.Int("RTSP.Port") ?? Endpoint.RtspPort;

        var titles = await TryTextAsync("/cgi-bin/configManager.cgi?action=getConfig&name=ChannelTitle", ct).ConfigureAwait(false);
        var indexes = titles?.Indexes("ChannelTitle") ?? [];
        if (indexes.Count == 0) indexes = [0];

        Dictionary<int, bool> online = [];
        Dictionary<int, string> addresses = [];
        if (_kind is DeviceKind.Nvr or DeviceKind.Dvr)
        {
            var state = await TryTextAsync("/cgi-bin/LogicDeviceManager.cgi?action=getCameraState&uniqueChannels[0]=-1", ct).ConfigureAwait(false);
            if (state is not null)
            {
                foreach (var i in state.Indexes("states"))
                {
                    if (state.Int($"states[{i}].channel") is { } ch && state.Get($"states[{i}].connectionState") is { } cs)
                        online[ch] = cs.Equals("Connected", StringComparison.OrdinalIgnoreCase);
                }
            }
            var all = await TryTextAsync("/cgi-bin/LogicDeviceManager.cgi?action=getCameraAll", ct).ConfigureAwait(false);
            if (all is not null)
            {
                foreach (var i in all.Indexes("camera"))
                {
                    if (all.Int($"camera[{i}].Channel") is { } ch && all.Get($"camera[{i}].DeviceInfo.Address") is { } ip && ip != "0.0.0.0")
                        addresses[ch] = ip;
                }
            }
        }

        return indexes.Select(i =>
        {
            var number = i + 1;
            var name = titles?.Get($"ChannelTitle[{i}].Name") ?? $"Channel {number}";
            bool? isOnline = online.TryGetValue(i, out var o) ? o : _kind == DeviceKind.IpCamera ? true : null;
            return new VideoChannel(number, name, isOnline, addresses.GetValueOrDefault(i),
                StreamUri(number, true, rtspPort), StreamUri(number, false, rtspPort),
                addresses.ContainsKey(i) ? "IP" : _kind == DeviceKind.Dvr ? "Analog / HD" : null);
        }).ToList();
    }

    internal Uri StreamUri(int channel, bool main, int rtspPort) =>
        new UriBuilder("rtsp", Endpoint.Host, rtspPort, "/cam/realmonitor") { Query = $"channel={channel}&subtype={(main ? 0 : 1)}" }.Uri;

    public Task<byte[]> GetSnapshotAsync(int channel, CancellationToken ct = default) =>
        _http.GetBytesAsync($"/cgi-bin/snapshot.cgi?channel={channel}", ct, TimeSpan.FromSeconds(20));

    // ---- Time ----------------------------------------------------------------------------

    public async Task<DateTime?> GetTimeAsync(CancellationToken ct = default)
    {
        var t = await GetTextAsync("/cgi-bin/global.cgi?action=getCurrentTime", ct).ConfigureAwait(false);
        return ParseTime(t.Get("result"));
    }

    internal static DateTime? ParseTime(string? text) =>
        text is not null && DateTime.TryParseExact(text, ["yyyy-M-d H:m:s", "yyyy-MM-dd HH:mm:ss"], CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var t) ? t : null;

    public async Task SetTimeAsync(DateTime localTime, CancellationToken ct = default)
    {
        var text = Uri.EscapeDataString(localTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
        await SetAsync($"/cgi-bin/global.cgi?action=setCurrentTime&time={text}", ct).ConfigureAwait(false);
    }

    // ---- Network -------------------------------------------------------------------------

    public async Task<NetworkSettings> GetNetworkAsync(CancellationToken ct = default)
    {
        var n = await GetTextAsync("/cgi-bin/configManager.cgi?action=getConfig&name=Network", ct).ConfigureAwait(false);
        if (n.Get("Network.DefaultInterface") is { } iface) _interface = iface;
        var p = $"Network.{_interface}.";
        return new NetworkSettings(
            n.Bool(p + "DhcpEnable") ?? false, n.Get(p + "IPAddress"), n.Get(p + "SubnetMask"), n.Get(p + "DefaultGateway"),
            n.Get(p + "DnsServers[0]"), n.Get(p + "DnsServers[1]"));
    }

    public async Task SetNetworkAsync(NetworkSettings s, CancellationToken ct = default)
    {
        await GetNetworkAsync(ct).ConfigureAwait(false); // learn the interface name
        await SetAsync(BuildNetworkQuery(_interface, s), ct).ConfigureAwait(false);
    }

    internal static string BuildNetworkQuery(string iface, NetworkSettings s)
    {
        var p = $"Network.{iface}.";
        var q = new List<string> { $"{p}DhcpEnable={(s.Dhcp ? "true" : "false")}" };
        if (!s.Dhcp)
        {
            q.Add($"{p}IPAddress={s.IpAddress}");
            q.Add($"{p}SubnetMask={s.SubnetMask}");
            q.Add($"{p}DefaultGateway={s.Gateway ?? "0.0.0.0"}");
            if (!string.IsNullOrWhiteSpace(s.Dns1)) q.Add($"{p}DnsServers[0]={s.Dns1}");
            if (!string.IsNullOrWhiteSpace(s.Dns2)) q.Add($"{p}DnsServers[1]={s.Dns2}");
        }
        return "/cgi-bin/configManager.cgi?action=setConfig&" + string.Join("&", q.Select(Escape));
    }

    // ---- Streams -------------------------------------------------------------------------

    public async Task<IReadOnlyList<StreamSettings>> GetStreamsAsync(int channel, CancellationToken ct = default)
    {
        var encode = await GetTextAsync("/cgi-bin/configManager.cgi?action=getConfig&name=Encode", ct).ConfigureAwait(false);
        var caps = await TryTextAsync($"/cgi-bin/encode.cgi?action=getConfigCaps&channel={channel}", ct).ConfigureAwait(false);
        return [ReadStream(encode, caps, channel, true), ReadStream(encode, caps, channel, false)];
    }

    internal static StreamSettings ReadStream(DahuaText encode, DahuaText? caps, int channel, bool main)
    {
        var p = $"Encode[{channel - 1}].{(main ? "MainFormat" : "ExtraFormat")}[0].Video.";
        var mode = encode.Get(p + "BitRateControl")?.ToUpperInvariant() switch
        {
            "CBR" => BitrateMode.Constant,
            "VBR" => BitrateMode.Variable,
            _ => BitrateMode.Unknown,
        };

        IReadOnlyList<string> codecs = [];
        IReadOnlyList<(int, int)> resolutions = [];
        if (caps is not null)
        {
            var c = caps.Keys.FirstOrDefault(k => k.Contains(main ? "MainFormat" : "ExtraFormat", StringComparison.OrdinalIgnoreCase)
                                                  && k.EndsWith("CompressionTypes", StringComparison.OrdinalIgnoreCase));
            if (c is not null) codecs = caps[c]!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var r = caps.Keys.FirstOrDefault(k => k.Contains(main ? "MainFormat" : "ExtraFormat", StringComparison.OrdinalIgnoreCase)
                                                  && k.EndsWith("ResolutionTypes", StringComparison.OrdinalIgnoreCase));
            if (r is not null)
            {
                resolutions = ResolutionRegex().Matches(caps[r]!)
                    .Select(m => (int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture)))
                    .Distinct().ToList();
            }
        }

        return new StreamSettings(channel, main, encode.Get(p + "Compression"), encode.Int(p + "Width"), encode.Int(p + "Height"),
            encode.Int(p + "FPS"), mode, encode.Int(p + "BitRate"), encode.Int(p + "GOP"), codecs, resolutions);
    }

    public Task SetStreamAsync(StreamSettings s, CancellationToken ct = default) => SetAsync(BuildStreamQuery(s), ct);

    internal static string BuildStreamQuery(StreamSettings s)
    {
        var p = $"Encode[{s.Channel - 1}].{(s.IsMain ? "MainFormat" : "ExtraFormat")}[0].Video.";
        var q = new List<string>();
        if (s.Codec is not null) q.Add($"{p}Compression={s.Codec}");
        if (s.Width is { } w && s.Height is { } h) { q.Add($"{p}Width={w}"); q.Add($"{p}Height={h}"); }
        if (s.FrameRate is { } fps) q.Add($"{p}FPS={fps}");
        if (s.BitrateMode != BitrateMode.Unknown) q.Add($"{p}BitRateControl={(s.BitrateMode == BitrateMode.Constant ? "CBR" : "VBR")}");
        if (s.BitrateKbps is { } kbps) q.Add($"{p}BitRate={kbps}");
        if (s.Gop is { } gop) q.Add($"{p}GOP={gop}");
        return "/cgi-bin/configManager.cgi?action=setConfig&" + string.Join("&", q.Select(Escape));
    }

    // ---- Storage -------------------------------------------------------------------------

    public async Task<IReadOnlyList<StorageDisk>> GetStorageAsync(CancellationToken ct = default)
    {
        var info = await TryTextAsync("/cgi-bin/storageDevice.cgi?action=getDeviceAllInfo", ct).ConfigureAwait(false);
        return info is null ? [] : ReadStorage(info);
    }

    internal static IReadOnlyList<StorageDisk> ReadStorage(DahuaText t) =>
        t.Indexes("info").Select(i =>
        {
            var p = $"list.info[{i}].";
            long total = 0, used = 0;
            var error = false;
            foreach (var d in t.Indexes($"info[{i}].Detail"))
            {
                total += t.Long($"{p}Detail[{d}].TotalBytes") ?? 0;
                used += t.Long($"{p}Detail[{d}].UsedBytes") ?? 0;
                error |= t.Bool($"{p}Detail[{d}].IsError") ?? false;
            }
            var state = t.Get(p + "State") ?? "Unknown";
            var healthy = !error && state.Equals("Success", StringComparison.OrdinalIgnoreCase);
            return new StorageDisk(i.ToString(CultureInfo.InvariantCulture), t.Get(p + "Name") ?? $"Disk {i + 1}",
                healthy ? "Normal" : error ? "Error — check or replace the disk" : state, healthy,
                total == 0 ? null : total / 1048576, total == 0 ? null : (total - used) / 1048576, null);
        }).ToList();

    // ---- Maintenance ---------------------------------------------------------------------

    public async Task<byte[]> BackupConfigAsync(CancellationToken ct = default)
    {
        try
        {
            var file = await _http.GetBytesAsync("/cgi-bin/Config.backup?action=All", ct, TimeSpan.FromMinutes(3)).ConfigureAwait(false);
            if (file.Length > 0) return file;
        }
        catch (DeviceException ex) when (!ex.IsAuthFailure)
        {
            // Older firmware: fall back to a text dump of the important tables below.
        }

        var sb = new StringBuilder("# Netrix text backup of Dahua configuration (restore by hand if needed)\n");
        foreach (var name in new[] { "General", "Network", "Encode", "ChannelTitle", "NTP", "Locales", "RTSP", "VideoInOptions", "RemoteDevice" })
        {
            var body = await TryRawAsync($"/cgi-bin/configManager.cgi?action=getConfig&name={name}", ct).ConfigureAwait(false);
            if (body is not null) sb.Append("\n# ").Append(name).Append('\n').Append(body.Trim()).Append('\n');
        }
        return Encoding.UTF8.GetBytes(sb.ToString());
    }

    public async Task UpgradeFirmwareAsync(Stream firmware, long length, IProgress<UpgradeProgress> progress, CancellationToken ct = default)
    {
        var start = firmware.CanSeek ? firmware.Position : 0;
        long sent = 0;
        var counted = new SentCounter(progress, bytes => sent = bytes);
        progress.Report(new UpgradeProgress(UpgradeStage.Uploading, 0, "Uploading firmware…"));

        // Older firmware takes the raw file; newer firmware (and many CP Plus NVRs) want a form upload, as the web
        // page sends it. The second format is tried only when the device itself refused the first: after a lost
        // connection it may already be installing, and sending the file again could ruin the flash.
        string? refusal = null;
        try
        {
            var reply = await _http.SendStringAsync(UploadRequest(firmware, length, counted, form: false), ct, TimeSpan.FromMinutes(20)).ConfigureAwait(false);
            if (IsErrorReply(reply)) refusal = DeviceHttp.Trim(reply);
        }
        catch (DeviceException ex) when (ex.HttpStatus is 400 or 405 or 411 or 415 or 501)
        {
            refusal = ex.Message;
        }
        catch (DeviceException ex) when (ex.HttpStatus is null && !ex.IsAuthFailure)
        {
            throw LostDuringUpload(ex, sent, length);
        }

        if (refusal is not null)
        {
            if (!firmware.CanSeek) throw new DeviceException($"The device rejected the firmware: {refusal}");
            firmware.Position = start;
            sent = 0;
            progress.Report(new UpgradeProgress(UpgradeStage.Uploading, 0, "Trying the web page's upload format…"));
            try
            {
                var reply = await _http.SendStringAsync(UploadRequest(firmware, length, counted, form: true), ct, TimeSpan.FromMinutes(20)).ConfigureAwait(false);
                if (IsErrorReply(reply)) throw new DeviceException(DeviceHttp.Trim(reply), httpStatus: 200);
            }
            catch (DeviceException ex) when (ex.HttpStatus is null && !ex.IsAuthFailure)
            {
                throw LostDuringUpload(ex, sent, length);
            }
            catch (DeviceException ex) when (!ex.IsAuthFailure)
            {
                throw new DeviceException($"The device didn't take the firmware. First try: {refusal} Second try: {ex.Message} " +
                                          "Upgrade from the device's web page (Maintenance → Upgrade) or with ConfigTool.", ex);
            }
        }

        for (var i = 0; i < 300; i++)
        {
            var state = await TryTextAsync("/cgi-bin/upgrader.cgi?action=getState", ct).ConfigureAwait(false);
            var s = state?.Get("state");
            var pct = state?.Int("progress") ?? 0;
            if (s is null) break; // rebooting already
            if (s.Equals("Succeeded", StringComparison.OrdinalIgnoreCase)) break;
            if (s is "Failed" or "Invalid" or "DownloadFailed" or "NotEnoughMemory")
                throw new DeviceException(s == "Invalid"
                    ? "The device says this firmware file isn't for this model."
                    : $"The upgrade failed on the device ({s}). The old firmware is still running.");
            progress.Report(new UpgradeProgress(UpgradeStage.Installing, pct, $"Installing… {pct}%"));
            await Task.Delay(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
        }

        progress.Report(new UpgradeProgress(UpgradeStage.Rebooting, 100, "The device restarts by itself. It's back in 2–5 minutes."));
        progress.Report(new UpgradeProgress(UpgradeStage.Done, 100, "Firmware sent. Reconnect after the device restarts and check the version."));
    }

    private static bool IsErrorReply(string reply) => !DahuaText.IsOk(reply) && reply.Contains("Error", StringComparison.OrdinalIgnoreCase);

    private static DeviceException LostDuringUpload(DeviceException ex, long sent, long length) => new(
        sent >= length
            ? "The connection dropped after the whole file was sent, so the device may be installing it now. Don't turn it off or send the file again: " +
              "wait 10 minutes, connect again and check the firmware version."
            : $"The upload was cut off after {sent / 1048576.0:0.0} of {length / 1048576.0:0.0} MB: {ex.Message} Check the cable, make sure the device answers, then try again.", ex);

    /// <summary>Passes progress on and remembers how much of the file went out.</summary>
    private sealed class SentCounter(IProgress<UpgradeProgress> inner, Action<long> onSent) : IProgress<UpgradeProgress>
    {
        public void Report(UpgradeProgress value) => inner.Report(value);
        public void Sent(long bytes) => onSent(bytes);
    }

    private static HttpRequestMessage UploadRequest(Stream firmware, long length, SentCounter progress, bool form)
    {
        var body = new ProgressStream(firmware, length, (done, total) =>
        {
            progress.Sent(done);
            progress.Report(new UpgradeProgress(UpgradeStage.Uploading, total == 0 ? 0 : (int)(done * 100 / total), $"Uploading {done / 1048576.0:0.0} / {total / 1048576.0:0.0} MB"));
        });
        var file = new StreamContent(body, 64 * 1024);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        file.Headers.ContentLength = length;
        HttpContent content = file;
        if (form)
        {
            var multipart = new MultipartFormDataContent();
            multipart.Add(file, "file", "update.bin");
            content = multipart;
        }
        var request = new HttpRequestMessage(HttpMethod.Post, "/cgi-bin/upgrader.cgi?action=uploadFirmware") { Content = content };
        // Lets the device answer the login challenge before the whole file is sent.
        request.Headers.ExpectContinue = true;
        return request;
    }

    /// <summary>mediaFileFind: create a finder, search the channel's time span, read one result, close it.</summary>
    public async Task<bool?> HasRecordingAsync(int channel, DateTime from, DateTime to, CancellationToken ct = default)
    {
        var created = await TryTextAsync("/cgi-bin/mediaFileFind.cgi?action=factory.create", ct).ConfigureAwait(false);
        if (created?.Get("result") is not { Length: > 0 } finder) return null;
        try
        {
            var start = Uri.EscapeDataString(from.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));
            var end = Uri.EscapeDataString(to.ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture));
            var started = await TryRawAsync($"/cgi-bin/mediaFileFind.cgi?action=findFile&object={finder}&condition.Channel={channel}&condition.StartTime={start}&condition.EndTime={end}", ct).ConfigureAwait(false);
            // The finder exists, so the device can search: an error here means nothing matched.
            if (started is null || !started.Trim().Equals("OK", StringComparison.OrdinalIgnoreCase)) return false;
            var next = await TryTextAsync($"/cgi-bin/mediaFileFind.cgi?action=findNextFile&object={finder}&count=1", ct).ConfigureAwait(false);
            return next?.Int("found") is { } found ? found > 0 : null;
        }
        finally
        {
            await TryRawAsync($"/cgi-bin/mediaFileFind.cgi?action=close&object={finder}", ct).ConfigureAwait(false);
            await TryRawAsync($"/cgi-bin/mediaFileFind.cgi?action=destroy&object={finder}", ct).ConfigureAwait(false);
        }
    }

    public Task RebootAsync(CancellationToken ct = default) => SetAsync("/cgi-bin/magicBox.cgi?action=reboot", ct);

    // ---- PTZ -----------------------------------------------------------------------------

    private string? _ptzCode;

    /// <summary>Dahua PTZ command for a direction, and its speed 1-8.</summary>
    internal static (string Code, int Speed) PtzCode(double pan, double tilt, double zoom)
    {
        const double dead = 0.15;
        if (Math.Abs(zoom) > dead && Math.Abs(pan) <= dead && Math.Abs(tilt) <= dead)
            return (zoom > 0 ? "ZoomTele" : "ZoomWide", Math.Clamp((int)Math.Round(Math.Abs(zoom) * 8), 1, 8));
        var h = pan > dead ? "Right" : pan < -dead ? "Left" : "";
        var v = tilt > dead ? "Up" : tilt < -dead ? "Down" : "";
        var code = (h, v) switch
        {
            ("", "") => "",
            ("", _) => v,
            (_, "") => h,
            _ => h + v, // LeftUp, RightDown, ...
        };
        return (code, Math.Clamp((int)Math.Round(Math.Max(Math.Abs(pan), Math.Abs(tilt)) * 8), 1, 8));
    }

    public async Task PtzMoveAsync(int channel, double pan, double tilt, double zoom, CancellationToken ct = default)
    {
        var (code, speed) = PtzCode(pan, tilt, zoom);
        if (code.Length == 0)
        {
            await PtzStopAsync(channel, ct).ConfigureAwait(false);
            return;
        }
        // Diagonals take vertical speed in arg1 and horizontal in arg2; the rest use arg2.
        var arg1 = code.Length > 5 && code is not ("ZoomTele" or "ZoomWide") ? speed : 0;
        await SetAsync($"/cgi-bin/ptz.cgi?action=start&channel={channel}&code={code}&arg1={arg1}&arg2={speed}&arg3=0", ct).ConfigureAwait(false);
        _ptzCode = code;
    }

    public async Task PtzStopAsync(int channel, CancellationToken ct = default)
    {
        var code = _ptzCode ?? "Up";
        _ptzCode = null;
        await SetAsync($"/cgi-bin/ptz.cgi?action=stop&channel={channel}&code={code}&arg1=0&arg2=0&arg3=0", ct).ConfigureAwait(false);
    }

    public Task PtzGotoPresetAsync(int channel, int preset, CancellationToken ct = default) =>
        SetAsync($"/cgi-bin/ptz.cgi?action=start&channel={channel}&code=GotoPreset&arg1=0&arg2={preset}&arg3=0", ct);

    // ---- Image ---------------------------------------------------------------------------

    public async Task<ImageSettings> GetImageAsync(int channel, CancellationToken ct = default)
    {
        var color = await TryTextAsync("/cgi-bin/configManager.cgi?action=getConfig&name=VideoColor", ct).ConfigureAwait(false)
                    ?? throw new NotSupportedException("This device doesn't offer colour settings over the HTTP API.");
        var sharp = await TryTextAsync("/cgi-bin/configManager.cgi?action=getConfig&name=VideoInSharpness", ct).ConfigureAwait(false);
        return ReadImage(channel, color, sharp);
    }

    internal static ImageSettings ReadImage(int channel, DahuaText color, DahuaText? sharp)
    {
        var c = channel - 1;
        return new ImageSettings(channel,
            color.Int($"VideoColor[{c}][0].Brightness"), color.Int($"VideoColor[{c}][0].Contrast"), color.Int($"VideoColor[{c}][0].Saturation"),
            sharp?.Int($"VideoInSharpness[{c}][0].Sharpness"));
    }

    public async Task SetImageAsync(ImageSettings s, CancellationToken ct = default)
    {
        var color = await TryTextAsync("/cgi-bin/configManager.cgi?action=getConfig&name=VideoColor", ct).ConfigureAwait(false)
                    ?? throw new NotSupportedException("No colour settings on this device.");
        var sharp = s.Sharpness is null ? null
            : await TryTextAsync("/cgi-bin/configManager.cgi?action=getConfig&name=VideoInSharpness", ct).ConfigureAwait(false);
        await SetAsync("/cgi-bin/configManager.cgi?action=setConfig&" + BuildImageQuery(s, color, sharp), ct).ConfigureAwait(false);
    }

    /// <summary>Sets every colour profile the channel has (day / night / normal) so the change holds round the clock.</summary>
    internal static string BuildImageQuery(ImageSettings s, DahuaText color, DahuaText? sharp)
    {
        var c = s.Channel - 1;
        var parts = new List<string>();
        for (var p = 0; p < 3; p++)
        {
            if (color.Get($"VideoColor[{c}][{p}].Brightness") is null) continue;
            if (s.Brightness is { } b) parts.Add($"VideoColor[{c}][{p}].Brightness={b}");
            if (s.Contrast is { } ct) parts.Add($"VideoColor[{c}][{p}].Contrast={ct}");
            if (s.Saturation is { } sa) parts.Add($"VideoColor[{c}][{p}].Saturation={sa}");
        }
        if (s.Sharpness is { } sh && sharp?.Get($"VideoInSharpness[{c}][0].Sharpness") is not null)
            parts.Add($"VideoInSharpness[{c}][0].Sharpness={sh}");
        if (parts.Count == 0) throw new NotSupportedException($"Channel {s.Channel} has no colour settings.");
        return string.Join('&', parts);
    }

    // ---- NVR channels (LogicDeviceManager) -------------------------------------------------
    // Not yet proven on CP Plus hardware: the add / delete calls follow the Dahua HTTP API's
    // LogicDeviceManager description. The add call is only ever sent as a JSON body: the older query-string
    // form would put the camera's password in the address, where the NVR and proxies can log it.

    public async Task<IReadOnlyList<NvrCamera>> GetNvrCamerasAsync(CancellationToken ct = default)
    {
        var all = await GetTextAsync("/cgi-bin/LogicDeviceManager.cgi?action=getCameraAll", ct).ConfigureAwait(false);
        var state = await TryTextAsync("/cgi-bin/LogicDeviceManager.cgi?action=getCameraState&uniqueChannels[0]=-1", ct).ConfigureAwait(false);
        return ReadNvrCameras(all, state);
    }

    internal static IReadOnlyList<NvrCamera> ReadNvrCameras(DahuaText all, DahuaText? state)
    {
        var online = new Dictionary<int, bool>();
        if (state is not null)
            foreach (var i in state.Indexes("states"))
                if (state.Int($"states[{i}].channel") is { } ch)
                    online[ch] = string.Equals(state.Get($"states[{i}].connectionState"), "Connected", StringComparison.OrdinalIgnoreCase);

        var list = new List<NvrCamera>();
        foreach (var i in all.Indexes("camera"))
        {
            var p = $"camera[{i}]";
            var address = all.Get($"{p}.DeviceInfo.Address");
            if (string.IsNullOrWhiteSpace(address)) continue;
            var channel = all.Int($"{p}.Channel", $"{p}.UniqueChannel") ?? i;
            list.Add(new NvrCamera(channel + 1, all.Get($"{p}.DeviceInfo.Name", $"{p}.Name"), address, all.Int($"{p}.DeviceInfo.Port"),
                all.Get($"{p}.DeviceInfo.ProtocolType"), all.Get($"{p}.DeviceInfo.UserName"), online.TryGetValue(channel, out var o) ? o : null));
        }
        return list.OrderBy(c => c.Channel).ToList();
    }

    public async Task AddNvrCameraAsync(NvrCameraSpec camera, CancellationToken ct = default)
    {
        var used = (await GetNvrCamerasAsync(ct).ConfigureAwait(false)).Select(c => c.Channel - 1).ToHashSet();
        var channel = Enumerable.Range(0, 256).First(c => !used.Contains(c));
        var protocol = camera.Protocol switch { NvrCameraProtocol.Dahua => "Dahua", NvrCameraProtocol.Hikvision => "Hikvision", _ => "Onvif" };
        var json = new System.Text.Json.Nodes.JsonObject
        {
            ["group"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject
            {
                ["uniqueChannel"] = channel,
                ["DeviceInfo"] = new System.Text.Json.Nodes.JsonObject
                {
                    ["Address"] = camera.Address, ["Port"] = camera.Port, ["UserName"] = camera.UserName, ["Password"] = camera.Password,
                    ["ProtocolType"] = protocol, ["VideoInputChannels"] = 1, ["Name"] = camera.Name ?? camera.Address,
                },
            }),
        };
        var request = new HttpRequestMessage(HttpMethod.Post, "/cgi-bin/LogicDeviceManager.cgi?action=addCameras")
        {
            Content = new StringContent(json.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        var reply = await _http.SendStringAsync(request, ct).ConfigureAwait(false);
        if (!DahuaText.IsOk(reply))
            throw new DeviceException($"The NVR didn't accept the camera: {DeviceHttp.Trim(reply)}. Add it from the NVR's web page (Camera → Registration) for now.");
    }

    public async Task RemoveNvrCameraAsync(NvrCamera camera, CancellationToken ct = default)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/cgi-bin/LogicDeviceManager.cgi?action=deleteCameras")
        {
            Content = new StringContent($"{{\"channels\":[{camera.Channel - 1}]}}", Encoding.UTF8, "application/json"),
        };
        string reply;
        try { reply = await _http.SendStringAsync(request, ct).ConfigureAwait(false); }
        catch (DeviceException ex) when (ex.HttpStatus is not null) { reply = "Error " + ex.Message; }
        if (DahuaText.IsOk(reply)) return;
        var second = await _http.GetStringAsync($"/cgi-bin/LogicDeviceManager.cgi?action=deleteCameras&channels[0]={camera.Channel - 1}", ct).ConfigureAwait(false);
        if (!DahuaText.IsOk(second))
            throw new DeviceException($"The NVR didn't remove channel {camera.Channel}: {DeviceHttp.Trim(second)}");
    }

    // ---- Users ---------------------------------------------------------------------------

    public async Task<IReadOnlyList<CameraUser>> GetUsersAsync(CancellationToken ct = default) =>
        ReadUsers(await GetTextAsync("/cgi-bin/userManager.cgi?action=getUserInfoAll", ct).ConfigureAwait(false));

    internal static IReadOnlyList<CameraUser> ReadUsers(DahuaText t) =>
        t.Indexes("users").Select(i => (Name: t.Get($"users[{i}].Name"), Group: t.Get($"users[{i}].Group")))
            .Where(u => u.Name is not null)
            .Select(u => new CameraUser(u.Name!, u.Name!,
                string.Equals(u.Group, "admin", StringComparison.OrdinalIgnoreCase) ? CameraUserLevel.Administrator : CameraUserLevel.User))
            .ToList();

    public Task AddUserAsync(string name, string password, CameraUserLevel level, CancellationToken ct = default) =>
        SetAsync("/cgi-bin/userManager.cgi?action=addUser&" + string.Join('&', new[]
        {
            $"user.Name={name}", $"user.Password={password}",
            $"user.Group={(level == CameraUserLevel.Administrator ? "admin" : "user")}", "user.Sharable=true", "user.Reserved=false",
        }.Select(Escape)), ct);

    public Task SetUserPasswordAsync(CameraUser user, string newPassword, CancellationToken ct = default)
    {
        // The HTTP API needs the user's current password; Netrix only knows it for the account it logged in with.
        if (!string.Equals(user.Name, Endpoint.Username, StringComparison.Ordinal))
            throw new NotSupportedException($"On Dahua / CP Plus, Netrix can only change the password of the account it logged in with ({Endpoint.Username}). " +
                                            $"Delete {user.Name} and add it again with the new password, or change it on the device's web page.");
        return SetAsync("/cgi-bin/userManager.cgi?action=modifyPassword&" + string.Join('&', new[]
        {
            $"name={user.Name}", $"pwd={newPassword}", $"pwdOld={Endpoint.Password}",
        }.Select(Escape)), ct);
    }

    public Task DeleteUserAsync(CameraUser user, CancellationToken ct = default)
    {
        if (string.Equals(user.Name, "admin", StringComparison.OrdinalIgnoreCase) || string.Equals(user.Name, Endpoint.Username, StringComparison.Ordinal))
            throw new NotSupportedException("The admin account and the account Netrix is logged in with can't be deleted from here.");
        return SetAsync("/cgi-bin/userManager.cgi?action=deleteUser&" + Escape($"name={user.Name}"), ct);
    }

    // ---- Helpers -------------------------------------------------------------------------

    private static string Escape(string pair)
    {
        // Keep key brackets/dots readable for the device; escape only the value.
        var eq = pair.IndexOf('=');
        return pair[..(eq + 1)] + Uri.EscapeDataString(pair[(eq + 1)..]);
    }

    private async Task SetAsync(string path, CancellationToken ct)
    {
        var body = await _http.GetStringAsync(path, ct).ConfigureAwait(false);
        if (!DahuaText.IsOk(body)) throw new DeviceException($"The device refused the change: {DeviceHttp.Trim(body)}");
    }

    private async Task<DahuaText> GetTextAsync(string path, CancellationToken ct)
    {
        var body = await _http.GetStringAsync(path, ct).ConfigureAwait(false);
        var text = DahuaText.Parse(body);
        if (text.Count == 0)
            throw new DeviceException("The device's answer wasn't Dahua API text. It may not be a Dahua/CP Plus device.");
        return text;
    }

    private async Task<DahuaText?> TryTextAsync(string path, CancellationToken ct)
    {
        var raw = await TryRawAsync(path, ct).ConfigureAwait(false);
        if (raw is null) return null;
        var text = DahuaText.Parse(raw);
        return text.Count == 0 ? null : text;
    }

    private async Task<string?> TryRawAsync(string path, CancellationToken ct)
    {
        try
        {
            return await _http.GetStringAsync(path, ct).ConfigureAwait(false);
        }
        catch (DeviceException ex) when (!ex.IsAuthFailure)
        {
            return null;
        }
    }

    [GeneratedRegex(@"(\d{3,4})\s*[x\*]\s*(\d{3,4})")]
    private static partial Regex ResolutionRegex();

    public void Dispose() => _http.Dispose();
}
