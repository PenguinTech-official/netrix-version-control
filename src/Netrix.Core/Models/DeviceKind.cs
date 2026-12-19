namespace Netrix.Core.Models;

/// <summary>What a discovered device is, as far as identification can tell.</summary>
public enum DeviceKind
{
    Unknown = 0,
    IpCamera,
    Nvr,
    Dvr,
    Biometric,
    Firewall,
    Router,
    Switch,
    AccessPoint,
    AlarmPanel,
    IotDevice,
    Computer,
    Printer,
}
