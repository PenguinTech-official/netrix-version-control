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

        // HTTPS on port 80 never works: use the HTTPS port.
        if (endpoint is { UseHttps: true, HttpPort: 80 }) endpoint = endpoint with { HttpPort = 443 };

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
                // Don't wait for ONVIF to time out too when the web login can already say what's wrong.
                if (family == BrandFamily.Dahua && hint == BrandFamily.Dahua)
                    await CheckDahuaWebLoginAsync(endpoint, hint, handlerFactory, ct).ConfigureAwait(false);
            }
            catch (DeviceException ex) when (ex.IsAuthFailure && family == BrandFamily.Dahua && ex.Message.StartsWith("Wrong", StringComparison.Ordinal))
            {
                // Some firmware answers 401 to every CGI call while CGI is switched off: check with the web login.
                driver.Dispose();
                if (await DahuaRpc.TryLoginAsync(endpoint, handlerFactory?.Invoke(endpoint), ct).ConfigureAwait(false) == RpcLogin.Ok)
                    throw new DeviceException(CgiOffMessage(endpoint));
                throw;
            }
            catch
            {
                driver.Dispose();
                throw;
            }
        }
        if (hint == BrandFamily.Unknown) await CheckDahuaWebLoginAsync(endpoint, hint, handlerFactory, ct).ConfigureAwait(false);
        throw new DeviceException(
            $"Couldn't identify {endpoint.Host} on port {endpoint.HttpPort}. Check the IP and port (Tapo ONVIF uses 2020), and that HTTP or ONVIF is turned on.\n" +
            string.Join("\n", errors));
    }

    /// <summary>
    /// Dahua / CP Plus with the CGI API and ONVIF switched off (the default on newer firmware): the web page's
    /// own login still answers, so this throws with what to turn on, or that the password is wrong.
    /// Returns quietly when the web login doesn't answer either.
    /// </summary>
    private static async Task CheckDahuaWebLoginAsync(DeviceEndpoint endpoint, BrandFamily hint,
        Func<DeviceEndpoint, HttpMessageHandler?>? handlerFactory, CancellationToken ct)
    {
        switch (await DahuaRpc.TryLoginAsync(endpoint, handlerFactory?.Invoke(endpoint), ct).ConfigureAwait(false))
        {
            case RpcLogin.Ok:
                throw new DeviceException(CgiOffMessage(endpoint));
            case RpcLogin.WrongPassword when hint == BrandFamily.Dahua:
                throw new DeviceException("Wrong username or password (checked through the web login). Careful: CP Plus / Dahua lock the account after a few wrong tries.", isAuthFailure: true);
            case RpcLogin.Locked:
                throw new DeviceException("The account is locked after too many wrong passwords. Wait about 30 minutes or reboot the device.", isAuthFailure: true);
        }
    }

    internal static string CgiOffMessage(DeviceEndpoint e) =>
        $"The password is right, but {e.Host} has its CGI API and ONVIF switched off (newer CP Plus / Dahua firmware does this by default).\n" +
        "Turn them on, then press Connect again:\n" +
        "• Web page: Settings → Network (or Security) → System Service / Basic Service → tick CGI and ONVIF → Apply.\n" +
        "• NVR screen: Main Menu → Security → System Service (or Network → Advanced) → enable CGI and ONVIF.";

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
