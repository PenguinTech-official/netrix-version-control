using System.Net;
using System.Runtime.InteropServices;
using Netrix.Core.Networking;

namespace Netrix.Discovery.Native;

/// <summary>Windows IP Helper API: ARP resolution and the ARP cache. No Npcap needed.</summary>
internal static partial class IpHelper
{
    private const int NoError = 0;
    private const int ErrorInsufficientBuffer = 122;

    [LibraryImport("iphlpapi.dll")]
    private static partial int SendARP(uint destIp, uint srcIp, [Out] byte[] macAddr, ref int physicalAddrLen);

    [LibraryImport("iphlpapi.dll")]
    private static partial int GetIpNetTable(IntPtr pIpNetTable, ref int pdwSize, [MarshalAs(UnmanagedType.Bool)] bool bOrder);

    [LibraryImport("iphlpapi.dll")]
    private static partial int GetBestRoute(uint dest, uint source, [Out] uint[] row);

    /// <summary>
    /// True when Windows sends traffic for <paramref name="ip"/> by a route of its own (a VPN, or one added by hand)
    /// and not just to the default gateway.
    /// </summary>
    public static bool HasSpecificRoute(IPAddress ip)
    {
        var row = new uint[14]; // MIB_IPFORWARDROW: destination, mask, …
        return GetBestRoute(ToNetworkOrder(ip), 0, row) == NoError && row[1] != 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MibIpNetRow
    {
        public int dwIndex;
        public int dwPhysAddrLen;
        public byte mac0, mac1, mac2, mac3, mac4, mac5, mac6, mac7;
        public uint dwAddr;
        public int dwType;
    }

    private const int TypeInvalid = 2;

    /// <summary>
    /// Sends an ARP request for <paramref name="target"/> from <paramref name="source"/> and
    /// returns the MAC, or null if nothing answered (~1 s). Only works for on-link addresses.
    /// </summary>
    public static string? ResolveMac(IPAddress target, IPAddress? source)
    {
        var mac = new byte[6];
        var len = mac.Length;
        var dest = ToNetworkOrder(target);
        var src = source is null ? 0u : ToNetworkOrder(source);
        var rc = SendARP(dest, src, mac, ref len);
        return rc == NoError && len == 6 ? MacAddressFormat.Normalize(Convert.ToHexString(mac)) : null;
    }

    [LibraryImport("iphlpapi.dll")]
    private static partial int DeleteIpNetEntry(ref MibIpNetRow row);

    /// <summary>Drops this PC's ARP cache entries for <paramref name="ip"/>, so the next lookup asks the network.</summary>
    public static void ForgetArp(IPAddress ip)
    {
        foreach (var (_, _, index) in ReadArpCache(null).Where(e => e.Ip.Equals(ip)))
        {
            var row = new MibIpNetRow { dwIndex = index, dwAddr = ToNetworkOrder(ip) };
            _ = DeleteIpNetEntry(ref row);
        }
    }

    /// <summary>Current ARP cache entries for one interface (or all when index is null).</summary>
    public static List<(IPAddress Ip, string Mac, int InterfaceIndex)> ReadArpCache(int? interfaceIndex)
    {
        var size = 0;
        var rc = GetIpNetTable(IntPtr.Zero, ref size, false);
        if (rc != ErrorInsufficientBuffer && rc != NoError)
            return [];

        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            rc = GetIpNetTable(buffer, ref size, true);
            if (rc != NoError) return [];

            var count = Marshal.ReadInt32(buffer);
            var rowSize = Marshal.SizeOf<MibIpNetRow>();
            var list = new List<(IPAddress, string, int)>(count);
            for (var i = 0; i < count; i++)
            {
                var row = Marshal.PtrToStructure<MibIpNetRow>(buffer + 4 + i * rowSize);
                if (row.dwType == TypeInvalid || row.dwPhysAddrLen != 6) continue;
                if (interfaceIndex is not null && row.dwIndex != interfaceIndex) continue;

                var macBytes = new[] { row.mac0, row.mac1, row.mac2, row.mac3, row.mac4, row.mac5 };
                if (macBytes.All(b => b == 0) || macBytes.All(b => b == 0xFF)) continue;
                if ((macBytes[0] & 0x01) != 0) continue; // multicast entries

                var ip = new IPAddress(BitConverter.GetBytes(row.dwAddr));
                list.Add((ip, MacAddressFormat.Normalize(Convert.ToHexString(macBytes))!, row.dwIndex));
            }
            return list;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private static uint ToNetworkOrder(IPAddress ip) => BitConverter.ToUInt32(ip.GetAddressBytes(), 0);
}
