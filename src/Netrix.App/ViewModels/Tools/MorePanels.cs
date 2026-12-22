using System.IO;
using System.Net.Http;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LibVLCSharp.Shared;
using Netrix.App.Services;
using Netrix.Discovery.Adapters;
using Netrix.Discovery.Tools;

namespace Netrix.App.ViewModels.Tools;

/// <summary>Finds a camera's RTSP address by trying each brand's usual paths, then plays it or saves a snapshot.</summary>
public sealed partial class StreamPanel(VideoService video) : ToolPanel, IDisposable
{
    public override string Title => "Find stream";

    [ObservableProperty] private string _host = "";
    [ObservableProperty] private string _port = "554";
    [ObservableProperty] private string _username = "admin";
    [ObservableProperty] private string _password = "";
    [ObservableProperty] private string _channel = "1";
    /// <summary>Brand from the scanner, so its paths are tried first.</summary>
    [ObservableProperty] private string? _brand;

    public ObservableCollection<RtspStream> Found { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPlaying))]
    [NotifyCanExecuteChangedFor(nameof(SnapshotCommand), nameof(StopVideoCommand))]
    private MediaPlayer? _player;

    [ObservableProperty] private string? _playing;

    public bool IsPlaying => Player is not null;

    protected override async Task RunCoreAsync(CancellationToken ct)
    {
        Application.Current.Dispatcher.Invoke(Found.Clear);
        if (Host.Trim().Length == 0) { Write("Enter the camera or recorder IP."); return; }
        if (!int.TryParse(Port, out var port) || port is < 1 or > 65535) { Write("Enter the RTSP port (usually 554)."); return; }
        if (!int.TryParse(Channel, out var channel) || channel < 1) channel = 1;

        Write($"Trying stream paths on {Host.Trim()}:{port} (channel {channel})…");
        var badLogin = 0;
        await foreach (var (path, label, outcome, stream) in RtspFinder.FindAsync(Host.Trim(), port, Username, Password, Brand, channel, ct))
        {
            switch (outcome)
            {
                case RtspOutcome.Ok:
                    Write($"✓ {path}   {stream!.Codec} {stream.Resolution}".TrimEnd());
                    Application.Current.Dispatcher.Invoke(() => Found.Add(stream));
                    break;
                case RtspOutcome.BadLogin:
                    badLogin++;
                    Write($"✗ {path}   login refused");
                    break;
                case RtspOutcome.NoRtsp:
                    Write($"No RTSP service on port {port}. Check the port, or that RTSP is enabled on the device.");
                    Summary = "No RTSP service answered.";
                    return;
                default:
                    Write($"· {path}   not here");
                    break;
            }
            if (badLogin >= 3 && Found.Count == 0)
            {
                Summary = "The device refused the login. Check the username and password (some lock the account after several tries).";
                return;
            }
        }
        Summary = Found.Count == 0 ? "No stream found on the usual paths." : $"{Found.Count} stream(s) found. Play one, copy its address, or take a snapshot.";
    }

    [RelayCommand]
    private void Play(RtspStream? stream)
    {
        if (stream is null) return;
        StopVideo();
        var player = video.CreatePlayer();
        using var media = video.CreateRtspMedia(new Uri(stream.Url), Username, Password);
        player.Play(media);
        Player = player;
        Playing = stream.Url;
    }

    [RelayCommand(CanExecute = nameof(IsPlaying))]
    private void StopVideo()
    {
        var p = Player;
        Player = null;
        Playing = null;
        if (p is null) return;
        _ = Task.Run(() => { p.Stop(); p.Dispose(); });
    }

    [RelayCommand(CanExecute = nameof(IsPlaying))]
    private void Snapshot()
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Netrix");
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, $"{Host.Trim().Replace(':', '-')}-{DateTime.Now:yyyyMMdd-HHmmss}.png");
        if (Player?.TakeSnapshot(0, file, 0, 0) == true)
        {
            Summary = $"Snapshot saved to {file}";
            Shell.Run("explorer.exe", $"/select,\"{file}\"");
        }
        else Summary = "Couldn't take a snapshot yet. Wait for the picture to appear.";
    }

    [RelayCommand]
    private static void Copy(RtspStream? stream)
    {
        if (stream is not null) Netrix.App.Services.Shell.Copy(stream.Url);
    }

    public void Dispose() => StopVideo();
}

