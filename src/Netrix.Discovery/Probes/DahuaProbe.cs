using System.Buffers.Binary;
using System.Net;
using System.Text;
using System.Text.Json;
using Netrix.Core.Models;
using Netrix.Core.Networking;
using Netrix.Discovery.Model;

namespace Netrix.Discovery.Probes;

/// <summary>
/// Dahua device discovery ("DHDiscover.search"), also answered by CP Plus and other
/// Dahua OEMs. Replies arrive from any IP series.
/// </summary>
/// <remarks>Packet layout written from protocol observation; verify against real CP Plus units.</remarks>
public sealed class DahuaProbe : IScanProbe
{
    private const int Port = 37810;
    private static readonly IPAddress GroupAddress = IPAddress.Parse("239.255.255.251");

    public string Name => "Dahua / CP Plus discovery";

    public async Task RunAsync(ScanContext context, CancellationToken ct)
    {
        var local = context.Options.Adapter.PrimaryAddress;
        if (local is null) return;

        context.Status("Dahua / CP Plus discovery…");
        try
        {
            await MulticastListener.ListenAsync(local, Port, false, GroupAddress,
                [new IPEndPoint(GroupAddress, Port), new IPEndPoint(IPAddress.Broadcast, Port)],
                BuildRequest(), context.Options.ListenDuration,
                (from, data) =>
                {
                    var obs = Parse(data, from.Address);
                    if (obs is not null) context.Report(obs);
                }, ct).ConfigureAwait(false);
        }
        catch (System.Net.Sockets.SocketException ex)
        {
            context.Warn($"Dahua discovery unavailable (port {Port} busy? is ConfigTool open?): {ex.Message}");
        }
    }

    /// <summary>32-byte "DHIP" header followed by a JSON body.</summary>
    /// <summary>"Init": false (or 0 / "false" on some firmware) means the device has no admin password yet.</summary>
    internal static bool NotInitialised(JsonElement info) =>
        info.TryGetProperty("Init", out var init) && init.ValueKind switch
        {
            JsonValueKind.False => true,
            JsonValueKind.Number => init.TryGetInt32(out var n) && n == 0,
            JsonValueKind.String => init.GetString() is "false" or "0",
            _ => false,
        };

    internal static byte[] BuildRequest()
    {
        var json = Encoding.UTF8.GetBytes("""{"method":"DHDiscover.search","params":{"mac":"","uni":1}}""" + "\n");
        var packet = new byte[32 + json.Length];
        var h = packet.AsSpan();
        BinaryPrimitives.WriteUInt32LittleEndian(h[0..], 0x20);
        "DHIP"u8.CopyTo(h[4..]);
        BinaryPrimitives.WriteUInt32LittleEndian(h[16..], (uint)json.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(h[24..], (uint)json.Length);
        json.CopyTo(h[32..]);
        return packet;
    }

    internal static Observation? Parse(byte[] data, IPAddress sender)
    {
        var start = Array.IndexOf(data, (byte)'{');
        if (start < 0) return null;

        JsonDocument doc;
        try { doc = JsonDocument.Parse(data.AsMemory(start).TrimEnd((byte)0)); }
        catch (JsonException) { return null; }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.TryGetProperty("method", out var method) && method.GetString() == "DHDiscover.search")
                return null; // our own request looped back

            if (!root.TryGetProperty("params", out var p) || !p.TryGetProperty("deviceInfo", out var info))
                return null;

            string? S(JsonElement e, string name) =>
                e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                    ? (v.GetString() is { Length: > 0 } s ? s : null)
                    : null;

            var ip = sender;
            IPAddress? mask = null, gateway = null;
            if (info.TryGetProperty("IPv4Address", out var v4))
            {
                if (IPAddress.TryParse(S(v4, "IPAddress"), out var reported)) ip = reported;
                IPAddress.TryParse(S(v4, "SubnetMask"), out mask);
                IPAddress.TryParse(S(v4, "DefaultGateway"), out gateway);
            }

            var model = S(info, "DeviceType") ?? S(info, "DeviceClass");
            var vendor = S(info, "Vendor");
            var deviceClass = (S(info, "DeviceClass") ?? model ?? "").ToUpperInvariant();
            var kind = deviceClass switch
            {
                var c when c.Contains("NVR") => DeviceKind.Nvr,
                var c when c.Contains("XVR") || c.Contains("HCVR") || c.Contains("DVR") => DeviceKind.Dvr,
                var c when c.Contains("VTO") || c.Contains("ASI") || c.Contains("ASA") => DeviceKind.Biometric,
                _ => DeviceKind.IpCamera,
            };

            return new Observation(ip, DiscoverySource.DahuaDiscovery)
            {
                Mac = MacAddressFormat.Normalize(S(info, "Mac")),
                Brand = vendor ?? "Dahua",
                Model = model,
                // Field names differ between firmware versions.
                SerialNumber = S(info, "SerialNo") ?? S(info, "SerialNumber") ?? S(info, "DeviceSN") ?? S(info, "SN") ?? S(info, "sn"),
                Firmware = S(info, "Version"),
                Kind = kind,
                ReportedMask = mask,
                ReportedGateway = gateway,
                Note = NotInitialised(info) ? "Not initialised" : null,
            };
        }
    }
}

file static class MemoryExtensions
{
    public static ReadOnlyMemory<byte> TrimEnd(this ReadOnlyMemory<byte> memory, byte value)
    {
        var span = memory.Span;
        var end = span.Length;
        while (end > 0 && (span[end - 1] == value || span[end - 1] == (byte)'\n' || span[end - 1] == (byte)'\r')) end--;
        return memory[..end];
    }

    public static ReadOnlyMemory<byte> TrimEnd(this Memory<byte> memory, byte value) => ((ReadOnlyMemory<byte>)memory).TrimEnd(value);
}
