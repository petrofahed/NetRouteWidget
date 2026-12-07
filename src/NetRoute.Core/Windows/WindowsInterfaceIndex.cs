namespace NetRoute.Core.Windows;

/// The interface index behind an adapter's name (NetworkInterface.Name, the "alias"). Two direct lookups, so it is
/// cheap on a timer: NetworkInterface.GetAllNetworkInterfaces lists every adapter to answer the same question.
public static class WindowsInterfaceIndex
{
    public static int? Of(string name) =>
        IpHelperNative.ConvertInterfaceAliasToLuid(name, out var luid) == IpHelperNative.NO_ERROR
        && IpHelperNative.ConvertInterfaceLuidToIndex(in luid, out var index) == IpHelperNative.NO_ERROR
            ? (int)index
            : null;
}
