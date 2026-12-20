using System.Globalization;
using System.Net;
using System.Text;
using System.Xml.Linq;
using Netrix.Core.Brands;
using Netrix.Core.Models;
using Netrix.Core.Networking;
using Netrix.Devices.Http;
using static Netrix.Devices.Cameras.Onvif.OnvifSoap;

namespace Netrix.Devices.Cameras.Onvif;

/// <summary>
/// Generic ONVIF (Profile S) driver for Tapo and any other brand: identity, live view, snapshot,
/// time, network and encoder settings, reboot. ONVIF has no standard config backup, and firmware
/// upgrade over ONVIF is too inconsistent between brands to offer safely.
/// </summary>
public sealed class OnvifDriver : ICameraDriver
{
    private readonly DeviceHttp _http;
    private readonly string _devicePath;
    private string? _mediaPath;
    private TimeSpan _clockOffset;
    private bool _clockChecked;
    private List<Profile>? _profiles;

    private sealed record Profile(string Token, string Name, string? SourceToken, XElement? Encoder);

    public OnvifDriver(DeviceEndpoint endpoint, HttpMessageHandler? handler = null, string devicePath = "/onvif/device_service")
    {
        Endpoint = endpoint;
        _devicePath = devicePath;
        _http = new DeviceHttp(endpoint, handler);
    }

    public BrandFamily Family => BrandFamily.Onvif;
    public string Protocol => "ONVIF";
    public DeviceEndpoint Endpoint { get; }
    public bool NeedsReboot { get; private set; }
    public string? FirmwareNote => "Firmware upgrade isn't offered over ONVIF. Use the brand's own app or web page.";

    public CameraFeatures Features =>
        CameraFeatures.LiveView | CameraFeatures.Snapshot | CameraFeatures.TimeRead | CameraFeatures.TimeSet |
        CameraFeatures.NetworkRead | CameraFeatures.NetworkSet | CameraFeatures.StreamRead | CameraFeatures.StreamSet | CameraFeatures.Reboot |
        CameraFeatures.Ptz | CameraFeatures.Image | CameraFeatures.Users;

    // ---- Identity ------------------------------------------------------------------------

    public async Task<CameraInfo> GetInfoAsync(CancellationToken ct = default)
    {
        var r = await CallAsync(_devicePath, new XElement(Tds + "GetDeviceInformation"), ct).ConfigureAwait(false);
        var manufacturer = Text(r, "Manufacturer");
        var model = Text(r, "Model");
        var resolved = BrandCatalog.Resolve(manufacturer).Family;
        var family = resolved == BrandFamily.Unknown ? BrandFamily.Onvif : resolved;
        var mac = await TryGetMacAsync(ct).ConfigureAwait(false);
        var kind = (model ?? "").Contains("NVR", StringComparison.OrdinalIgnoreCase) ? DeviceKind.Nvr : DeviceKind.IpCamera;
        return new CameraInfo(family, Protocol, kind, null, manufacturer, model, Text(r, "SerialNumber"), mac,
            Text(r, "FirmwareVersion"), null, Text(r, "HardwareId"));
    }

    private async Task<string?> TryGetMacAsync(CancellationToken ct)
    {
        try
        {
            var r = await CallAsync(_devicePath, new XElement(Tds + "GetNetworkInterfaces"), ct).ConfigureAwait(false);
            return MacAddressFormat.Normalize(Text(r, "HwAddress"));
        }
        catch (DeviceException ex) when (!ex.IsAuthFailure)
        {
            return null;
        }
    }

    // ---- Channels / live / snapshot ------------------------------------------------------

    public async Task<IReadOnlyList<VideoChannel>> GetChannelsAsync(CancellationToken ct = default)
    {
        var profiles = await GetProfilesAsync(ct).ConfigureAwait(false);
        var channels = new List<VideoChannel>();
        var number = 0;
        foreach (var group in profiles.GroupBy(p => p.SourceToken ?? p.Token))
        {
            number++;
            var list = group.ToList();
            var main = await StreamUriAsync(list[0].Token, ct).ConfigureAwait(false);
            var sub = list.Count > 1 ? await StreamUriAsync(list[1].Token, ct).ConfigureAwait(false) : null;
            channels.Add(new VideoChannel(number, list[0].Name, true, null, main, sub, $"Profiles: {string.Join(", ", list.Select(p => p.Name))}"));
        }
        return channels;
    }

