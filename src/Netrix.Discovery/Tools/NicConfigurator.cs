using System.Diagnostics;
using System.Globalization;
using System.Text;
using Netrix.Core.Networking;

namespace Netrix.Discovery.Tools;

/// <summary>
/// Applies an <see cref="IpProfile"/> to an adapter (needs Administrator).
/// <para>
/// Connected adapters are changed with Windows' NetTCPIP cmdlets. An unplugged adapter can't be changed that way:
/// Windows keeps DHCP on and refuses the static address (netsh only half-applies it, which was the
/// "goes static but no IP" bug). For those, the adapter's saved TCP/IP settings are written the way the
/// adapter Properties dialog does, and the adapter is restarted so Windows loads them.
/// </para>
/// Every value in the script is a validated IPv4 address or a number, so nothing typed reaches the shell as free text.
/// </summary>
public static class NicConfigurator
{
    /// <summary>The outcome: whether the adapter has a link right now (otherwise the address goes live once it does).</summary>
    public sealed record Result(bool Connected);

    /// <summary>The PowerShell script that applies <paramref name="profile"/> to the adapter.</summary>
    public static string BuildScript(int interfaceIndex, IpProfile profile)
    {
        var error = profile.Validate();
        if (error is not null) throw new ArgumentException(error, nameof(profile));

        string ip = "", mask = "", gateway = "", prefix = "";
        var dns = new List<string>();
        if (!profile.UseDhcp)
        {
            profile.TryGetHost(out var host, out var len);
            ip = host.ToString();
            prefix = len.ToString(CultureInfo.InvariantCulture);
            mask = new Ipv4Subnet(host, len).SubnetMask.ToString();
            gateway = string.IsNullOrWhiteSpace(profile.Gateway) ? "" : profile.Gateway.Trim();
            dns = [.. new[] { profile.Dns1, profile.Dns2 }.Where(d => !string.IsNullOrWhiteSpace(d)).Select(d => d!.Trim())];
        }
        var dhcp = profile.UseDhcp ? "$true" : "$false";
        var dnsList = string.Join(",", dns.Select(d => $"'{d}'"));

        var sb = new StringBuilder();
        sb.AppendLine("$ErrorActionPreference = 'Stop'");
        sb.AppendLine("$ProgressPreference = 'SilentlyContinue'");
        sb.AppendLine($"$i = {interfaceIndex.ToString(CultureInfo.InvariantCulture)}");
        sb.AppendLine($"$dhcp = {dhcp}; $ip = '{ip}'; $prefix = '{prefix}'; $mask = '{mask}'; $gw = '{gateway}'; $dns = @({dnsList})");
        sb.AppendLine("""
            try {
              $n = Get-NetIPInterface -InterfaceIndex $i -AddressFamily IPv4
              $connected = $n.ConnectionState -eq 'Connected'
              if ($connected) {
                Get-NetRoute -InterfaceIndex $i -AddressFamily IPv4 -DestinationPrefix '0.0.0.0/0' -ErrorAction SilentlyContinue | Remove-NetRoute -Confirm:$false -ErrorAction SilentlyContinue
                if ($dhcp) {
                  Get-NetIPAddress -InterfaceIndex $i -AddressFamily IPv4 -PrefixOrigin Manual -ErrorAction SilentlyContinue | Remove-NetIPAddress -Confirm:$false -ErrorAction SilentlyContinue
                  Set-NetIPInterface -InterfaceIndex $i -AddressFamily IPv4 -Dhcp Enabled
                } else {
                  Set-NetIPInterface -InterfaceIndex $i -AddressFamily IPv4 -Dhcp Disabled
                  Get-NetIPAddress -InterfaceIndex $i -AddressFamily IPv4 -ErrorAction SilentlyContinue | Remove-NetIPAddress -Confirm:$false -ErrorAction SilentlyContinue
                  $a = @{ InterfaceIndex = $i; AddressFamily = 'IPv4'; IPAddress = $ip; PrefixLength = [int]$prefix }
                  if ($gw) { $a.DefaultGateway = $gw }
                  New-NetIPAddress @a | Out-Null
                }
              } else {
                # Unplugged: write the saved settings, then restart the adapter so Windows loads them.
                $g = (Get-NetAdapter -InterfaceIndex $i).InterfaceGuid
                $k = "HKLM:\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\$g"
                if ($dhcp) {
                  Set-ItemProperty $k EnableDHCP 1 -Type DWord
                  Set-ItemProperty $k IPAddress ([string[]]@()) -Type MultiString
                  Set-ItemProperty $k SubnetMask ([string[]]@()) -Type MultiString
                } else {
                  Set-ItemProperty $k EnableDHCP 0 -Type DWord
                  Set-ItemProperty $k IPAddress ([string[]]@($ip)) -Type MultiString
                  Set-ItemProperty $k SubnetMask ([string[]]@($mask)) -Type MultiString
                }
                if ($gw) {
                  Set-ItemProperty $k DefaultGateway ([string[]]@($gw)) -Type MultiString
                  Set-ItemProperty $k DefaultGatewayMetric ([string[]]@('0')) -Type MultiString
                } else {
                  Set-ItemProperty $k DefaultGateway ([string[]]@()) -Type MultiString
                  Set-ItemProperty $k DefaultGatewayMetric ([string[]]@()) -Type MultiString
                }
                Set-ItemProperty $k NameServer ($dns -join ',') -Type String
                Restart-NetAdapter -InputObject (Get-NetAdapter -InterfaceIndex $i) -Confirm:$false
                $n = $null
                for ($t = 0; $t -lt 30 -and -not $n; $t++) {
                  Start-Sleep -Milliseconds 500
                  $n = Get-NetIPInterface -InterfaceIndex $i -AddressFamily IPv4 -ErrorAction SilentlyContinue
                }
                if (-not $n) { throw 'The adapter did not come back after restarting it.' }
                $wantDhcp = if ($dhcp) { 'Enabled' } else { 'Disabled' }
                if ($n.Dhcp -ne $wantDhcp) { throw "Windows left DHCP $($n.Dhcp) on this adapter." }
                if (-not $dhcp -and (Get-ItemProperty $k).IPAddress -notcontains $ip) { throw "Windows did not keep $ip on this adapter." }
                'STATE Disconnected'
                exit 0
              }
              if ($dns.Count -gt 0) { Set-DnsClientServerAddress -InterfaceIndex $i -ServerAddresses $dns }
              else { Set-DnsClientServerAddress -InterfaceIndex $i -ResetServerAddresses }

              # Read back what Windows actually kept.
              $n = Get-NetIPInterface -InterfaceIndex $i -AddressFamily IPv4
              if ($dhcp) {
                if ($n.Dhcp -ne 'Enabled') { throw 'Windows did not turn DHCP back on.' }
              } else {
                if ($n.Dhcp -ne 'Disabled') { throw 'Windows kept DHCP on for this adapter.' }
                $got = Get-NetIPAddress -InterfaceIndex $i -AddressFamily IPv4 -IPAddress $ip -ErrorAction SilentlyContinue
                if (-not $got) { throw "Windows did not keep $ip on this adapter." }
              }
              'STATE ' + $n.ConnectionState
            } catch { 'ERROR ' + $_.Exception.Message; exit 1 }
            """);
        return sb.ToString();
    }

    /// <summary>Applies the profile; throws <see cref="InvalidOperationException"/> with Windows' message on failure.</summary>
    public static async Task<Result> ApplyAsync(int interfaceIndex, IpProfile profile, CancellationToken ct = default)
    {
        var script = BuildScript(interfaceIndex, profile);
        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand",
                     Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) })
            psi.ArgumentList.Add(a);

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Couldn't start PowerShell.");
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct).ConfigureAwait(false);
        var output = (await stdout).Trim();
        var errors = (await stderr).Trim();

        if (process.ExitCode != 0)
        {
            var line = output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("ERROR ", StringComparison.Ordinal))?[6..]
                       ?? (errors.Length > 0 ? errors.Split('\n')[0].Trim() : null);
            throw new InvalidOperationException(line ?? $"PowerShell failed (exit code {process.ExitCode}).");
        }

        return new Result(output.Contains("STATE Connected", StringComparison.OrdinalIgnoreCase));
    }
}
