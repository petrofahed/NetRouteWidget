using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using NetRoute.Core.Windows;

namespace NetRoute.Core.Tests;

public class WindowsIpv4SubnetsTests
{
    /// MIB_UNICASTIPADDRESS_TABLE on x64: a count padded to 8 bytes, then 80-byte rows.
    static byte[] Table(params (string Address, byte Prefix, int Index)[] rows)
    {
        var buffer = new byte[8 + rows.Length * 80];
        BitConverter.GetBytes(rows.Length).CopyTo(buffer, 0);
        for (var i = 0; i < rows.Length; i++)
        {
            var at = 8 + i * 80;
            BitConverter.GetBytes((ushort)2).CopyTo(buffer, at);
            IPAddress.Parse(rows[i].Address).GetAddressBytes().CopyTo(buffer, at + 4);
            BitConverter.GetBytes(rows[i].Index).CopyTo(buffer, at + 40);
            buffer[at + 60] = rows[i].Prefix;
        }
        return buffer;
    }

    [Fact]
    public void Each_address_gives_its_whole_range() =>
        Assert.Equal([IPNetwork.Parse("172.19.0.0/20"), IPNetwork.Parse("10.1.2.3/32")],
            WindowsIpv4Subnets.Parse(Table(("172.19.0.1", 20, 12), ("10.1.2.3", 32, 21)), null));

    [Fact]
    public void The_widgets_own_tunnel_is_left_out() =>
        Assert.Equal([IPNetwork.Parse("192.168.1.0/24")],
            WindowsIpv4Subnets.Parse(Table(("172.19.0.1", 30, 97), ("192.168.1.5", 24, 9)), 97));

    [Fact]
    public void A_truncated_table_or_an_impossible_prefix_gives_only_the_good_rows()
    {
        var table = Table(("192.168.1.5", 24, 9), ("10.0.0.1", 99, 10), ("10.0.0.1", 0, 11), ("172.19.0.1", 20, 12));

        Assert.Equal([IPNetwork.Parse("192.168.1.0/24")], WindowsIpv4Subnets.Parse(table[..^1], null));
        Assert.Empty(WindowsIpv4Subnets.Parse([], null));
    }

    [Fact]
    public void The_real_table_holds_every_address_of_the_live_adapters()
    {
        var expected = NetworkInterface.GetAllNetworkInterfaces()
            .Where(nic => nic.OperationalStatus == OperationalStatus.Up)
            .SelectMany(nic => nic.GetIPProperties().UnicastAddresses)
            .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
            .Select(a => IPNetwork.Parse(AdapterInfo.SubnetOf(a.Address.ToString(), a.PrefixLength)!))
            .ToList();

        var read = WindowsIpv4Subnets.Read(null);

        Assert.NotEmpty(expected); // loopback at least
        Assert.All(expected, range => Assert.Contains(range, read));
    }
}
