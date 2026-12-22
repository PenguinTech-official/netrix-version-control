using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace Netrix.Discovery.Servers;

/// <summary>One log line a device sent.</summary>
public sealed record SyslogMessage(DateTime Received, IPAddress From, string Severity, string Text);

/// <summary>Collects syslog (UDP 514) from switches, firewalls, NVRs and access points while you troubleshoot.</summary>
public sealed partial class SyslogServer : IAsyncDisposable
{
    private static readonly string[] Severities = ["Emergency", "Alert", "Critical", "Error", "Warning", "Notice", "Info", "Debug"];
    private readonly IPAddress _ip;
    private readonly int _port;
    private readonly CancellationTokenSource _cts = new();
    private UdpClient? _udp;
    private Task? _loop;

    public SyslogServer(IPAddress ip, int port = 514)
    {
        _ip = ip;
        _port = port;
    }

    public event Action<SyslogMessage>? Received;
    public event Action<string>? Log;

    public void Start()
    {
        _udp = new UdpClient(new IPEndPoint(_ip, _port));
        _loop = Task.Run(() => LoopAsync(_cts.Token));
        Log?.Invoke($"Syslog server listening on {_ip}:{_port}. Point devices' syslog/remote log setting at this address.");
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        var errors = 0;
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult r;
            try { r = await _udp!.ReceiveAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException ex)
            {
                // A device's "port unreachable" lands here too; only a run of errors means the adapter is gone.
                if (++errors < 20) { await Task.Delay(100, CancellationToken.None).ConfigureAwait(false); continue; }
                Log?.Invoke($"Syslog server stopped: the network adapter isn't available any more ({ex.SocketErrorCode}).");
                break;
            }
            errors = 0;
            Received?.Invoke(Parse(r.Buffer, r.RemoteEndPoint.Address));
        }
    }

    internal static SyslogMessage Parse(byte[] data, IPAddress from)
    {
        var text = Encoding.UTF8.GetString(data).TrimEnd('\0', '\r', '\n');
        var m = Pri().Match(text);
        var severity = "Info";
        if (m.Success && int.TryParse(m.Groups[1].Value, out var pri))
        {
            severity = Severities[pri % 8];
            text = text[m.Length..];
        }
        return new SyslogMessage(DateTime.Now, from, severity, text.Trim());
    }

    [GeneratedRegex(@"^<(\d{1,3})>")]
    private static partial Regex Pri();

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _udp?.Dispose();
        if (_loop is not null) await _loop.ConfigureAwait(false);
        _cts.Dispose();
        Log?.Invoke("Syslog server stopped.");
    }
}