/// <summary>Reads SNMP values from switches, printers, UPS and NVRs (read-only).</summary>
public sealed partial class SnmpPanel : ToolPanel
{
    public override string Title => "SNMP";

    [ObservableProperty] private string _host = "";
    [ObservableProperty] private string _community = "public";
    [ObservableProperty] private bool _useV1;
    [ObservableProperty] private string _oid = Snmp.Presets[0].Oid;

    public IReadOnlyList<SnmpPreset> Presets => Snmp.Presets;

    [ObservableProperty] private SnmpPreset _preset = Snmp.Presets[0];

    partial void OnPresetChanged(SnmpPreset value) => Oid = value.Oid;

    protected override async Task RunCoreAsync(CancellationToken ct)
    {
        var target = await NetTools.ResolveAsync(Host, ct);
        Write($"Reading {Oid} from {target} (community \"{Community}\", {(UseV1 ? "v1" : "v2c")})");
        var count = 0;
        await foreach (var v in Snmp.WalkAsync(target, Community, Oid, UseV1, ct: ct))
        {
            Write($"{Snmp.Label(v.Oid)} = {v.Value}");
            count++;
        }
        Summary = count == 0 ? "Nothing under that OID." : $"{count} value(s).";
    }

    protected override bool Handles(Exception ex) => ex is TimeoutException;
}

/// <summary>Sends one TCP or UDP packet and shows the reply, or listens on a port and shows what arrives.</summary>
public sealed partial class PacketPanel : ToolPanel
{
    public override string Title => "Send packet";

    [ObservableProperty] private bool _listen;
    [ObservableProperty] private bool _udp;
    [ObservableProperty] private string _host = "";
    [ObservableProperty] private string _port = "";
    [ObservableProperty] private string _payload = "";

    protected override async Task RunCoreAsync(CancellationToken ct)
    {
        if (!int.TryParse(Port, out var port) || port is < 1 or > 65535) { Write("Enter a port from 1 to 65535."); return; }
        if (Listen) { await ListenAsync(port, ct); return; }

        var target = await NetTools.ResolveAsync(Host, ct);
        var data = NetQueries.ParsePayload(Payload);
        Write($"→ {(Udp ? "UDP" : "TCP")} {target}:{port}  {data.Length} byte(s)");
        var reply = await NetQueries.SendAsync(target, port, Udp, data, 2000, ct);
        if (reply is null) { Write("No reply within 2 seconds."); Summary = Udp ? "UDP gives no error when nothing is listening; no reply may still mean it arrived." : "Connected, but no reply."; return; }
        Write($"← {NetQueries.Describe(reply)}");
        Summary = $"Reply: {reply.Length} byte(s).";
    }

    private async Task ListenAsync(int port, CancellationToken ct)
    {
        Write($"Listening on {(Udp ? "UDP" : "TCP")} port {port}. Windows Firewall may ask to allow Netrix.");
        if (Udp)
        {
            using var udp = new UdpClient(new IPEndPoint(IPAddress.Any, port));
            while (true)
            {
                var r = await udp.ReceiveAsync(ct);
                Write($"{DateTime.Now:HH:mm:ss}  {r.RemoteEndPoint}  {NetQueries.Describe(r.Buffer)}");
            }
        }
        var listener = new TcpListener(IPAddress.Any, port);
        listener.Start();
        try
        {
            while (true)
            {
                var client = await listener.AcceptTcpClientAsync(ct);
                _ = Task.Run(async () =>
                {
                    using (client)
                    {
                        var from = client.Client.RemoteEndPoint;
                        Write($"{DateTime.Now:HH:mm:ss}  {from} connected");
                        var buffer = new byte[4096];
                        var stream = client.GetStream();
                        int n;
                        try { while ((n = await stream.ReadAsync(buffer, ct)) > 0) Write($"{DateTime.Now:HH:mm:ss}  {from}  {NetQueries.Describe(buffer.AsSpan(0, n))}"); }
                        catch (Exception e) when (e is IOException or OperationCanceledException) { }
                        Write($"{DateTime.Now:HH:mm:ss}  {from} disconnected");
                    }
                }, ct);
            }
        }
        finally
        {
            listener.Stop();
        }
    }
}

