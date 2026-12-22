using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using Netrix.Core.Networking;

namespace Netrix.Discovery.Adapters;

public sealed record TempIpEntry(int InterfaceIndex, string AdapterName, string Address, int PrefixLength);

/// <summary>
/// Adds a temporary second IP to an adapter so devices on another IP series can be
/// opened (e.g. 192.168.100.250/24 next to your own 192.168.1.50). Uses the Windows IP
/// Helper API (needs Administrator) and never touches the adapter's DHCP or main IP.
/// Every address added is recorded so it is removed on exit, or on next start after a crash.
/// </summary>
public sealed partial class TempIpManager
{
    private readonly string _statePath;
    private readonly object _gate = new();
    private readonly List<TempIpEntry> _active = [];

    public TempIpManager(string statePath)
    {
        _statePath = statePath;
        lock (_gate) _active.AddRange(Load());
    }

    public IReadOnlyList<TempIpEntry> Active
    {
        get { lock (_gate) return _active.ToList(); }
    }

    /// <summary>
    /// Picks a free address near the top of <paramref name="subnet"/> (.250, .249 …) that
    /// isn't in <paramref name="inUse"/> and adds it to the adapter.
    /// </summary>
    public TempIpEntry Add(NetworkAdapterInfo adapter, Ipv4Subnet subnet, IReadOnlySet<uint> inUse)
    {
        if (adapter.Subnets.Contains(subnet))
            throw new InvalidOperationException($"{adapter.Name} is already on {subnet}.");

        // Leave .251–.254 for gateways/NVRs. Windows checks on the cable that nobody else has the address;
        // when somebody does, try the next one.
        TempIpEntry? entry = null;
        foreach (var candidate in subnet.Hosts().Reverse().Skip(4).Where(ip => !inUse.Contains(Ipv4Subnet.ToUInt32(ip))).Take(6))
        {
            var attempt = new TempIpEntry(adapter.InterfaceIndex, adapter.Name, candidate.ToString(), subnet.PrefixLength);
            var rc = CreateOrDelete(attempt, create: true);
            if (rc != 0)
                throw new InvalidOperationException($"Windows refused to add {candidate}/{subnet.PrefixLength} to {adapter.Name} (error {rc}).");
            if (!IsDuplicate(attempt)) { entry = attempt; break; }
            CreateOrDelete(attempt, create: false);
        }
        if (entry is null) throw new InvalidOperationException($"No free address found in {subnet}.");

        lock (_gate)
        {
            _active.Add(entry);
            Save();
        }
        return entry;
    }

    public void Remove(TempIpEntry entry)
    {
        CreateOrDelete(entry, create: false); // already gone (adapter unplugged / rebooted) is fine
        lock (_gate)
        {
            _active.Remove(entry);
            Save();
        }
    }

    /// <summary>Removes every temporary IP this app added (call on exit and at start-up).</summary>
    public void RemoveAll()
    {
        foreach (var entry in Active) Remove(entry);
    }

    private List<TempIpEntry> Load()
    {
        try
        {
            return File.Exists(_statePath)
                ? JsonSerializer.Deserialize<List<TempIpEntry>>(File.ReadAllText(_statePath)) ?? []
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_statePath)!);
        File.WriteAllText(_statePath, JsonSerializer.Serialize(_active));
    }

    // ---- IP Helper interop -------------------------------------------------------------
    // MIB_UNICASTIPADDRESS_ROW is 80 bytes; filled by offset to avoid a fragile union layout.
    private const int RowSize = 80;
    private const int OffAddressFamily = 0, OffAddress = 4, OffInterfaceIndex = 40, OffPrefixOrigin = 44,
        OffSuffixOrigin = 48, OffValidLifetime = 52, OffPreferredLifetime = 56, OffPrefixLength = 60, OffSkipAsSource = 61, OffDadState = 64;
    private const ushort AfInet = 2;

    [LibraryImport("iphlpapi.dll")]
    private static partial void InitializeUnicastIpAddressEntry(IntPtr row);

    [LibraryImport("iphlpapi.dll")]
    private static partial int CreateUnicastIpAddressEntry(IntPtr row);

    [LibraryImport("iphlpapi.dll")]
    private static partial int DeleteUnicastIpAddressEntry(IntPtr row);

    [LibraryImport("iphlpapi.dll")]
    private static partial int GetUnicastIpAddressEntry(IntPtr row);

    private const int DadTentative = 1, DadDuplicate = 2;

    /// <summary>Waits (up to 5 s) for Windows' duplicate check of an address just added; true when another device has it.</summary>
    private static bool IsDuplicate(TempIpEntry entry)
    {
        var row = Marshal.AllocHGlobal(RowSize);
        try
        {
            for (var i = 0; i < 25; i++)
            {
                FillRow(row, entry);
                if (GetUnicastIpAddressEntry(row) != 0) return false; // adapter went away; the caller finds out
                var state = Marshal.ReadInt32(row, OffDadState);
                if (state == DadDuplicate) return true;
                if (state != DadTentative) return false;
                Thread.Sleep(200);
            }
            return false;
        }
        finally
        {
            Marshal.FreeHGlobal(row);
        }
    }

    private static void FillRow(IntPtr row, TempIpEntry entry)
    {
        for (var i = 0; i < RowSize; i++) Marshal.WriteByte(row, i, 0);
        InitializeUnicastIpAddressEntry(row);
        Marshal.WriteInt16(row, OffAddressFamily, (short)AfInet);
        var bytes = IPAddress.Parse(entry.Address).GetAddressBytes();
        for (var i = 0; i < 4; i++) Marshal.WriteByte(row, OffAddress + i, bytes[i]);
        Marshal.WriteInt32(row, OffInterfaceIndex, entry.InterfaceIndex);
    }

    private static int CreateOrDelete(TempIpEntry entry, bool create)
    {
        var row = Marshal.AllocHGlobal(RowSize);
        try
        {
            FillRow(row, entry);
            if (create)
            {
                Marshal.WriteInt32(row, OffPrefixOrigin, 1); // IpPrefixOriginManual
                Marshal.WriteInt32(row, OffSuffixOrigin, 1); // IpSuffixOriginManual
                Marshal.WriteInt32(row, OffValidLifetime, unchecked((int)0xFFFFFFFF));
                Marshal.WriteInt32(row, OffPreferredLifetime, unchecked((int)0xFFFFFFFF));
                Marshal.WriteByte(row, OffPrefixLength, (byte)entry.PrefixLength);
                Marshal.WriteByte(row, OffSkipAsSource, 1); // never used as source for normal traffic
                Marshal.WriteInt32(row, OffDadState, DadTentative); // makes Windows check for a duplicate first
                return CreateUnicastIpAddressEntry(row);
            }

            return DeleteUnicastIpAddressEntry(row);
        }
        finally
        {
            Marshal.FreeHGlobal(row);
        }
    }
}
