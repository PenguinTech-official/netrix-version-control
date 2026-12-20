using System.Net;
using System.Text;
using Netrix.Core.Networking;
using Netrix.Discovery.Tools;

namespace Netrix.Discovery.Switches;

/// <summary>Another switch, router or AP the switch sees on a port over LLDP.</summary>
public sealed record LldpNeighbor(string? Name, string? Port, string? ChassisMac, string? Description);

/// <summary>One switch port: link, speed, errors, PoE and the MAC addresses learned on it.</summary>
public sealed record SwitchPort(
    int IfIndex,
    int? BridgePort,
    string Name,
    string? Alias,
    bool Up,
    long? SpeedMbps,
    long Errors,
    bool? PoeDelivering,
    IReadOnlyList<string> Macs,
    LldpNeighbor? Neighbor)
{
    /// <summary>More than a few MACs on one port means another switch or AP is behind it.</summary>
    public bool IsUplink => Neighbor is not null || Macs.Count > 3;
}

public sealed record SwitchReport(
    IPAddress Host,
    string? Name,
    string? Description,
    IReadOnlyList<SwitchPort> Ports,
    double? PoeBudgetWatts,
    double? PoeUsedWatts,
    IReadOnlyList<string> Notes)
{
    /// <summary>Which port a MAC was learned on, preferring access ports over uplinks.</summary>
    public SwitchPort? PortFor(string mac)
    {
        var norm = MacAddressFormat.Normalize(mac);
        var hits = Ports.Where(p => p.Macs.Contains(norm!)).ToList();
        return hits.OrderBy(p => p.IsUplink).ThenBy(p => p.Macs.Count).FirstOrDefault();
    }
}

/// <summary>
/// Reads a managed switch over SNMP (read-only) using the standard MIBs most brands support:
/// IF-MIB for ports, BRIDGE / Q-BRIDGE for the MAC table, LLDP-MIB for neighbours and
/// POWER-ETHERNET-MIB for PoE. Unmanaged switches have no SNMP and can't be read.
/// </summary>
public static class SwitchReader
{
    internal const string SysDescr = "1.3.6.1.2.1.1.1.0", SysName = "1.3.6.1.2.1.1.5.0";
    internal const string IfDescr = "1.3.6.1.2.1.2.2.1.2", IfOperStatus = "1.3.6.1.2.1.2.2.1.8", IfInErrors = "1.3.6.1.2.1.2.2.1.14",
        IfType = "1.3.6.1.2.1.2.2.1.3", IfName = "1.3.6.1.2.1.31.1.1.1.1", IfHighSpeed = "1.3.6.1.2.1.31.1.1.1.15", IfAlias = "1.3.6.1.2.1.31.1.1.1.18";
    internal const string BasePortIfIndex = "1.3.6.1.2.1.17.1.4.1.2", QFdbPort = "1.3.6.1.2.1.17.7.1.2.2.1.2", FdbPort = "1.3.6.1.2.1.17.4.3.1.2";
    internal const string LldpLocPortDesc = "1.0.8802.1.1.2.1.3.7.1.4", LldpRemChassisId = "1.0.8802.1.1.2.1.4.1.1.5",
        LldpRemPortId = "1.0.8802.1.1.2.1.4.1.1.7", LldpRemPortDesc = "1.0.8802.1.1.2.1.4.1.1.8", LldpRemSysName = "1.0.8802.1.1.2.1.4.1.1.9";
    internal const string PoePortDetection = "1.3.6.1.2.1.105.1.1.1.6", PoeMainPower = "1.3.6.1.2.1.105.1.3.1.1.2", PoeMainConsumption = "1.3.6.1.2.1.105.1.3.1.1.4";

    /// <summary>Walks one table; the tests swap this for canned answers.</summary>
    public delegate IAsyncEnumerable<SnmpValue> Walker(string root, CancellationToken ct);