    private async Task<Uri?> StreamUriAsync(string profileToken, CancellationToken ct)
    {
        var request = new XElement(Trt + "GetStreamUri",
            new XElement(Trt + "StreamSetup",
                new XElement(Tt + "Stream", "RTP-Unicast"),
                new XElement(Tt + "Transport", new XElement(Tt + "Protocol", "RTSP"))),
            new XElement(Trt + "ProfileToken", profileToken));
        var r = await CallAsync(await MediaPathAsync(ct).ConfigureAwait(false), request, ct).ConfigureAwait(false);
        return FixHost(Text(r, "MediaUri", "Uri"));
    }

    /// <summary>Devices behind NAT or with a stale IP report the wrong host; always use the one we connected to.</summary>
    internal Uri? FixHost(string? uri)
    {
        if (uri is null || !Uri.TryCreate(uri, UriKind.Absolute, out var u)) return null;
        var b = new UriBuilder(u) { Host = Endpoint.Host };
        return b.Uri;
    }

    public async Task<byte[]> GetSnapshotAsync(int channel, CancellationToken ct = default)
    {
        var profiles = await GetProfilesAsync(ct).ConfigureAwait(false);
        var profile = profiles.GroupBy(p => p.SourceToken ?? p.Token).ElementAtOrDefault(channel - 1)?.First()
                      ?? throw new DeviceException($"Channel {channel} doesn't exist.");
        var r = await CallAsync(await MediaPathAsync(ct).ConfigureAwait(false),
            new XElement(Trt + "GetSnapshotUri", new XElement(Trt + "ProfileToken", profile.Token)), ct).ConfigureAwait(false);
        var uri = FixHost(Text(r, "MediaUri", "Uri")) ?? throw new DeviceException("This camera doesn't offer snapshots over ONVIF.");
        return await _http.GetBytesAsync(uri.PathAndQuery, ct, TimeSpan.FromSeconds(20)).ConfigureAwait(false);
    }

    // ---- Time ----------------------------------------------------------------------------

    public async Task<DateTime?> GetTimeAsync(CancellationToken ct = default)
    {
        var r = await CallAsync(_devicePath, new XElement(Tds + "GetSystemDateAndTime"), ct, authenticate: false).ConfigureAwait(false);
        var local = ReadDateTime(Find(r, "LocalDateTime"));
        if (local is not null) return local;
        return ReadDateTime(Find(r, "UTCDateTime"))?.ToLocalTime();
    }

