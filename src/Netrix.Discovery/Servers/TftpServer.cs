using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Netrix.Discovery.Servers;

/// <summary>
/// A TFTP server for firmware recovery and config backups: cameras, NVRs, switches and phones
/// fetch files from (or send files to) one folder. File names can't leave that folder.
/// Supports the blksize and tsize options, which most recovery loaders use for speed.
/// </summary>
public sealed class TftpServer : IAsyncDisposable
{
    private readonly IPAddress _ip;
    private readonly string _root;
    private readonly bool _allowWrite;
    /// <summary>Largest upload taken; bigger than any device's config or firmware.</summary>
    internal long MaxUpload { get; init; } = 512L * 1024 * 1024;
    private readonly CancellationTokenSource _cts = new();
    private UdpClient? _listener;
    private Task? _loop;

    public TftpServer(IPAddress ip, string root, bool allowWrite)
    {
        _ip = ip;
        _root = Path.GetFullPath(root);
        _allowWrite = allowWrite;
    }

    public event Action<string>? Log;

    public void Start()
    {
        Directory.CreateDirectory(_root);
        _listener = new UdpClient(new IPEndPoint(_ip, 69));
        _loop = Task.Run(() => LoopAsync(_cts.Token));
        Log?.Invoke($"TFTP server started on {_ip}, folder {_root}{(_allowWrite ? " (uploads allowed)" : "")}.");
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        var errors = 0;
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult r;
            try { r = await _listener!.ReceiveAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException ex)
            {
                // A device's "port unreachable" lands here too; only a run of errors means the adapter is gone.
                if (++errors < 20) { await Task.Delay(100, CancellationToken.None).ConfigureAwait(false); continue; }
                Log?.Invoke($"TFTP server stopped: the network adapter isn't available any more ({ex.SocketErrorCode}).");
                break;
            }
            errors = 0;
            _ = Task.Run(() => HandleAsync(r.Buffer, r.RemoteEndPoint, ct), ct);
        }
    }

    /// <summary>Parses a read/write request: opcode, file name, mode and options.</summary>
    internal static (int Op, string File, Dictionary<string, string> Options)? ParseRequest(byte[] p)
    {
        if (p.Length < 4) return null;
        var op = BinaryPrimitives.ReadUInt16BigEndian(p);
        if (op is not (1 or 2)) return null;
        var parts = Encoding.ASCII.GetString(p, 2, p.Length - 2).Split('\0');
        if (parts.Length < 2) return null;
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 2; i + 1 < parts.Length; i += 2)
            if (parts[i].Length > 0) options[parts[i]] = parts[i + 1];
        return (op, parts[0], options);
    }

    /// <summary>The safe local path for a requested name, or null if it tries to leave the folder.</summary>
    internal string? Resolve(string name)
    {
        var clean = name.Replace('\\', '/').TrimStart('/');
        if (clean.Length == 0 || clean.Split('/').Any(s => s is ".." or "")) return null;
        var full = Path.GetFullPath(Path.Combine(_root, clean));
        // A drive root such as D:\ already ends in a separator.
        var root = Path.EndsInDirectorySeparator(_root) ? _root : _root + Path.DirectorySeparatorChar;
        return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? full : null;
    }

    private async Task HandleAsync(byte[] request, IPEndPoint client, CancellationToken ct)
    {
        using var udp = new UdpClient(new IPEndPoint(_ip, 0));
        try
        {
            var req = ParseRequest(request);
            if (req is null) return;
            var (op, file, options) = req.Value;
            var path = Resolve(file);
            if (path is null) { await ErrorAsync(udp, client, 2, "Access violation", ct); Log?.Invoke($"{client.Address} asked for {file}: refused (outside the folder)."); return; }

            var blockSize = options.TryGetValue("blksize", out var bs) && int.TryParse(bs, out var b) ? Math.Clamp(b, 8, 1468) : 512;
            var acked = new Dictionary<string, string>();
            if (options.ContainsKey("blksize")) acked["blksize"] = blockSize.ToString();

            if (op == 1)
            {
                if (!File.Exists(path)) { await ErrorAsync(udp, client, 1, "File not found", ct); Log?.Invoke($"{client.Address} asked for {file}: not in the folder."); return; }
                var data = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
                if (options.ContainsKey("tsize")) acked["tsize"] = data.Length.ToString();
                Log?.Invoke($"{client.Address} is downloading {file} ({data.Length:N0} bytes)…");
                if (acked.Count > 0 && !await SendAndWaitAckAsync(udp, client, Oack(acked), 0, ct)) return;
                for (int block = 1, offset = 0; ; block++, offset += blockSize)
                {
                    var len = Math.Min(blockSize, data.Length - offset);
                    var packet = new byte[4 + len];
                    BinaryPrimitives.WriteUInt16BigEndian(packet, 3);
                    BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), (ushort)block);
                    data.AsSpan(offset, len).CopyTo(packet.AsSpan(4));
                    if (!await SendAndWaitAckAsync(udp, client, packet, (ushort)block, ct)) { Log?.Invoke($"{client.Address} stopped answering during {file}."); return; }
                    if (len < blockSize) break;
                }
                Log?.Invoke($"{client.Address} finished downloading {file}.");
            }
            else
            {
                if (!_allowWrite) { await ErrorAsync(udp, client, 2, "Uploads are off", ct); Log?.Invoke($"{client.Address} tried to upload {file}: uploads are off."); return; }
                Log?.Invoke($"{client.Address} is uploading {file}…");
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                var partial = $"{path}.{Guid.NewGuid():N}.part";
                try
                {
                    long size;
                    await using (var output = File.Create(partial))
                    {
                        if (!await ReceiveAsync(output)) return;
                        size = output.Length;
                    }
                    // Never lose a config backup to a device that sends the same name again.
                    if (File.Exists(path))
                    {
                        var kept = $"{path}.{DateTime.Now:yyyyMMdd-HHmmss-fff}.old";
                        File.Move(path, kept);
                        Log?.Invoke($"Kept the earlier {file} as {Path.GetFileName(kept)}.");
                    }
                    File.Move(partial, path);
                    Log?.Invoke($"Saved {file} from {client.Address} ({size:N0} bytes).");
                }
                finally { File.Delete(partial); }

                async Task<bool> ReceiveAsync(Stream output)
                {
                    var first = acked.Count > 0 ? Oack(acked) : Ack(0);
                    ushort expected = 1;
                    var reply = first;
                    while (true)
                    {
                        var data = await ExchangeAsync(udp, client, reply, p => BinaryPrimitives.ReadUInt16BigEndian(p) == 3 && BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(2)) == expected, ct);
                        if (data is null) { Log?.Invoke($"{client.Address} stopped sending {file}."); return false; }
                        if (output.Length + data.Length > MaxUpload)
                        {
                            await ErrorAsync(udp, client, 3, "File too large", ct);
                            Log?.Invoke($"{client.Address} sent more than {MaxUpload / 1048576} MB for {file}: stopped.");
                            return false;
                        }
                        await output.WriteAsync(data.AsMemory(4), ct);
                        reply = Ack(expected);
                        if (data.Length - 4 < blockSize) { await udp.SendAsync(reply, client, ct); break; }
                        expected++;
                    }
                    return true;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or UnauthorizedAccessException)
        {
            Log?.Invoke($"Transfer with {client.Address} failed: {ex.Message}");
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static byte[] Ack(ushort block)
    {
        var p = new byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(p, 4);
        BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(2), block);
        return p;
    }

    private static byte[] Oack(Dictionary<string, string> options) =>
        [0, 6, .. options.SelectMany(o => Encoding.ASCII.GetBytes($"{o.Key}\0{o.Value}\0"))];

    private static Task ErrorAsync(UdpClient udp, IPEndPoint to, ushort code, string message, CancellationToken ct)
    {
        byte[] p = [0, 5, (byte)(code >> 8), (byte)code, .. Encoding.ASCII.GetBytes(message), 0];
        return udp.SendAsync(p, to, ct).AsTask();
    }

    private static async Task<bool> SendAndWaitAckAsync(UdpClient udp, IPEndPoint client, byte[] packet, ushort block, CancellationToken ct) =>
        await ExchangeAsync(udp, client, packet, p => BinaryPrimitives.ReadUInt16BigEndian(p) == 4 && BinaryPrimitives.ReadUInt16BigEndian(p.AsSpan(2)) == block, ct) is not null;

    /// <summary>Sends a packet and waits for the matching answer, resending up to five times.</summary>
    private static async Task<byte[]?> ExchangeAsync(UdpClient udp, IPEndPoint client, byte[] packet, Func<byte[], bool> isAnswer, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            await udp.SendAsync(packet, client, ct).ConfigureAwait(false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(2000);
            try
            {
                while (true)
                {
                    var r = await udp.ReceiveAsync(timeout.Token).ConfigureAwait(false);
                    if (r.Buffer.Length >= 4 && r.RemoteEndPoint.Address.Equals(client.Address))
                    {
                        if (BinaryPrimitives.ReadUInt16BigEndian(r.Buffer) == 5) return null; // client error
                        if (isAnswer(r.Buffer)) return r.Buffer;
                    }
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
            }
        }
        return null;
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener?.Dispose();
        if (_loop is not null) await _loop.ConfigureAwait(false);
        _cts.Dispose();
        Log?.Invoke("TFTP server stopped.");
    }
}