    public static Task<SwitchReport> ReadAsync(IPAddress host, string community, bool v1 = false, CancellationToken ct = default) =>
        ReadAsync(host, (root, c) => Snmp.WalkAsync(host, community, root, v1, 4000, c), ct);

    public static async Task<SwitchReport> ReadAsync(IPAddress host, Walker walk, CancellationToken ct = default)
    {
        var notes = new List<string>();

        async Task<Dictionary<string, string>> Table(string root, bool required = false)
        {
            var map = new Dictionary<string, string>();
            try
            {
                await foreach (var v in walk(root, ct).ConfigureAwait(false))
                    map[v.Oid[(root.Length + 1)..]] = v.Value;
            }
            catch (TimeoutException) when (!required)
            {
            }
            return map;
        }

        var sys = await Table("1.3.6.1.2.1.1", required: true).ConfigureAwait(false);
        var names = await Table(IfName).ConfigureAwait(false);
        var descr = await Table(IfDescr).ConfigureAwait(false);
        var types = await Table(IfType).ConfigureAwait(false);
        var status = await Table(IfOperStatus).ConfigureAwait(false);
        var speed = await Table(IfHighSpeed).ConfigureAwait(false);
        var errors = await Table(IfInErrors).ConfigureAwait(false);
        var alias = await Table(IfAlias).ConfigureAwait(false);
        var basePorts = await Table(BasePortIfIndex).ConfigureAwait(false);

        // MAC table: Q-BRIDGE (per VLAN) first, the older BRIDGE table if that's empty.
        var macsByBridgePort = new Dictionary<int, HashSet<string>>();
        var q = await Table(QFdbPort).ConfigureAwait(false);
        var fdb = q.Count > 0 ? q.ToDictionary(kv => string.Join('.', kv.Key.Split('.').Skip(1)), kv => kv.Value) : await Table(FdbPort).ConfigureAwait(false);
        foreach (var (index, value) in fdb)
        {
            if (!int.TryParse(value, out var bp) || bp == 0) continue;
            if (MacFromIndex(index) is not { } mac) continue;
            (macsByBridgePort.TryGetValue(bp, out var set) ? set : macsByBridgePort[bp] = []).Add(mac);
        }
        if (fdb.Count == 0) notes.Add("The switch didn't share its MAC table (BRIDGE-MIB). Check SNMP is enabled with read access to all views.");

        // LLDP: neighbours by local port number; local port numbers are matched to interfaces by description.
        var lldpLocal = await Table(LldpLocPortDesc).ConfigureAwait(false);
        var remName = await Table(LldpRemSysName).ConfigureAwait(false);
        var remPort = await Table(LldpRemPortId).ConfigureAwait(false);
        var remPortDesc = await Table(LldpRemPortDesc).ConfigureAwait(false);
        var remChassis = await Table(LldpRemChassisId).ConfigureAwait(false);
        var neighbours = new Dictionary<int, LldpNeighbor>();
        foreach (var key in remName.Keys.Concat(remChassis.Keys).Distinct())
        {
            var parts = key.Split('.');
            if (parts.Length < 3 || !int.TryParse(parts[1], out var localPort)) continue;
            neighbours[localPort] = new LldpNeighbor(
                NullIfEmpty(remName.GetValueOrDefault(key)),
                NullIfEmpty(remPortDesc.GetValueOrDefault(key)) ?? NullIfEmpty(Readable(remPort.GetValueOrDefault(key))),
                MacFromValue(remChassis.GetValueOrDefault(key)),
                null);
        }

        // PoE: group.port index; port numbers follow the bridge port numbering on most switches.
        var poe = await Table(PoePortDetection).ConfigureAwait(false);
        var poeByPort = new Dictionary<int, bool>();
        foreach (var (index, value) in poe)
            if (int.TryParse(index.Split('.').Last(), out var p) && int.TryParse(value, out var v)) poeByPort[p] = v == 3; // deliveringPower
        var budget = await Table(PoeMainPower).ConfigureAwait(false);
        var used = await Table(PoeMainConsumption).ConfigureAwait(false);

        var bridgeByIf = new Dictionary<int, int>();
        foreach (var (bp, ifi) in basePorts)
            if (int.TryParse(bp, out var b) && int.TryParse(ifi, out var i)) bridgeByIf[i] = b;

        var ifIndexes = descr.Keys.Concat(names.Keys).Select(k => int.TryParse(k, out var i) ? i : -1).Where(i => i > 0).Distinct().Order();
        var ports = new List<SwitchPort>();
        foreach (var ifi in ifIndexes)
        {
            var key = ifi.ToString();
            // Physical ports only: ethernetCsmacd (6) or gigabitEthernet (117); skip VLAN, loopback, CPU.
            if (types.TryGetValue(key, out var t) && t is not ("6" or "117")) continue;
            int? bp = bridgeByIf.TryGetValue(ifi, out var b) ? b : null;
            var name = NullIfEmpty(names.GetValueOrDefault(key)) ?? descr.GetValueOrDefault(key) ?? $"Port {ifi}";
            var macs = bp is { } p && macsByBridgePort.TryGetValue(p, out var set) ? set.Order().ToList() : [];
            var portDesc = descr.GetValueOrDefault(key);
            var lldpPort = lldpLocal.FirstOrDefault(kv => kv.Value == name || kv.Value == portDesc).Key;
            LldpNeighbor? neighbour = null;
            if (lldpPort is not null && int.TryParse(lldpPort, out var lp)) neighbours.TryGetValue(lp, out neighbour);
            else if (lldpLocal.Count == 0 && bp is { } bpn) neighbours.TryGetValue(bpn, out neighbour);

            ports.Add(new SwitchPort(ifi, bp, name, NullIfEmpty(alias.GetValueOrDefault(key)),
                status.GetValueOrDefault(key) == "1",
                long.TryParse(speed.GetValueOrDefault(key), out var s) && s > 0 ? s : null,
                long.TryParse(errors.GetValueOrDefault(key), out var e) ? e : 0,
                bp is { } pp && poeByPort.TryGetValue(pp, out var d) ? d : null,
                macs, neighbour));
        }

        return new SwitchReport(host,
            NullIfEmpty(sys.GetValueOrDefault("5.0")), NullIfEmpty(sys.GetValueOrDefault("1.0")),
            ports,
            budget.Values.Select(v => double.TryParse(v, out var w) ? w : 0).Sum() is var bw && bw > 0 ? bw : null,
            used.Values.Select(v => double.TryParse(v, out var w) ? w : 0).Sum() is var uw && uw > 0 ? uw : null,
            notes);
    }

    /// <summary>The last six numbers of a MAC-table index are the MAC.</summary>
    internal static string? MacFromIndex(string index)
    {
        var parts = index.Split('.');
        if (parts.Length < 6) return null;
        var bytes = parts[^6..].Select(p => byte.TryParse(p, out var b) ? (byte?)b : null).ToArray();
        return bytes.Any(b => b is null) ? null : MacAddressFormat.Normalize(Convert.ToHexString(bytes.Select(b => b!.Value).ToArray()));
    }

    /// <summary>LLDP chassis ids are usually a MAC, shown as hex by the SNMP client.</summary>
    internal static string? MacFromValue(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        var hex = value.Replace(":", "").Replace("-", "").Replace(" ", "");
        if (hex.Length == 12 && hex.All(Uri.IsHexDigit)) return MacAddressFormat.Normalize(hex);
        if (value.Length == 6) return MacAddressFormat.Normalize(Convert.ToHexString(Encoding.Latin1.GetBytes(value)));
        return null;
    }

    private static string? Readable(string? value) =>
        value is not null && value.Length == 12 && value.All(Uri.IsHexDigit) ? MacAddressFormat.Normalize(value) : value;

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
