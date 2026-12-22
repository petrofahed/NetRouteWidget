using System.Net;
using System.Runtime.InteropServices;

namespace NetRoute.Core.Windows;

/// The IPv4 ranges of all adapters, disconnected ones included, through GetUnicastIpAddressTable. One table read:
/// NetworkInterface.GetAllNetworkInterfaces is slow on a PC with many adapters.
public static class WindowsIpv4Subnets
{
    // MIB_UNICASTIPADDRESS_TABLE (netioapi.h), x64: ULONG count padded to 8, then MIB_UNICASTIPADDRESS_ROW entries.
    const int HeaderSize = 8;
    const int RowSize = 80;
    const int AddressOffset = 4; // sin_addr inside the leading SOCKADDR_INET
    const int InterfaceIndexOffset = 40;
    const int PrefixLengthOffset = 60;

    [DllImport("iphlpapi.dll")]
    static extern int GetUnicastIpAddressTable(ushort family, out IntPtr table);

    [DllImport("iphlpapi.dll")]
    static extern void FreeMibTable(IntPtr table);

    /// exceptInterface: the index of the widget's own tunnel, whose address does not count as taken.
    public static IReadOnlyList<IPNetwork> Read(int? exceptInterface)
    {
        var result = GetUnicastIpAddressTable(IpHelperNative.AF_INET, out var table);
        if (result == IpHelperNative.ERROR_NOT_FOUND) return [];
        if (result != IpHelperNative.NO_ERROR) throw new System.ComponentModel.Win32Exception(result);
        try
        {
            var buffer = new byte[HeaderSize + Marshal.ReadInt32(table) * RowSize];
            Marshal.Copy(table, buffer, 0, buffer.Length);
            return Parse(buffer, exceptInterface);
        }
        finally
        {
            FreeMibTable(table);
        }
    }

    /// Pure, so a handcrafted buffer tests it. Skips rows without a usable prefix length.
    internal static IReadOnlyList<IPNetwork> Parse(byte[] buffer, int? exceptInterface)
    {
        var ranges = new List<IPNetwork>();
        if (buffer.Length < HeaderSize) return ranges;
        var count = BitConverter.ToUInt32(buffer, 0);
        for (var i = 0; i < count; i++)
        {
            var at = HeaderSize + i * RowSize;
            if (at + RowSize > buffer.Length) break;
            var prefix = buffer[at + PrefixLengthOffset];
            if (prefix is 0 or > 32 || BitConverter.ToInt32(buffer, at + InterfaceIndexOffset) == exceptInterface) continue;
            var address = new IPAddress(buffer.AsSpan(at + AddressOffset, 4)).ToString();
            ranges.Add(IPNetwork.Parse(AdapterInfo.SubnetOf(address, prefix)!));
        }
        return ranges;
    }
}
