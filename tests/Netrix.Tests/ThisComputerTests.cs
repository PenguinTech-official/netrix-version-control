using System.Net;
using Netrix.Core.Models;
using Netrix.Discovery.Model;

namespace Netrix.Tests;

public class ThisComputerTests
{
    [Fact]
    public void This_computer_row_is_a_local_computer_with_its_listening_ports()
    {
        var d = DiscoveredDevice.ForThisComputer(IPAddress.Parse("192.168.1.121"), "1C:BF:CE:1D:6F:44", "FIELD-LAPTOP", [3389, 139, 445]);

        Assert.Equal(DeviceKind.Computer, d.Kind);
        Assert.True(d.IsOnLocalSubnet);
        Assert.Equal("FIELD-LAPTOP", d.Hostname);
        Assert.Equal(0, d.LatencyMs);
        Assert.Equal([139, 445, 3389], d.OpenPorts);
    }
}
