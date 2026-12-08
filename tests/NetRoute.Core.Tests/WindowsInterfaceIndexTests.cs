using System.Net.NetworkInformation;
using NetRoute.Core.Windows;

namespace NetRoute.Core.Tests;

public class WindowsInterfaceIndexTests
{
    [Fact]
    public void Every_live_adapters_name_gives_its_interface_index()
    {
        var live = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.Supports(NetworkInterfaceComponent.IPv4))
            .ToList();

        Assert.All(live, nic =>
        {
            var expected = nic.GetIPProperties().GetIPv4Properties().Index;
            Assert.Equal(expected, WindowsInterfaceIndex.Of(nic.Name));
            Assert.Equal(expected, WindowsInterfaceIndex.Of(nic.Name.ToUpperInvariant())); // names compare without case
        });
    }

    [Fact]
    public void A_name_no_adapter_has_gives_null()
    {
        Assert.Null(WindowsInterfaceIndex.Of("No such adapter " + Guid.NewGuid()));
    }
}
