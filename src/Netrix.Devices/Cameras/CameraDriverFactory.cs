using Netrix.Core.Brands;
using Netrix.Devices.Cameras.Dahua;
using Netrix.Devices.Cameras.Hikvision;
using Netrix.Devices.Cameras.Onvif;

namespace Netrix.Devices.Cameras;

public static class CameraDriverFactory
{
    /// <summary>
    /// Connects with the right driver. A known family is used directly; otherwise native APIs are tried
    /// before ONVIF. Probing stops at the first wrong-password answer so the account doesn't get locked.
    /// </summary>
    public static async Task<(ICameraDriver Driver, CameraInfo Info)> ConnectAsync(
        DeviceEndpoint endpoint, BrandFamily hint, Func<DeviceEndpoint, HttpMessageHandler?>? handlerFactory = null, CancellationToken ct = default)
    {
        var order = hint switch
        {
            BrandFamily.Hikvision => new[] { BrandFamily.Hikvision, BrandFamily.Onvif },
            BrandFamily.Dahua => [BrandFamily.Dahua, BrandFamily.Onvif],
            _ => [BrandFamily.Hikvision, BrandFamily.Dahua, BrandFamily.Onvif],
        };

        var errors = new List<string>();
        foreach (var family in order)
        {
            var driver = Create(family, endpoint, handlerFactory?.Invoke(endpoint));
            try
            {
                var info = await driver.GetInfoAsync(ct).ConfigureAwait(false);
                return (driver, info);
            }
            catch (DeviceException ex) when (!ex.IsAuthFailure)
            {
                driver.Dispose();
                errors.Add($"{driver.Protocol}: {ex.Message}");
            }
            catch
            {
                driver.Dispose();
                throw;
            }
        }
        throw new DeviceException(
            $"Couldn't identify {endpoint.Host} on port {endpoint.HttpPort}. Check the IP and port (Tapo ONVIF uses 2020), and that HTTP or ONVIF is turned on.\n" +
            string.Join("\n", errors));
    }

    public static ICameraDriver Create(BrandFamily family, DeviceEndpoint endpoint, HttpMessageHandler? handler = null) => family switch
    {
        BrandFamily.Hikvision => new HikvisionDriver(endpoint, handler),
        BrandFamily.Dahua => new DahuaDriver(endpoint, handler),
        _ => new OnvifDriver(endpoint, handler),
    };

    /// <summary>Best HTTP port guess from a scan's open ports for the given family.</summary>
    public static int SuggestPort(BrandFamily family, IReadOnlyCollection<int> openPorts)
    {
        if (family == BrandFamily.TpLink && openPorts.Contains(2020)) return 2020;
        foreach (var p in new[] { 80, 8080, 8000, 2020 })
            if (openPorts.Contains(p) && !(p == 8000 && family == BrandFamily.Hikvision)) return p;
        return family == BrandFamily.TpLink ? 2020 : 80;
    }
}
