namespace NetRoute.Core;

/// Lets a second reader use the adapter list the first one made. Listing the adapters is expensive on a PC with many
/// interfaces: the route refresh lists them, and the adapter ledger reads Remembered.
/// Thread-safe: the remembered list is only ever replaced, never changed.
public sealed class SharedAdapterSource(IAdapterSource inner) : IAdapterSource
{
    volatile IReadOnlyList<AdapterInfo>? _last;

    /// Raised after each successful listing, on the thread that listed.
    public event Action? Listed;

    /// Lists the adapters now and remembers the result. A listing that throws keeps the previous one.
    public IReadOnlyList<AdapterInfo> GetAdapters()
    {
        var list = inner.GetAdapters();
        _last = list;
        Listed?.Invoke();
        return list;
    }

    /// Answers with the remembered list; it lists only while there is none yet.
    public IAdapterSource Remembered => new Reader(this);

    sealed class Reader(SharedAdapterSource owner) : IAdapterSource
    {
        public IReadOnlyList<AdapterInfo> GetAdapters() => owner._last ?? owner.GetAdapters();
    }
}