    internal static DateTime? ReadDateTime(XElement? e)
    {
        if (e is null) return null;
        int? y = Int(e, "Date", "Year"), mo = Int(e, "Date", "Month"), d = Int(e, "Date", "Day");
        int? h = Int(e, "Time", "Hour"), mi = Int(e, "Time", "Minute"), s = Int(e, "Time", "Second");
        if (y is null || mo is null || d is null || h is null || mi is null || s is null) return null;
        try { return new DateTime(y.Value, mo.Value, d.Value, h.Value, mi.Value, s.Value); }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    public async Task SetTimeAsync(DateTime localTime, CancellationToken ct = default)
    {
        // ONVIF sets UTC; the device applies its own time zone. Convert from this PC's zone.
        var utc = DateTime.SpecifyKind(localTime, DateTimeKind.Local).ToUniversalTime();
        var request = new XElement(Tds + "SetSystemDateAndTime",
            new XElement(Tds + "DateTimeType", "Manual"),
            new XElement(Tds + "DaylightSavings", "false"),
            new XElement(Tds + "UTCDateTime",
                new XElement(Tt + "Date", new XElement(Tt + "Year", utc.Year), new XElement(Tt + "Month", utc.Month), new XElement(Tt + "Day", utc.Day)),
                new XElement(Tt + "Time", new XElement(Tt + "Hour", utc.Hour), new XElement(Tt + "Minute", utc.Minute), new XElement(Tt + "Second", utc.Second))));
        await CallAsync(_devicePath, request, ct).ConfigureAwait(false);
        _clockChecked = false; // the clock moved; re-measure before the next signed call
    }

    // ---- Network -------------------------------------------------------------------------

    public async Task<NetworkSettings> GetNetworkAsync(CancellationToken ct = default)
    {
        var nics = await CallAsync(_devicePath, new XElement(Tds + "GetNetworkInterfaces"), ct).ConfigureAwait(false);
        var ipv4 = Find(nics, "IPv4", "Config");
        var dhcp = string.Equals(Text(ipv4, "DHCP"), "true", StringComparison.OrdinalIgnoreCase);
        var addressNode = dhcp ? Find(ipv4, "FromDHCP") ?? Find(ipv4, "Manual") : Find(ipv4, "Manual") ?? Find(ipv4, "FromDHCP");
        var address = Text(addressNode, "Address");
        var prefix = Int(addressNode, "PrefixLength");
        string? mask = address is not null && prefix is { } p && IPAddress.TryParse(address, out var ip)
            ? new Ipv4Subnet(ip, p).SubnetMask.ToString() : null;

        string? gateway = null, dns1 = null, dns2 = null;
        try
        {
            var gw = await CallAsync(_devicePath, new XElement(Tds + "GetNetworkDefaultGateway"), ct).ConfigureAwait(false);
            gateway = Text(gw, "IPv4Address");
            var dns = await CallAsync(_devicePath, new XElement(Tds + "GetDNS"), ct).ConfigureAwait(false);
            var servers = dns.Descendants().Where(e => e.Name.LocalName == "IPv4Address").Select(e => e.Value.Trim()).ToList();
            dns1 = servers.ElementAtOrDefault(0);
            dns2 = servers.ElementAtOrDefault(1);
        }
        catch (DeviceException ex) when (!ex.IsAuthFailure)
        {
            // Some cameras don't implement these; the address is what matters most.
        }
        return new NetworkSettings(dhcp, address, mask, gateway, dns1, dns2);
    }

    public async Task SetNetworkAsync(NetworkSettings s, CancellationToken ct = default)
    {
        var nics = await CallAsync(_devicePath, new XElement(Tds + "GetNetworkInterfaces"), ct).ConfigureAwait(false);
        var token = Find(nics, "NetworkInterfaces")?.Attribute("token")?.Value
                    ?? throw new DeviceException("The camera didn't report a network interface.");

        var ipv4 = new XElement(Tt + "IPv4", new XElement(Tt + "Enabled", "true"));
        if (s.Dhcp)
        {
            ipv4.Add(new XElement(Tt + "DHCP", "true"));
        }
        else
        {
            if (!IPAddress.TryParse(s.SubnetMask, out var mask) || !Ipv4Subnet.TryParse($"{s.IpAddress} {mask}", out var subnet))
                throw new DeviceException("Enter a valid IP and subnet mask.");
            ipv4.Add(new XElement(Tt + "Manual", new XElement(Tt + "Address", s.IpAddress), new XElement(Tt + "PrefixLength", subnet.Value.PrefixLength)));
            ipv4.Add(new XElement(Tt + "DHCP", "false"));
        }

        // Set the gateway first: once the IP changes we may not reach the camera any more.
        if (!s.Dhcp && !string.IsNullOrWhiteSpace(s.Gateway))
            await CallAsync(_devicePath, new XElement(Tds + "SetNetworkDefaultGateway", new XElement(Tds + "IPv4Address", s.Gateway)), ct).ConfigureAwait(false);

        var r = await CallAsync(_devicePath, new XElement(Tds + "SetNetworkInterfaces",
            new XElement(Tds + "InterfaceToken", token),
            new XElement(Tds + "NetworkInterface", new XElement(Tt + "Enabled", "true"), ipv4)), ct).ConfigureAwait(false);
        NeedsReboot = string.Equals(Text(r, "RebootNeeded"), "true", StringComparison.OrdinalIgnoreCase);
    }

    // ---- Streams -------------------------------------------------------------------------

    public async Task<IReadOnlyList<StreamSettings>> GetStreamsAsync(int channel, CancellationToken ct = default)
    {
        var profiles = await GetProfilesAsync(ct, refresh: true).ConfigureAwait(false);
        var group = profiles.GroupBy(p => p.SourceToken ?? p.Token).ElementAtOrDefault(channel - 1)?.ToList() ?? [];
        var result = new List<StreamSettings>();
        for (var i = 0; i < Math.Min(2, group.Count); i++)
        {
            var enc = group[i].Encoder;
            if (enc is null) continue;
            result.Add(ReadEncoder(channel, i == 0, enc));
        }
        return result;
    }

    internal static StreamSettings ReadEncoder(int channel, bool main, XElement enc) =>
        new(channel, main, Text(enc, "Encoding"), Int(enc, "Resolution", "Width"), Int(enc, "Resolution", "Height"),
            Int(enc, "RateControl", "FrameRateLimit"), BitrateMode.Unknown, Int(enc, "RateControl", "BitrateLimit"),
            Int(enc, "GovLength"), [], []);

    public async Task SetStreamAsync(StreamSettings s, CancellationToken ct = default)
    {
        var profiles = await GetProfilesAsync(ct, refresh: true).ConfigureAwait(false);
        var group = profiles.GroupBy(p => p.SourceToken ?? p.Token).ElementAtOrDefault(s.Channel - 1)?.ToList();
        var profile = group?.ElementAtOrDefault(s.IsMain ? 0 : 1)
                      ?? throw new DeviceException("That stream doesn't exist on this camera.");
        var enc = new XElement(profile.Encoder ?? throw new DeviceException("The camera didn't report this stream's settings."));

        void SetValue(string value, params string[] path)
        {
            var node = enc;
            foreach (var name in path)
            {
                var next = node.Elements().FirstOrDefault(e => e.Name.LocalName == name);
                if (next is null) return; // don't invent elements ONVIF schemas order strictly
                node = next;
            }
            node.Value = value;
        }

        // Codec changes need Media2 and differ by brand; ONVIF Media1 can't switch H.264/H.265 safely.
        if (s.Width is { } w && s.Height is { } h)
        {
            SetValue(w.ToString(CultureInfo.InvariantCulture), "Resolution", "Width");
            SetValue(h.ToString(CultureInfo.InvariantCulture), "Resolution", "Height");
        }
        if (s.FrameRate is { } fps) SetValue(fps.ToString(CultureInfo.InvariantCulture), "RateControl", "FrameRateLimit");
        if (s.BitrateKbps is { } kbps) SetValue(kbps.ToString(CultureInfo.InvariantCulture), "RateControl", "BitrateLimit");
        if (s.Gop is { } gop) SetValue(gop.ToString(CultureInfo.InvariantCulture), "H264", "GovLength");

        enc.Name = Trt + "Configuration";
        await CallAsync(await MediaPathAsync(ct).ConfigureAwait(false),
            new XElement(Trt + "SetVideoEncoderConfiguration", enc, new XElement(Trt + "ForcePersistence", "true")), ct).ConfigureAwait(false);
        _profiles = null;
    }

    // ---- Not available over ONVIF --------------------------------------------------------

    public Task<IReadOnlyList<StorageDisk>> GetStorageAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<StorageDisk>>([]);

    public Task<byte[]> BackupConfigAsync(CancellationToken ct = default) =>
        throw new NotSupportedException("ONVIF has no configuration backup.");

    public Task UpgradeFirmwareAsync(Stream firmware, long length, IProgress<UpgradeProgress> progress, CancellationToken ct = default) =>
        throw new NotSupportedException(FirmwareNote);

    public Task RebootAsync(CancellationToken ct = default) =>
        CallAsync(_devicePath, new XElement(Tds + "SystemReboot"), ct);

    // ---- PTZ -----------------------------------------------------------------------------

    /// <summary>The main profile and video source of a channel (channels are profiles grouped by video source).</summary>
    private async Task<(string Profile, string? Source)> ChannelAsync(int channel, CancellationToken ct)
    {
        var groups = (await GetProfilesAsync(ct).ConfigureAwait(false)).GroupBy(p => p.SourceToken ?? p.Token).ToList();
        if (channel < 1 || channel > groups.Count) throw new DeviceException($"Channel {channel} doesn't exist on this device.");
        var first = groups[channel - 1].First();
        return (first.Token, first.SourceToken);
    }

    private static string F(double v) => Math.Clamp(v, -1, 1).ToString("0.###", CultureInfo.InvariantCulture);

    public async Task PtzMoveAsync(int channel, double pan, double tilt, double zoom, CancellationToken ct = default)
    {
        var (profile, _) = await ChannelAsync(channel, ct).ConfigureAwait(false);
        await CallAsync(await ServicePathAsync("PTZ", "/onvif/ptz_service", ct).ConfigureAwait(false), new XElement(Tptz + "ContinuousMove",
            new XElement(Tptz + "ProfileToken", profile),
            new XElement(Tptz + "Velocity",
                new XElement(Tt + "PanTilt", new XAttribute("x", F(pan)), new XAttribute("y", F(tilt))),
                new XElement(Tt + "Zoom", new XAttribute("x", F(zoom))))), ct).ConfigureAwait(false);
    }

    public async Task PtzStopAsync(int channel, CancellationToken ct = default)
    {
        var (profile, _) = await ChannelAsync(channel, ct).ConfigureAwait(false);
        await CallAsync(await ServicePathAsync("PTZ", "/onvif/ptz_service", ct).ConfigureAwait(false), new XElement(Tptz + "Stop",
            new XElement(Tptz + "ProfileToken", profile), new XElement(Tptz + "PanTilt", "true"), new XElement(Tptz + "Zoom", "true")), ct).ConfigureAwait(false);
    }

    public async Task PtzGotoPresetAsync(int channel, int preset, CancellationToken ct = default)
    {
        var (profile, _) = await ChannelAsync(channel, ct).ConfigureAwait(false);
        var path = await ServicePathAsync("PTZ", "/onvif/ptz_service", ct).ConfigureAwait(false);
        var r = await CallAsync(path, new XElement(Tptz + "GetPresets", new XElement(Tptz + "ProfileToken", profile)), ct).ConfigureAwait(false);
        var presets = r.Elements().Where(e => e.Name.LocalName == "Preset")
            .Select(e => (Token: e.Attribute("token")?.Value ?? "", Name: Text(e, "Name"))).Where(p => p.Token.Length > 0).ToList();
        var number = preset.ToString(CultureInfo.InvariantCulture);
        var match = presets.FirstOrDefault(p => p.Token == number || p.Name == number);
        if (match.Token is null or "")
        {
            if (preset < 1 || preset > presets.Count) throw new DeviceException($"Preset {preset} isn't set on this camera ({presets.Count} preset(s)).");
            match = presets[preset - 1];
        }
        await CallAsync(path, new XElement(Tptz + "GotoPreset", new XElement(Tptz + "ProfileToken", profile),
            new XElement(Tptz + "PresetToken", match.Token)), ct).ConfigureAwait(false);
    }

    // ---- Image ---------------------------------------------------------------------------

    private sealed record Range(double Min, double Max)
    {
        public int ToPercent(double v) => Max > Min ? (int)Math.Round((v - Min) * 100 / (Max - Min)) : (int)Math.Round(v);
        public double FromPercent(int p) => Max > Min ? Min + (Max - Min) * Math.Clamp(p, 0, 100) / 100.0 : p;
    }

    private async Task<(string Path, string Source, XElement Settings, Dictionary<string, Range> Ranges)> ImagingAsync(int channel, CancellationToken ct)
    {
        var (_, source) = await ChannelAsync(channel, ct).ConfigureAwait(false);
        if (source is null) throw new NotSupportedException("This camera doesn't report a video source for imaging.");
        var path = await ServicePathAsync("Imaging", "/onvif/imaging_service", ct).ConfigureAwait(false);
        var settings = Find(await CallAsync(path, new XElement(Timg + "GetImagingSettings", new XElement(Timg + "VideoSourceToken", source)), ct)
            .ConfigureAwait(false), "ImagingSettings") ?? throw new NotSupportedException("The camera returned no imaging settings.");
        var ranges = new Dictionary<string, Range>();
        try
        {
            var opts = Find(await CallAsync(path, new XElement(Timg + "GetOptions", new XElement(Timg + "VideoSourceToken", source)), ct)
                .ConfigureAwait(false), "ImagingOptions");
            foreach (var name in new[] { "Brightness", "ColorSaturation", "Contrast", "Sharpness" })
                if (Child(opts, name) is { } o && Dbl(Text(o, "Min")) is { } min && Dbl(Text(o, "Max")) is { } max)
                    ranges[name] = new Range(min, max);
        }
        catch (DeviceException ex) when (!ex.IsAuthFailure)
        {
            // No options: assume 0-100.
        }
        return (path, source, settings, ranges);
    }

    private static double? Dbl(string? s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;

    private static Range RangeOf(Dictionary<string, Range> ranges, string name) => ranges.TryGetValue(name, out var r) ? r : new Range(0, 100);

    public async Task<ImageSettings> GetImageAsync(int channel, CancellationToken ct = default)
    {
        var (_, _, s, ranges) = await ImagingAsync(channel, ct).ConfigureAwait(false);
        int? Read(string name) => Dbl(Text(s, name)) is { } v ? RangeOf(ranges, name).ToPercent(v) : null;
        return new ImageSettings(channel, Read("Brightness"), Read("Contrast"), Read("ColorSaturation"), Read("Sharpness"));
    }

    public async Task SetImageAsync(ImageSettings settings, CancellationToken ct = default)
    {
        var (path, source, _, ranges) = await ImagingAsync(settings.Channel, ct).ConfigureAwait(false);
        // Send only these four, in schema order; echoing everything back is refused by many cameras (read-only fields).
        var body = new XElement(Timg + "ImagingSettings");
        void Add(string name, int? value)
        {
            if (value is { } p) body.Add(new XElement(Tt + name, RangeOf(ranges, name).FromPercent(p).ToString("0.##", CultureInfo.InvariantCulture)));
        }
        Add("Brightness", settings.Brightness);
        Add("ColorSaturation", settings.Saturation);
        Add("Contrast", settings.Contrast);
        Add("Sharpness", settings.Sharpness);
        await CallAsync(path, new XElement(Timg + "SetImagingSettings", new XElement(Timg + "VideoSourceToken", source), body,
            new XElement(Timg + "ForcePersistence", "true")), ct).ConfigureAwait(false);
    }

    // ---- Users ---------------------------------------------------------------------------

    public async Task<IReadOnlyList<CameraUser>> GetUsersAsync(CancellationToken ct = default)
    {
        var r = await CallAsync(_devicePath, new XElement(Tds + "GetUsers"), ct).ConfigureAwait(false);
        return r.Elements().Where(e => e.Name.LocalName == "User").Select(u => (Name: Text(u, "Username"), Level: Text(u, "UserLevel")))
            .Where(u => u.Name is not null)
            .Select(u => new CameraUser(u.Name!, u.Name!, u.Level switch
            {
                "Administrator" => CameraUserLevel.Administrator,
                "Operator" => CameraUserLevel.Operator,
                _ => CameraUserLevel.User,
            })).ToList();
    }

    private static string Level(CameraUserLevel level) => level switch
    {
        CameraUserLevel.Administrator => "Administrator",
        CameraUserLevel.Operator => "Operator",
        _ => "User",
    };

    public Task AddUserAsync(string name, string password, CameraUserLevel level, CancellationToken ct = default) =>
        CallAsync(_devicePath, new XElement(Tds + "CreateUsers", new XElement(Tds + "User",
            new XElement(Tt + "Username", name), new XElement(Tt + "Password", password), new XElement(Tt + "UserLevel", Level(level)))), ct);

    public Task SetUserPasswordAsync(CameraUser user, string newPassword, CancellationToken ct = default) =>
        CallAsync(_devicePath, new XElement(Tds + "SetUser", new XElement(Tds + "User",
            new XElement(Tt + "Username", user.Name), new XElement(Tt + "Password", newPassword), new XElement(Tt + "UserLevel", Level(user.Level)))), ct);

    public Task DeleteUserAsync(CameraUser user, CancellationToken ct = default)
    {
        if (string.Equals(user.Name, Endpoint.Username, StringComparison.Ordinal))
            throw new NotSupportedException("Netrix won't delete the account it is logged in with.");
        return CallAsync(_devicePath, new XElement(Tds + "DeleteUsers", new XElement(Tds + "Username", user.Name)), ct);
    }

    // ---- Plumbing ------------------------------------------------------------------------

    private readonly Dictionary<string, string> _servicePaths = [];

    /// <summary>Path of a service from GetCapabilities (PTZ, Imaging), or the usual default.</summary>
    private async Task<string> ServicePathAsync(string category, string fallback, CancellationToken ct)
    {
        if (_servicePaths.TryGetValue(category, out var known)) return known;
        var path = fallback;
        try
        {
            var caps = await CallAsync(_devicePath, new XElement(Tds + "GetCapabilities", new XElement(Tds + "Category", category)), ct).ConfigureAwait(false);
            if (Text(caps, category, "XAddr") is { } xaddr && Uri.TryCreate(xaddr, UriKind.Absolute, out var u)) path = u.PathAndQuery;
            else if (Find(caps, category) is null) throw new NotSupportedException($"This camera doesn't offer ONVIF {category}.");
        }
        catch (DeviceException ex) when (!ex.IsAuthFailure)
        {
            // Some cameras fault on a single category; fall back to the usual path.
        }
        return _servicePaths[category] = path;
    }

    private async Task<List<Profile>> GetProfilesAsync(CancellationToken ct, bool refresh = false)
    {
        if (_profiles is not null && !refresh) return _profiles;
        var r = await CallAsync(await MediaPathAsync(ct).ConfigureAwait(false), new XElement(Trt + "GetProfiles"), ct).ConfigureAwait(false);
        _profiles = r.Elements().Where(e => e.Name.LocalName == "Profiles").Select(p => new Profile(
            p.Attribute("token")?.Value ?? "",
            Child(p, "Name")?.Value ?? p.Attribute("token")?.Value ?? "Profile",
            Text(Child(p, "VideoSourceConfiguration"), "SourceToken"),
            Child(p, "VideoEncoderConfiguration"))).Where(p => p.Token.Length > 0).ToList();
        if (_profiles.Count == 0) throw new DeviceException("The camera has no ONVIF media profiles. Turn on ONVIF in its settings.");
        return _profiles;
    }

    private async Task<string> MediaPathAsync(CancellationToken ct)
    {
        if (_mediaPath is not null) return _mediaPath;
        try
        {
            var caps = await CallAsync(_devicePath, new XElement(Tds + "GetCapabilities", new XElement(Tds + "Category", "Media")), ct).ConfigureAwait(false);
            var xaddr = Text(caps, "Media", "XAddr");
            _mediaPath = xaddr is not null && Uri.TryCreate(xaddr, UriKind.Absolute, out var u) ? u.PathAndQuery : "/onvif/media_service";
        }
        catch (DeviceException ex) when (!ex.IsAuthFailure)
        {
            _mediaPath = "/onvif/media_service";
        }
        return _mediaPath;
    }

    private async Task EnsureClockAsync(CancellationToken ct)
    {
        if (_clockChecked) return;
        _clockChecked = true;
        try
        {
            var r = await CallAsync(_devicePath, new XElement(Tds + "GetSystemDateAndTime"), ct, authenticate: false).ConfigureAwait(false);
            if (ReadDateTime(Find(r, "UTCDateTime")) is { } deviceUtc)
                _clockOffset = DateTime.SpecifyKind(deviceUtc, DateTimeKind.Utc) - DateTime.UtcNow;
        }
        catch (DeviceException)
        {
            _clockOffset = TimeSpan.Zero;
        }
    }

    private async Task<XElement> CallAsync(string path, XElement body, CancellationToken ct, bool authenticate = true)
    {
        if (authenticate) await EnsureClockAsync(ct).ConfigureAwait(false);
        var envelope = Envelope(body,
            authenticate ? Endpoint.Username : null, authenticate ? Endpoint.Password : null,
            DateTime.UtcNow + _clockOffset);
        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(envelope, Encoding.UTF8, "application/soap+xml"),
        };
        string response;
        try
        {
            response = await _http.SendStringAsync(request, ct).ConfigureAwait(false);
        }
        catch (DeviceException ex) when (ex.Message.Contains("Fault", StringComparison.OrdinalIgnoreCase)
                                          || ex.Message.Contains("NotAuthorized", StringComparison.OrdinalIgnoreCase))
        {
            // SOAP faults come back as HTTP 400/500 with the fault text in the body.
            throw FaultToException(ex.Message);
        }
        try
        {
            return BodyContent(response);
        }
        catch (System.Xml.XmlException ex)
        {
            throw new DeviceException("The device's answer wasn't ONVIF. ONVIF may be turned off, or this port is wrong.", ex);
        }
    }

    public void Dispose() => _http.Dispose();
}
