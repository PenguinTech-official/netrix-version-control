using System.Net.Sockets;
using System.Text;
using Netrix.Devices.Cameras;

namespace Netrix.Devices.Alarm.Texecom;

/// <summary>
/// Texecom Premier Elite (firmware v4+) over the Texecom Connect protocol, through a SmartCom / ComIP.
/// Frames are 't', type ('C' command, 'R' response, 'M' panel message), total length, sequence, body, CRC-8.
/// The SmartCom / ComIP accepts one client at a time, and the panel drops idle sessions after about a minute.
/// </summary>
public sealed class TexecomPanel : IAsyncDisposable
{
    public const int DefaultPort = 10001;

    internal const byte Ack = 0x06, Nak = 0x15;

    internal static class Cmd
    {
        public const byte Login = 1, GetZoneState = 2, GetZoneDetails = 3, ArmAreas = 6, DisarmAreas = 8, ResetAreas = 9,
            GetAreaFlags = 11, GetLcd = 13, GetLogPointer = 15, GetLogEvents = 16, GetPanelId = 22, GetDateTime = 23, SetDateTime = 24,
            GetSystemPower = 25, GetAreaDetails = 35, SetEventMessages = 37;
    }

    private readonly TcpClient _tcp;
    private readonly NetworkStream _stream;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _life = new();
    private readonly Task _reader;
    private readonly Timer _keepAlive;
    private TaskCompletionSource<byte[]>? _pending;
    private byte _pendingSeq;
    private byte _seq;
    private byte? _lastMessageSeq;
    private long _lastSend = Environment.TickCount64;
    private int _closed;

    /// <summary>Command timeout and retries; tests shorten these.</summary>
    internal TimeSpan CommandTimeout { get; set; } = TimeSpan.FromSeconds(2);

    public PanelIdentity Identity { get; private set; } = PanelIdentity.Parse("");

    /// <summary>Raised on a background thread when a zone changes (zone number, new state).</summary>
    public event Action<int, ZoneState>? ZoneChanged;

    public event Action<AreaEvent>? AreaChanged;
    public event Action<TexecomLogEntry>? LogReceived;

    /// <summary>Raised once when the panel or network ends the session; the text says why.</summary>
    public event Action<string>? Disconnected;