/// <summary>Checks an NTP server: does it answer, and how far is this PC's clock from it.</summary>
public sealed partial class TimePanel : ToolPanel
{
    public override string Title => "Time server";

    [ObservableProperty] private string _server = "pool.ntp.org";

    protected override async Task RunCoreAsync(CancellationToken ct)
    {
        var r = await NetQueries.SntpAsync(Server.Trim(), ct);
        Write($"Server time      {r.ServerTimeUtc.ToLocalTime():dd MMM yyyy HH:mm:ss.fff}");
        Write($"This PC          {DateTime.Now:dd MMM yyyy HH:mm:ss.fff}");
        Write($"Stratum          {r.Stratum}{(r.Stratum == 0 ? " (not synchronised)" : "")}");
        Write($"Round trip       {r.RoundTripMs} ms");
        var off = r.Offset.TotalSeconds;
        Summary = Math.Abs(off) < 0.5 ? "The server answers and this PC's clock matches it."
            : $"The server answers. This PC is {Math.Abs(off):0.0} s {(off > 0 ? "behind" : "ahead")}.";
    }

    protected override bool Handles(Exception ex) => ex is TimeoutException;
}

/// <summary>WHOIS for a domain or IP, plus location and ISP for public IPs. Empty shows this site's public IP.</summary>
public sealed partial class WhoisPanel : ToolPanel
{
    public override string Title => "WHOIS / IP info";

    [ObservableProperty] private string _query = "";

    protected override async Task RunCoreAsync(CancellationToken ct)
    {
        var q = Query.Trim();
        var isIp = IPAddress.TryParse(q, out _);
        if (q.Length == 0 || isIp)
        {
            try
            {
                var info = await NetQueries.IpInfoAsync(q, ct);
                Write($"IP               {info.Ip}{(q.Length == 0 ? "  (this site's public IP)" : "")}");
                Write($"ISP              {info.Isp}");
                if (info.Org is not null && info.Org != info.Isp) Write($"Organisation     {info.Org}");
                Write($"Location         {string.Join(", ", new[] { info.City, info.Region, info.Country }.Where(s => s is not null))}");
                if (info.As is not null) Write($"Network (AS)     {info.As}");
                Write("");
                if (q.Length == 0) q = info.Ip;
            }
            catch (FormatException ex) { Write(ex.Message); if (q.Length == 0) return; }
        }
        foreach (var line in (await NetQueries.WhoisAsync(q, ct)).Split('\n'))
        {
            var l = line.TrimEnd();
            if (l.Length > 0 && !l.StartsWith('%') && !l.StartsWith('#')) Write(l);
        }
        Summary = $"WHOIS for {q}.";
    }

    protected override bool Handles(Exception ex) => ex is HttpRequestException or TaskCanceledException or IOException;
}

/// <summary>Live upload/download speed on an adapter, e.g. while a camera streams or firmware uploads.</summary>
public sealed partial class TrafficPanel(Func<NetworkAdapterInfo?> adapter) : ToolPanel
{
    public override string Title => "Live traffic";

    protected override async Task RunCoreAsync(CancellationToken ct)
    {
        var a = adapter();
        var nic = NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(n => n.Id == a?.Id);
        if (nic is null) { Write("Pick an adapter in Laptop IP profiles above."); return; }
        Write($"Traffic on {nic.Name} (every second)");
        var last = nic.GetIPStatistics();
        var sw = Stopwatch.StartNew();
        double peakDown = 0, peakUp = 0;
        while (true)
        {
            await Task.Delay(1000, ct);
            var now = nic.GetIPStatistics();
            var secs = Math.Max(sw.Elapsed.TotalSeconds, 0.1);
            sw.Restart();
            var down = (now.BytesReceived - last.BytesReceived) * 8 / secs / 1e6;
            var up = (now.BytesSent - last.BytesSent) * 8 / secs / 1e6;
            last = now;
            peakDown = Math.Max(peakDown, down);
            peakUp = Math.Max(peakUp, up);
            Write($"{DateTime.Now:HH:mm:ss}   ↓ {down,8:0.00} Mbps   ↑ {up,8:0.00} Mbps");
            Summary = $"Peak ↓ {peakDown:0.0} Mbps · ↑ {peakUp:0.0} Mbps";
        }
    }
}
