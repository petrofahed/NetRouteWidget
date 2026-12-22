using System.Net;

namespace NetRoute.Core;

/// Picks the IPv4 address of the sing-box tunnel. Windows refuses an address another adapter already holds ("The object
/// already exists"), and sing-box then exits at once. The Hyper-V Default Switch picks its own range and can land on ours.
public static class TunnelAddress
{
    public const string Default = "172.19.0.1/30";

    /// In order of preference. All lie in SingBoxConfigBuilder.ExcludedRanges, spread over the three private blocks so
    /// that a network covering one or two whole blocks still leaves a choice.
    static readonly string[] Candidates =
    [
        Default, "172.30.255.1/30", "172.23.255.1/30", "10.255.254.1/30", "10.127.254.1/30", "192.168.254.1/30", "192.168.191.1/30",
    ];

    /// The first candidate whose whole range is unused; the default when none is, as nothing better is known then.
    public static string Pick(IReadOnlyList<IPNetwork> used) =>
        Candidates.FirstOrDefault(candidate => !used.Any(range => Overlap(range, RangeOf(candidate)))) ?? Default;

    static IPNetwork RangeOf(string address)
    {
        var slash = address.IndexOf('/');
        return IPNetwork.Parse(AdapterInfo.SubnetOf(address[..slash], int.Parse(address[(slash + 1)..]))!);
    }

    static bool Overlap(IPNetwork a, IPNetwork b) => a.Contains(b.BaseAddress) || b.Contains(a.BaseAddress);
}