    private TexecomPanel(TcpClient tcp)
    {
        _tcp = tcp;
        _stream = tcp.GetStream();
        _reader = Task.Run(ReadLoopAsync);
        _keepAlive = new Timer(_ => _ = KeepAliveAsync(), null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
    }

    /// <summary>Connects, logs in with the UDL password and reads the panel identity.</summary>
    public static async Task<TexecomPanel> ConnectAsync(string host, int port, string udlPassword, CancellationToken ct = default,
        TimeSpan? loginDelay = null)
    {
        if (string.IsNullOrEmpty(udlPassword)) throw new DeviceException("Enter the panel's UDL password (set in Wintex; factory default 1234).");
        var tcp = new TcpClient { NoDelay = true };
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(6));
            await tcp.ConnectAsync(host, port, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            tcp.Dispose();
            var refused = ex is SocketException { SocketErrorCode: SocketError.ConnectionRefused };
            throw new DeviceException(refused
                ? $"{host} refused port {port}. Check the SmartCom / ComIP port in Wintex (usually 10001), and that no other app (Wintex, Home Assistant) is connected to it."
                : $"No answer from {host}:{port}. Check the SmartCom / ComIP is powered and on this network.", ex);
        }

        var panel = new TexecomPanel(tcp);
        try
        {
            // The panel ignores a login sent straight after the TCP connect.
            await Task.Delay(loginDelay ?? TimeSpan.FromMilliseconds(600), ct).ConfigureAwait(false);
            var reply = await panel.CommandAsync(Cmd.Login, Encoding.ASCII.GetBytes(udlPassword), ct).ConfigureAwait(false);
            if (reply is not [Ack])
                throw new DeviceException("The panel refused the login. Check the UDL password (Wintex), and that the panel is a Premier Elite on firmware V4 or later.",
                    isAuthFailure: true);
            panel.Identity = PanelIdentity.Parse(Text(await panel.CommandAsync(Cmd.GetPanelId, [], ct).ConfigureAwait(false)));
            await panel.ExpectAckAsync(Cmd.SetEventMessages, [0x3E, 0x00], "turn on live events", ct).ConfigureAwait(false);
            return panel;
        }
        catch
        {
            await panel.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    // ---- Reads ---------------------------------------------------------------------------

    public async Task<ZoneInfo> GetZoneAsync(int zone, CancellationToken ct = default)
    {
        var r = await CommandAsync(Cmd.GetZoneDetails, ZoneNumber(zone), ct).ConfigureAwait(false);
        return ParseZone(zone, r);
    }

    internal static ZoneInfo ParseZone(int zone, byte[] r)
    {
        var (areas, textAt) = r.Length switch
        {
            34 => ((ulong)r[1], 2),
            35 => (BitConverter.ToUInt16(r, 1), 3),
            41 => (BitConverter.ToUInt64(r, 1), 9),
            _ => throw new DeviceException($"Unexpected zone {zone} details from the panel ({r.Length} bytes)."),
        };
        return new ZoneInfo(zone, r[0], Text(r[textAt..]), areas);
    }

    /// <summary>Live state of zones start..start+count-1 (one byte each).</summary>
    public async Task<ZoneState[]> GetZoneStatesAsync(int start, int count, CancellationToken ct = default)
    {
        var result = new List<ZoneState>(count);
        while (count > 0)
        {
            var n = Math.Min(count, 64);
            var args = ZoneNumber(start).Append((byte)n).ToArray();
            var r = await CommandAsync(Cmd.GetZoneState, args, ct).ConfigureAwait(false);
            if (r.Length != n) throw new DeviceException($"The panel returned {r.Length} zone states instead of {n}.");
            result.AddRange(r.Select(b => new ZoneState(b)));
            start += n;
            count -= n;
        }
        return result.ToArray();
    }

    public async Task<AreaInfo> GetAreaAsync(int area, CancellationToken ct = default)
    {
        var r = await CommandAsync(Cmd.GetAreaDetails, [(byte)area], ct).ConfigureAwait(false);
        if (r.Length < 25) throw new DeviceException($"Unexpected area {area} details from the panel.");
        return new AreaInfo(area, Text(r[1..17]), BitConverter.ToUInt16(r, 17), BitConverter.ToUInt16(r, 19), BitConverter.ToUInt16(r, 21));
    }

    /// <summary>Area states from the area flags (alarm, entry, exit, armed, full, part).</summary>
    public async Task<AreaCondition[]> GetAreaStatesAsync(CancellationToken ct = default)
    {
        var w = Identity.AreaBitmapBytes;
        var alarm = await CommandAsync(Cmd.GetAreaFlags, [0, 1], ct).ConfigureAwait(false);
        var flags = await CommandAsync(Cmd.GetAreaFlags, [16, 8], ct).ConfigureAwait(false); // 16..23
        if (alarm.Length < w || flags.Length < w * 8) throw new DeviceException("Unexpected area flags from the panel.");
        ulong Flag(byte[] src, int index) => Bitmap(src.AsSpan(index * w, w));
        var (inAlarm, entry, exit, armed, full, part) = (Flag(alarm, 0), Flag(flags, 1), Flag(flags, 3), Flag(flags, 5), Flag(flags, 6), Flag(flags, 7));
        var states = new AreaCondition[Identity.Areas];
        for (var a = 0; a < states.Length; a++)
        {
            var bit = 1UL << a;
            states[a] = (inAlarm & bit) != 0 ? AreaCondition.InAlarm
                : (exit & bit) != 0 ? AreaCondition.InExit
                : (entry & bit) != 0 ? AreaCondition.InEntry
                : (part & bit) != 0 ? AreaCondition.PartArmed
                : (full & bit) != 0 || (armed & bit) != 0 ? AreaCondition.Armed
                : AreaCondition.Disarmed;
        }
        return states;
    }

    public async Task<DateTime> GetClockAsync(CancellationToken ct = default)
    {
        var r = await CommandAsync(Cmd.GetDateTime, [], ct).ConfigureAwait(false);
        if (r.Length < 6) throw new DeviceException("Unexpected clock reply from the panel.");
        try { return new DateTime(2000 + r[2], r[1], r[0], r[3], r[4], r[5]); }
        catch (ArgumentOutOfRangeException) { throw new DeviceException("The panel's clock isn't set."); }
    }

    public Task SetClockAsync(DateTime t, CancellationToken ct = default) =>
        ExpectAckAsync(Cmd.SetDateTime, [(byte)t.Day, (byte)t.Month, (byte)(t.Year - 2000), (byte)t.Hour, (byte)t.Minute, (byte)t.Second], "set the clock", ct);

    public async Task<PanelPower> GetPowerAsync(CancellationToken ct = default)
    {
        var r = await CommandAsync(Cmd.GetSystemPower, [], ct).ConfigureAwait(false);
        if (r.Length < 5) throw new DeviceException("Unexpected power reply from the panel.");
        return new PanelPower(Math.Round(13.7 + (r[1] - r[0]) * 0.070, 2), Math.Round(13.7 + (r[2] - r[0]) * 0.070, 2), r[3] * 9, r[4] * 9);
    }

    public async Task<string> GetLcdAsync(CancellationToken ct = default) =>
        Text(await CommandAsync(Cmd.GetLcd, [], ct).ConfigureAwait(false));

    /// <summary>The newest <paramref name="count"/> entries of the stored event log, newest first.</summary>
    public async Task<IReadOnlyList<TexecomLogEntry>> GetLogAsync(int count, CancellationToken ct = default)
    {
        var capacity = Identity.LogCapacity;
        if (capacity == 0) throw new NotSupportedException($"Reading the stored log isn't supported on the {Identity.Model}. New events still show live.");
        var p = await CommandAsync(Cmd.GetLogPointer, [], ct).ConfigureAwait(false);
        if (p.Length < 2) throw new DeviceException("Unexpected log pointer from the panel.");
        var next = BitConverter.ToUInt16(p, 0);
        count = Math.Min(count, capacity);
        var size = Identity.LogEntryBytes;
        var entries = new List<TexecomLogEntry>();
        var index = ((next - count) % capacity + capacity) % capacity;
        var left = count;
        while (left > 0)
        {
            var n = Math.Min(Math.Min(left, 5), capacity - index);
            var r = await CommandAsync(Cmd.GetLogEvents, [(byte)index, (byte)(index >> 8), (byte)n], ct).ConfigureAwait(false);
            if (r.Length == 1) throw new DeviceException("The panel refused to read its log (it may be busy). Try again in a moment.");
            for (var i = 0; i + size <= r.Length; i += size)
                if (ParseLog(r.AsSpan(i, size)) is { } e) entries.Add(e);
            index = (index + n) % capacity;
            left -= n;
        }
        entries.Reverse();
        return entries;
    }

    // ---- Control -------------------------------------------------------------------------

    /// <summary>Arms areas: <paramref name="mode"/> 0 = full, 1-3 = part arm 1-3.</summary>
    public Task ArmAsync(IEnumerable<int> areas, int mode, CancellationToken ct = default)
    {
        if (mode is < 0 or > 3) throw new ArgumentOutOfRangeException(nameof(mode));
        return ExpectAckAsync(Cmd.ArmAreas, [(byte)mode, .. AreaBitmap(areas)], "arm (a zone may be open or a fault present)", ct);
    }

    public Task DisarmAsync(IEnumerable<int> areas, CancellationToken ct = default) =>
        ExpectAckAsync(Cmd.DisarmAreas, AreaBitmap(areas), "disarm", ct);

    public Task ResetAsync(IEnumerable<int> areas, CancellationToken ct = default) =>
        ExpectAckAsync(Cmd.ResetAreas, AreaBitmap(areas), "reset (an engineer reset may be needed)", ct);

    internal byte[] AreaBitmap(IEnumerable<int> areas)
    {
        ulong bits = 0;
        foreach (var a in areas)
        {
            if (a < 1 || a > Identity.Areas) throw new ArgumentOutOfRangeException(nameof(areas), $"Area {a} doesn't exist on the {Identity.Model}.");
            bits |= 1UL << (a - 1);
        }
        return BitConverter.GetBytes(bits)[..Identity.AreaBitmapBytes];
    }

    private byte[] ZoneNumber(int zone) => Identity.WideZoneNumbers ? [(byte)zone, (byte)(zone >> 8)] : [(byte)zone];

    // ---- Protocol ------------------------------------------------------------------------

    internal static byte Crc8(ReadOnlySpan<byte> data)
    {
        byte crc = 0xFF;
        foreach (var b in data)
        {
            crc ^= b;
            for (var i = 0; i < 8; i++) crc = (crc & 0x80) != 0 ? (byte)((crc << 1) ^ 0x85) : (byte)(crc << 1);
        }
        return crc;
    }

    internal static byte[] Frame(byte type, byte seq, ReadOnlySpan<byte> body)
    {
        var frame = new byte[body.Length + 5];
        frame[0] = (byte)'t';
        frame[1] = type;
        frame[2] = (byte)frame.Length;
        frame[3] = seq;
        body.CopyTo(frame.AsSpan(4));
        frame[^1] = Crc8(frame.AsSpan(0, frame.Length - 1));
        return frame;
    }

    private async Task ExpectAckAsync(byte cmd, byte[] args, string what, CancellationToken ct)
    {
        var r = await CommandAsync(cmd, args, ct).ConfigureAwait(false);
        if (r is not [Ack]) throw new DeviceException($"The panel refused to {what}.");
    }

    /// <summary>Sends a command and returns the reply body after the echoed command byte. Retries twice on timeout.</summary>
    internal async Task<byte[]> CommandAsync(byte cmd, byte[] args, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var seq = ++_seq;
            var frame = Frame((byte)'C', seq, [cmd, .. args]);
            for (var attempt = 0; ; attempt++)
            {
                if (_closed != 0) throw new DeviceException("The panel connection is closed. Connect again.");
                var tcs = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
                _pendingSeq = seq;
                Volatile.Write(ref _pending, tcs);
                try
                {
                    await _stream.WriteAsync(frame, ct).ConfigureAwait(false);
                }
                catch (IOException ex)
                {
                    throw new DeviceException("Lost the connection to the panel. Connect again.", ex);
                }
                _lastSend = Environment.TickCount64;
                var done = await Task.WhenAny(tcs.Task, Task.Delay(CommandTimeout, ct)).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (done == tcs.Task)
                {
                    var body = await tcs.Task.ConfigureAwait(false);
                    if (body.Length == 0 || body[0] != cmd) throw new DeviceException("The panel answered a different command.");
                    return body[1..];
                }
                if (attempt == 2) throw new DeviceException("The panel stopped answering. Connect again.");
            }
        }
        finally
        {
            Volatile.Write(ref _pending, null);
            _gate.Release();
        }
    }

    private async Task ReadLoopAsync()
    {
        var reason = "The panel closed the connection.";
        try
        {
            var header = new byte[4];
            while (!_life.IsCancellationRequested)
            {
                await _stream.ReadExactlyAsync(header.AsMemory(0, 1), _life.Token).ConfigureAwait(false);
                if (header[0] == (byte)'+')
                {
                    reason = "The panel ended the session (it was idle, an alarm started, or another app took the connection).";
                    break;
                }
                if (header[0] != (byte)'t') continue; // resync on noise
                await _stream.ReadExactlyAsync(header.AsMemory(1, 3), _life.Token).ConfigureAwait(false);
                var length = header[2];
                if (length < 5) continue;
                var rest = new byte[length - 4];
                await _stream.ReadExactlyAsync(rest, _life.Token).ConfigureAwait(false);
                byte[] frame = [.. header, .. rest];
                if (Crc8(frame.AsSpan(0, frame.Length - 1)) != frame[^1]) continue;
                var body = frame[4..^1];
                if (header[1] == (byte)'R')
                {
                    if (Volatile.Read(ref _pending) is { } p && header[3] == _pendingSeq) p.TrySetResult(body);
                }
                else if (header[1] == (byte)'M')
                {
                    if (_lastMessageSeq == header[3]) continue; // repeated message
                    _lastMessageSeq = header[3];
                    Dispatch(body);
                }
            }
        }
        catch (OperationCanceledException) when (_life.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex) when (ex is IOException or EndOfStreamException or ObjectDisposedException or SocketException)
        {
            if (_life.IsCancellationRequested) return;
        }
        Close(reason);
    }

    internal void Dispatch(byte[] m)
    {
        if (m.Length < 2) return;
        var data = m.AsSpan(1);
        switch (m[0])
        {
            case 1 when data.Length == 2:
                ZoneChanged?.Invoke(data[0], new ZoneState(data[1]));
                break;
            case 1 when data.Length == 3:
                ZoneChanged?.Invoke(data[0] | data[1] << 8, new ZoneState(data[2]));
                break;
            case 2 when data.Length >= 2:
                AreaChanged?.Invoke(new AreaEvent(data[0], AreaFromCode(data[1]))); // area numbers are 1-based
                break;
            case 5 when ParseLog(data) is { } entry:
                LogReceived?.Invoke(entry);
                break;
        }
    }

    internal static AreaCondition AreaFromCode(byte code) => code switch
    {
        0 => AreaCondition.Disarmed,
        1 => AreaCondition.InExit,
        2 => AreaCondition.InEntry,
        3 => AreaCondition.Armed,
        4 => AreaCondition.PartArmed,
        5 => AreaCondition.InAlarm,
        6 => AreaCondition.PartArmed1,
        7 => AreaCondition.PartArmed2,
        8 => AreaCondition.PartArmed3,
        _ => AreaCondition.Unknown,
    };

    internal static TexecomLogEntry? ParseLog(ReadOnlySpan<byte> d)
    {
        int parameter;
        ulong areas;
        uint stamp;
        switch (d.Length)
        {
            case 8:
                (parameter, areas, stamp) = (d[2], d[3], BitConverter.ToUInt32(d[4..8]));
                break;
            case 9:
                (parameter, areas, stamp) = (d[2], (ulong)(d[3] | d[8] << 8), BitConverter.ToUInt32(d[4..8]));
                break;
            case 10:
                (parameter, areas, stamp) = (d[2] | d[3] << 8, (ulong)(d[4] | d[5] << 8), BitConverter.ToUInt32(d[6..10]));
                break;
            default:
                return null;
        }
        var time = DateTime.MinValue;
        try
        {
            time = new DateTime(2000 + (int)(stamp >> 26), (int)(stamp >> 12 & 0x0F), (int)(stamp >> 21 & 0x1F),
                (int)(stamp >> 16 & 0x1F), (int)(stamp >> 6 & 0x3F), (int)(stamp & 0x3F));
        }
        catch (ArgumentOutOfRangeException)
        {
            // Unset clock or empty slot.
        }
        return new TexecomLogEntry(d[0], d[1] & 0x3F, parameter, areas, time, (d[1] & 0x80) != 0);
    }

    internal static string Text(ReadOnlySpan<byte> bytes)
    {
        var s = Encoding.Latin1.GetString(bytes).Replace('\0', ' ');
        return string.Join(' ', s.Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private static ulong Bitmap(ReadOnlySpan<byte> b)
    {
        ulong v = 0;
        for (var i = 0; i < b.Length && i < 8; i++) v |= (ulong)b[i] << (8 * i);
        return v;
    }

    /// <summary>Keeps the session alive: the panel hangs up after about 60 s without a command.</summary>
    private async Task KeepAliveAsync()
    {
        if (_closed != 0 || Environment.TickCount64 - _lastSend < 25_000 || _gate.CurrentCount == 0) return;
        try { await CommandAsync(Cmd.GetDateTime, [], _life.Token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is DeviceException or OperationCanceledException or ObjectDisposedException)
        {
            // The reader reports a real disconnect.
        }
    }

    private void Close(string reason)
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0) return;
        Volatile.Read(ref _pending)?.TrySetException(new DeviceException(reason + " Connect again."));
        Disconnected?.Invoke(reason);
    }

    public async ValueTask DisposeAsync()
    {
        Interlocked.Exchange(ref _closed, 1);
        await _keepAlive.DisposeAsync().ConfigureAwait(false);
        _life.Cancel();
        _tcp.Dispose();
        try { await _reader.ConfigureAwait(false); } catch { /* closing */ }
        _life.Dispose();
    }
}
