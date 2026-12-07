namespace NetRoute.Core.Windows;

public sealed class WindowsAdapterCounters : IAdapterCounters
{
    /// One GetIfEntry2 call, deliberately by index: the same counters GetIPStatistics reports, without enumerating every interface.
    public Traffic? Read(int interfaceIndex)
    {
        var row = new IpHelperNative.MIB_IF_ROW2 { InterfaceIndex = unchecked((uint)interfaceIndex) };
        if (IpHelperNative.GetIfEntry2(ref row) != IpHelperNative.NO_ERROR) return null;
        return new Traffic(ToLong(row.OutOctets), ToLong(row.InOctets));
    }

    static long ToLong(ulong value) => value > long.MaxValue ? long.MaxValue : (long)value;
}
