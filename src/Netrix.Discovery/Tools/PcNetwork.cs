using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Netrix.Discovery.Adapters;

namespace Netrix.Discovery.Tools;

public enum CheckState { Ok, Warn, Fail }

/// <summary>One line of the internet check.</summary>
public sealed record CheckStep(string Name, CheckState State, string Detail);

/// <summary>A Wi-Fi network heard by this PC (one row per access point).</summary>
public sealed record WifiNetwork(string Ssid, string Bssid, int Signal, int? Channel, string Band, string Security, string? Radio);

/// <summary>A saved Wi-Fi profile on this PC.</summary>
public sealed record SavedWifi(string Name, string? Password, string Security);

/// <summary>One IPv4 route.</summary>
public sealed record RouteEntry(string Destination, string NextHop, int Metric, string Interface);

/// <summary>Checks and quick fixes for this laptop's own network.</summary>
public static partial class PcNetwork
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(6) };

    // ---- Internet check ----------------------------------------------------------------------

    /// <summary>Walks link → IP → gateway → DNS → internet → public IP, stopping where it breaks.</summary>
    public static async IAsyncEnumerable<CheckStep> CheckAsync(NetworkAdapterInfo adapter,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        if (!adapter.IsUp) { yield return new("Link", CheckState.Fail, $"{adapter.Name} isn't connected. Check the cable or Wi-Fi."); yield break; }
        yield return new("Link", CheckState.Ok, $"{adapter.Name} is connected.");

        var ip = adapter.PrimaryAddress;
        if (ip is null) { yield return new("IP address", CheckState.Fail, "No IPv4 address."); yield break; }
        if (ip.ToString().StartsWith("169.254.", StringComparison.Ordinal))
        { yield return new("IP address", CheckState.Fail, $"{ip} is a self-assigned address: no DHCP server answered."); yield break; }
        yield return new("IP address", CheckState.Ok, $"{ip}{(adapter.DhcpEnabled ? " from DHCP" : " (static)")}.");

        var gateway = adapter.Gateways.FirstOrDefault();
        if (gateway is null) yield return new("Gateway", CheckState.Warn, "No gateway set, so nothing beyond this subnet is reachable.");
        else
        {
            using var ping = new Ping();
            PingReply? reply = null;
            try { reply = await ping.SendPingAsync(gateway, TimeSpan.FromSeconds(2), null, null, ct).ConfigureAwait(false); }
            catch (PingException) { }
            yield return reply?.Status == IPStatus.Success
                ? new("Gateway", CheckState.Ok, $"{gateway} answers in {reply.RoundtripTime} ms.")
                : new("Gateway", CheckState.Warn, $"{gateway} doesn't answer ping (some routers block it).");
        }

        var sw = Stopwatch.StartNew();
        IPAddress[]? resolved = null;
        try { resolved = await Dns.GetHostAddressesAsync("www.google.com", ct).WaitAsync(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or TimeoutException) { }
        if (resolved is not { Length: > 0 })
        { yield return new("DNS", CheckState.Fail, $"Names don't resolve. DNS servers: {(adapter.DnsServers.Count == 0 ? "none" : string.Join(", ", adapter.DnsServers))}."); yield break; }
        yield return new("DNS", CheckState.Ok, $"Resolved www.google.com in {sw.ElapsedMilliseconds} ms.");

        string? body = null;
        try { body = await Http.GetStringAsync("http://www.msftconnecttest.com/connecttest.txt", ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { }
        if (body is null) { yield return new("Internet", CheckState.Fail, "No web access: the firewall or ISP is blocking, or the line is down."); yield break; }
        yield return body.Trim() == "Microsoft Connect Test"
            ? new("Internet", CheckState.Ok, "Web access works.")
            : new("Internet", CheckState.Warn, "A login page is in the way (hotel / guest Wi-Fi portal).");

        IpInfo? info = null;
        try { info = await NetQueries.IpInfoAsync("", ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or FormatException or JsonException) { }
        yield return info is null
            ? new("Public IP", CheckState.Warn, "Couldn't look up the public IP.")
            : new("Public IP", CheckState.Ok, $"{info.Ip} · {info.Isp ?? info.Org}{(info.Mobile ? " (mobile)" : "")} · {string.Join(", ", new[] { info.City, info.Country }.Where(s => s is not null))}");

        // Port forwarding from outside: look for carrier NAT or a second router in the first hops.
        var hops = new List<IPAddress?>();
        await foreach (var hop in NetTools.TraceAsync(IPAddress.Parse("8.8.8.8"), 6, 1000, ct).ConfigureAwait(false))
        {
            hops.Add(hop.Address);
            if (hop.IsDestination) break;
        }
        yield return NatCheck.Classify(hops, info?.Mobile == true);
    }

    // ---- Wi-Fi -------------------------------------------------------------------------------

    /// <summary>Nearby Wi-Fi networks, strongest first.</summary>
    public static async Task<IReadOnlyList<WifiNetwork>> WifiNetworksAsync(CancellationToken ct = default) =>
        ParseWifi(await RunAsync("netsh", ["wlan", "show", "networks", "mode=bssid"], ct).ConfigureAwait(false));

    internal static IReadOnlyList<WifiNetwork> ParseWifi(string text)
    {
        var list = new List<WifiNetwork>();
        string ssid = "", security = "";
        string? bssid = null, radio = null;
        int signal = 0;
        int? channel = null;
        void Flush()
        {
            if (bssid is not null) list.Add(new WifiNetwork(ssid.Length == 0 ? "(hidden)" : ssid, bssid, signal, channel, Band(channel), security, radio));
            bssid = null; radio = null; signal = 0; channel = null;
        }
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            var kv = line.Split(':', 2);
            if (kv.Length < 2) continue;
            var key = kv[0].Trim();
            var value = kv[1].Trim();
            if (SsidKey().IsMatch(key)) { Flush(); ssid = value; security = ""; }
            else if (key.StartsWith("Authentication", StringComparison.OrdinalIgnoreCase)) security = value;
            else if (BssidKey().IsMatch(key)) { Flush(); bssid = value.ToUpperInvariant(); }
            else if (key.StartsWith("Signal", StringComparison.OrdinalIgnoreCase)) signal = int.TryParse(value.TrimEnd('%'), out var s) ? s : 0;
            else if (key.StartsWith("Radio type", StringComparison.OrdinalIgnoreCase)) radio = value;
            else if (key.Equals("Channel", StringComparison.OrdinalIgnoreCase)) channel = int.TryParse(value, out var c) ? c : null;
        }
        Flush();
        return [.. list.OrderByDescending(n => n.Signal)];
    }

    private static string Band(int? channel) => channel switch { null => "", <= 14 => "2.4 GHz", < 200 => "5 GHz", _ => "6 GHz" };

    [GeneratedRegex(@"^SSID \d+$", RegexOptions.IgnoreCase)] private static partial Regex SsidKey();
    [GeneratedRegex(@"^BSSID \d+$", RegexOptions.IgnoreCase)] private static partial Regex BssidKey();

    /// <summary>Wi-Fi networks this PC has saved, with their passwords (needs Administrator).</summary>
    public static async Task<IReadOnlyList<SavedWifi>> SavedWifiAsync(CancellationToken ct = default)
    {
        var profiles = await RunAsync("netsh", ["wlan", "show", "profiles"], ct).ConfigureAwait(false);
        var names = profiles.Split('\n').Select(l => l.Split(':', 2)).Where(p => p.Length == 2 && p[0].Contains("Profile", StringComparison.OrdinalIgnoreCase) && p[1].Trim().Length > 0)
            .Select(p => p[1].Trim()).Distinct().ToList();
        var list = new List<SavedWifi>();
        foreach (var name in names)
        {
            var detail = await RunAsync("netsh", ["wlan", "show", "profile", $"name={name}", "key=clear"], ct).ConfigureAwait(false);
            string? V(string key) => detail.Split('\n').Select(l => l.Split(':', 2)).FirstOrDefault(p => p.Length == 2 && p[0].Trim().Equals(key, StringComparison.OrdinalIgnoreCase))?[1].Trim();
            list.Add(new SavedWifi(name, V("Key Content"), V("Authentication") ?? ""));
        }
        return list;
    }

    // ---- Routes and VLAN ---------------------------------------------------------------------

    public static async Task<IReadOnlyList<RouteEntry>> RoutesAsync(CancellationToken ct = default)
    {
        var json = await PowerShellAsync("Get-NetRoute -AddressFamily IPv4 | Where-Object { $_.DestinationPrefix -notmatch '^(224\\.|255\\.)' -and $_.DestinationPrefix -notmatch '/32$' } | " +
            "Sort-Object RouteMetric | Select-Object DestinationPrefix,NextHop,RouteMetric,InterfaceAlias | ConvertTo-Json -Compress", ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(json)) return [];
        using var doc = JsonDocument.Parse(json);
        var items = doc.RootElement.ValueKind == JsonValueKind.Array ? doc.RootElement.EnumerateArray().ToList() : [doc.RootElement];
        return [.. items.Select(e => new RouteEntry(
            e.GetProperty("DestinationPrefix").GetString() ?? "",
            e.GetProperty("NextHop").GetString() is "0.0.0.0" ? "on-link" : e.GetProperty("NextHop").GetString() ?? "",
            e.GetProperty("RouteMetric").GetInt32(),
            e.GetProperty("InterfaceAlias").GetString() ?? ""))];
    }

    /// <summary>The adapter driver's VLAN ID setting: (keyword, current value), or null when the driver has none.</summary>
    public static async Task<(string Keyword, string Value)?> VlanAsync(string adapterName, CancellationToken ct = default)
    {
        var text = await PowerShellAsync($"Get-NetAdapterAdvancedProperty -Name {Quote(adapterName)} -AllProperties -ErrorAction SilentlyContinue | " +
            "Where-Object { $_.RegistryKeyword -match 'vlan' -and $_.RegistryKeyword -notmatch 'priority|filter|packet' } | Select-Object -First 1 | " +
            "ForEach-Object { $_.RegistryKeyword + '|' + ($_.RegistryValue -join ',') }", ct).ConfigureAwait(false);
        var parts = text.Trim().Split('|');
        return parts.Length == 2 && parts[0].Length > 0 ? (parts[0], parts[1].Length == 0 ? "0" : parts[1]) : null;
    }

    public static Task SetVlanAsync(string adapterName, string keyword, int vlan, CancellationToken ct = default) =>
        PowerShellAsync($"Set-NetAdapterAdvancedProperty -Name {Quote(adapterName)} -RegistryKeyword {Quote(keyword)} -RegistryValue {vlan} -ErrorAction Stop", ct, throwOnError: true);

    // ---- Quick fixes -------------------------------------------------------------------------

    public static Task<string> FlushDnsAsync(CancellationToken ct = default) => RunAsync("ipconfig", ["/flushdns"], ct);

    public static Task<string> RenewAsync(string adapterName, CancellationToken ct = default) => RunAsync("ipconfig", ["/renew", adapterName], ct, 60);

    public static Task<string> RestartAdapterAsync(string adapterName, CancellationToken ct = default) =>
        PowerShellAsync($"Restart-NetAdapter -Name {Quote(adapterName)} -Confirm:$false -ErrorAction Stop", ct, throwOnError: true);

    /// <summary>Winsock and TCP/IP reset; takes effect after a restart.</summary>
    public static async Task ResetStackAsync(CancellationToken ct = default)
    {
        await RunAsync("netsh", ["winsock", "reset"], ct).ConfigureAwait(false);
        await RunAsync("netsh", ["int", "ip", "reset"], ct).ConfigureAwait(false);
    }

    public static string HostsFilePath => Path.Combine(Environment.SystemDirectory, "drivers", "etc", "hosts");

    // ---- Process helpers ---------------------------------------------------------------------

    private static string Quote(string s) => "'" + s.Replace("'", "''") + "'";

    internal static async Task<string> PowerShellAsync(string command, CancellationToken ct, bool throwOnError = false)
    {
        var script = "$ProgressPreference='SilentlyContinue'; " + command;
        var output = await RunAsync("powershell.exe", ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand",
            Convert.ToBase64String(Encoding.Unicode.GetBytes(script))], ct, 60, throwOnError).ConfigureAwait(false);
        return output;
    }

    public static async Task<string> RunAsync(string file, IEnumerable<string> args, CancellationToken ct, int timeoutSeconds = 30, bool throwOnError = false)
    {
        var psi = new ProcessStartInfo(file)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"Couldn't start {file}.");
        var stdout = p.StandardOutput.ReadToEndAsync(ct);
        var stderr = p.StandardError.ReadToEndAsync(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        try { await p.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { try { p.Kill(true); } catch (InvalidOperationException) { } throw new TimeoutException($"{file} took too long."); }
        var err = (await stderr.ConfigureAwait(false)).Trim();
        if (throwOnError && p.ExitCode != 0)
            throw new InvalidOperationException(err.Length > 0 ? err.Split('\n')[0].Trim() : $"{file} failed (exit code {p.ExitCode}).");
        return await stdout.ConfigureAwait(false);
    }
}
