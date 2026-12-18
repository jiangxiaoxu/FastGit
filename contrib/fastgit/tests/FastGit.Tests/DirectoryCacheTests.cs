using System.Text;

namespace FastGit;

public sealed class DirectoryCacheTests
{
    [Fact]
    public void RefreshingOneWalkNeverConsumesAnotherWalksInvalidations()
    {
        var cache = new DirectoryCache();
        Assert.True(cache.Put("all", [1], []));
        Assert.True(cache.Put("normal", [2], []));
        var path = new PathChange("甲/part", ChangeKind.Modified);
        cache.Invalidate([path, path]);
        Assert.Equal(new byte[] { 1 }, cache.Get("all", out var dirty));
        Assert.Equal("甲/part\0", Encoding.UTF8.GetString(dirty));
        Assert.True(cache.Put("all", [3, 4], [new("alias", ChangeKind.RenamedFrom)]));
        Assert.Equal(new byte[] { 3, 4 }, cache.Get("all", out dirty));
        Assert.Equal("alias\0", Encoding.UTF8.GetString(dirty));
        Assert.Equal(new byte[] { 2 }, cache.Get("normal", out dirty));
        Assert.Equal("甲/part\0", Encoding.UTF8.GetString(dirty));
        Assert.Equal(3, cache.Bytes);
        cache.Invalidate([new("", ChangeKind.Removed)]);
        Assert.Equal(0, cache.Count);
        Assert.Equal(0, cache.Bytes);
    }

    [Fact]
    public void EvictsLeastRecentlyUsedAndNeverPublishesIncompleteData()
    {
        var cache = new DirectoryCache();
        for (int i = 0; i < 32; i++) Assert.True(cache.Put($"k{i}", [(byte)i], []));
        var borrowed = cache.Get("k0", out var dirty);
        Assert.Empty(dirty);
        Assert.True(cache.Put("new", [33], []));
        Assert.Null(cache.Get("k1", out _));
        Assert.Same(borrowed, cache.Get("k0", out _));
        Assert.False(cache.Put("k0", [], []));
        Assert.False(cache.Put("k0", [34], [new("/", ChangeKind.Removed)]));
        Assert.Same(borrowed, cache.Get("k0", out _));
        Assert.Equal(32, cache.Bytes);
        cache.Clear();
        Assert.Equal(new byte[] { 0 }, borrowed);
        Assert.Null(cache.Get("new", out _));
    }
}
