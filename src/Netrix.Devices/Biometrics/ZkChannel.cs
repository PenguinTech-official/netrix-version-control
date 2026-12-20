using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Netrix.Devices.Cameras;

namespace Netrix.Devices.Biometrics;

/// <summary>Sends one operation to the zkemkeeper host and returns its result.</summary>
public interface IZkChannel : IDisposable
{
    Task<JsonNode?> CallAsync(string op, JsonObject? args, TimeSpan timeout, CancellationToken ct = default);
}

/// <summary>A failed SDK call, with ZKTeco's error code.</summary>
public sealed class ZkCallException(string message, int code) : Exception(message)
{
    public int Code { get; } = code;
}

/// <summary>
/// Runs Netrix.ZkHelper.exe (32-bit) and talks to it over stdin/stdout. If a call takes too long the
/// helper is killed, so a device that stops answering can't freeze Netrix.
/// </summary>
public sealed class ZkHelperProcess : IZkChannel
{
    private readonly Process _process;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private long _nextId;
    private bool _dead;

    private ZkHelperProcess(Process process) => _process = process;

    public static string DefaultPath => Path.Combine(AppContext.BaseDirectory, "zkhelper", "Netrix.ZkHelper.exe");

    public static ZkHelperProcess Start(string? path = null)
    {
        path ??= DefaultPath;
        if (!File.Exists(path))
            throw new DeviceException("Netrix.ZkHelper.exe is missing from the Netrix folder. Reinstall Netrix.");
        var psi = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(path)!,
        };
        var p = Process.Start(psi) ?? throw new DeviceException("Could not start the ZKTeco helper.");
        p.ErrorDataReceived += (_, _) => { };
        p.BeginErrorReadLine();
        return new ZkHelperProcess(p);
    }

    public async Task<JsonNode?> CallAsync(string op, JsonObject? args, TimeSpan timeout, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_dead || _process.HasExited)
                throw new DeviceException("The connection to the device was closed. Connect again.");
            var id = ++_nextId;
            var request = new JsonObject { ["id"] = id, ["op"] = op, ["args"] = args };
            await _process.StandardInput.WriteLineAsync(request.ToJsonString());
            await _process.StandardInput.FlushAsync(ct);

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            string? line;
            try
            {
                line = await _process.StandardOutput.ReadLineAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                Kill();
                if (ct.IsCancellationRequested) throw;
                throw new DeviceException(
                    $"The device stopped answering after {timeout.TotalSeconds:0} s. Netrix closed the connection; check the network and connect again.");
            }
            if (line is null)
            {
                Kill();
                throw new DeviceException("The ZKTeco SDK stopped unexpectedly. Connect again; if it keeps happening, reinstall the SDK from this page.");
            }
            var reply = JsonNode.Parse(line)!.AsObject();
            if (reply["ok"]?.GetValue<bool>() == true) return reply["result"];
            throw new ZkCallException(reply["error"]?.GetValue<string>() ?? "Unknown error", reply["code"]?.GetValue<int>() ?? 0);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void Kill()
    {
        _dead = true;
        try { _process.Kill(true); } catch { }
    }

    public void Dispose()
    {
        if (!_dead && !_process.HasExited)
        {
            try
            {
                _process.StandardInput.WriteLine("{\"id\":0,\"op\":\"quit\"}");
                if (!_process.WaitForExit(1500)) Kill();
            }
            catch { Kill(); }
        }
        _process.Dispose();
        _gate.Dispose();
    }
}
