using System.Security.Principal;

namespace Netrix.App.Services;

/// <summary>
/// Netrix needs Administrator rights for packet capture, ARP probing and adding
/// temporary IPs to adapters. The app manifest requests elevation; this is the
/// runtime check in case the manifest is bypassed (e.g. started from a debugger).
/// </summary>
public static class Elevation
{
    public static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }
}
