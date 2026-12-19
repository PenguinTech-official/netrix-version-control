using System.Diagnostics;
using System.Globalization;
using Netrix.Core.Networking;

namespace Netrix.Discovery.Tools;

/// <summary>
/// Applies an <see cref="IpProfile"/> to an adapter with netsh (needs Administrator).
/// The adapter is addressed by interface index, so names with spaces or odd characters don't matter,
/// and arguments are passed as a list, never as one shell string.
/// </summary>
public static class NicConfigurator
{
    /// <summary>The netsh argument lists that apply <paramref name="profile"/>, in order.</summary>
    public static IReadOnlyList<string[]> BuildCommands(int interfaceIndex, IpProfile profile)
    {
        var error = profile.Validate();
        if (error is not null) throw new ArgumentException(error, nameof(profile));

        var name = $"name={interfaceIndex.ToString(CultureInfo.InvariantCulture)}";
        if (profile.UseDhcp)
        {
            return
            [
                ["interface", "ipv4", "set", "address", name, "source=dhcp"],
                ["interface", "ipv4", "set", "dnsservers", name, "source=dhcp"],
            ];
        }

        profile.TryGetHost(out var ip, out var prefix);
        var mask = new Ipv4Subnet(ip, prefix).SubnetMask;
        var gateway = string.IsNullOrWhiteSpace(profile.Gateway) ? "none" : profile.Gateway.Trim();

        List<string[]> commands =
        [
            ["interface", "ipv4", "set", "address", name, "source=static", $"address={ip}", $"mask={mask}", $"gateway={gateway}"],
        ];

        var dns = new[] { profile.Dns1, profile.Dns2 }.Where(d => !string.IsNullOrWhiteSpace(d)).Select(d => d!.Trim()).ToList();
        if (dns.Count == 0)
        {
            commands.Add(["interface", "ipv4", "set", "dnsservers", name, "source=static", "address=none"]);
        }
        else
        {
            commands.Add(["interface", "ipv4", "set", "dnsservers", name, "source=static", $"address={dns[0]}", "register=none", "validate=no"]);
            for (var i = 1; i < dns.Count; i++)
                commands.Add(["interface", "ipv4", "add", "dnsservers", name, $"address={dns[i]}", $"index={i + 1}", "validate=no"]);
        }
        return commands;
    }

    /// <summary>Runs the commands; throws <see cref="InvalidOperationException"/> with netsh's message on failure.</summary>
    public static async Task ApplyAsync(int interfaceIndex, IpProfile profile, CancellationToken ct = default)
    {
        foreach (var args in BuildCommands(interfaceIndex, profile))
        {
            var psi = new ProcessStartInfo("netsh")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);

            using var process = Process.Start(psi) ?? throw new InvalidOperationException("Couldn't start netsh.");
            var stdout = process.StandardOutput.ReadToEndAsync(ct);
            var stderr = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
            var output = ((await stdout) + (await stderr)).Trim();

            // netsh prints "The object already exists" when DHCP is already on; that's success for us.
            if (process.ExitCode != 0 && !output.Contains("already", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(output.Length > 0 ? output : $"netsh failed (exit code {process.ExitCode}).");
        }
    }
}
