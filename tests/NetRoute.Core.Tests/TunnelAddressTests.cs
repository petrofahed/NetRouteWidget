using System.Net;

namespace NetRoute.Core.Tests;

public class TunnelAddressTests
{
    static IPNetwork[] Used(params string[] ranges) => ranges.Select(IPNetwork.Parse).ToArray();

    static IPNetwork RangeOf(string address)
    {
        var parts = address.Split('/');
        return IPNetwork.Parse(AdapterInfo.SubnetOf(parts[0], int.Parse(parts[1]))!);
    }

    static bool Overlap(IPNetwork a, IPNetwork b) => a.Contains(b.BaseAddress) || b.Contains(a.BaseAddress);

    [Fact]
    public void The_usual_address_is_kept_while_nothing_uses_its_range() =>
        Assert.Equal("172.19.0.1/30", TunnelAddress.Pick(Used("192.168.1.0/24", "172.20.0.0/20", "127.0.0.0/8")));

    [Theory]
    [InlineData("172.19.0.0/20")] // the Hyper-V Default Switch, which held 172.19.0.1 itself
    [InlineData("172.19.0.2/32")] // one address inside the tunnel's own range
    [InlineData("172.16.0.0/12")]
    public void A_range_in_use_is_avoided_completely(string used)
    {
        var picked = RangeOf(TunnelAddress.Pick(Used(used)));

        Assert.False(Overlap(picked, IPNetwork.Parse(used)), $"{picked} overlaps {used}");
    }

    [Theory]
    [InlineData("172.16.0.0/12", "10.0.0.0/8")]
    [InlineData("172.16.0.0/12", "192.168.0.0/16")]
    public void One_free_private_block_is_enough(string first, string second)
    {
        var picked = RangeOf(TunnelAddress.Pick(Used(first, second)));

        Assert.All(Used(first, second), used => Assert.False(Overlap(picked, used), $"{picked} overlaps {used}"));
    }

    [Fact]
    public void With_every_private_block_in_use_it_falls_back_to_the_usual_address() =>
        Assert.Equal(TunnelAddress.Default, TunnelAddress.Pick(Used("10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16")));

    /// The tunnel must stay inside the ranges it does not capture, as the usual address does.
    [Fact]
    public void Every_address_it_can_pick_is_in_an_excluded_private_range()
    {
        var excluded = SingBoxConfigBuilder.ExcludedRanges.Select(IPNetwork.Parse).ToList();
        var used = new List<IPNetwork>();
        var seen = new HashSet<string>();

        for (var address = TunnelAddress.Pick(used); seen.Add(address); address = TunnelAddress.Pick(used))
        {
            Assert.Contains(excluded, range => range.Contains(RangeOf(address).BaseAddress));
            used.Add(RangeOf(address));
        }

        Assert.True(seen.Count > 3, $"only {seen.Count} addresses to choose from");
    }
}
