namespace NetRoute.Core.Tests;

public class SharedAdapterSourceTests
{
    readonly FakeAdapterSource _windows = new();
    readonly SharedAdapterSource _shared;

    public SharedAdapterSourceTests()
    {
        _windows.Adapters.Add(TestAdapters.Phone());
        _shared = new SharedAdapterSource(_windows);
    }

    [Fact]
    public void Reading_the_remembered_list_does_not_list_the_adapters_again()
    {
        _shared.GetAdapters();
        _windows.Adapters.Add(TestAdapters.Lan()); // a second listing would see this

        Assert.Equal([TestAdapters.Phone()], _shared.Remembered.GetAdapters());
    }

    [Fact]
    public void The_remembered_list_follows_each_new_listing()
    {
        _shared.GetAdapters();
        _windows.Adapters.Add(TestAdapters.Lan());
        _shared.GetAdapters();

        Assert.Equal([TestAdapters.Phone(), TestAdapters.Lan()], _shared.Remembered.GetAdapters());
    }

    [Fact]
    public void Before_any_listing_the_remembered_source_lists_them_itself()
    {
        Assert.Equal([TestAdapters.Phone()], _shared.Remembered.GetAdapters());
    }

    [Fact]
    public void Each_listing_is_announced_once_its_list_can_be_read()
    {
        var seen = new List<int>();
        _shared.Listed += () => seen.Add(_shared.Remembered.GetAdapters().Count);

        _shared.GetAdapters();
        _windows.Adapters.Add(TestAdapters.Lan());
        _shared.GetAdapters();

        Assert.Equal([1, 2], seen);
    }

    [Fact]
    public void A_failed_listing_keeps_the_last_good_list()
    {
        _shared.GetAdapters();
        _windows.Throw = new InvalidOperationException("no adapters");

        Assert.Throws<InvalidOperationException>(() => _shared.GetAdapters());

        Assert.Equal([TestAdapters.Phone()], _shared.Remembered.GetAdapters());
    }
}
