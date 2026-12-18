namespace FastGit;

public sealed class CacheFillsTests
{
    [Fact]
    public void EachPublisherSeesChangesSinceItsOwnReadAcrossOtherReadersAndWriters()
    {
        var log = new CacheFills();
        var a = log.Begin(11, CacheKind.Tracked, "one", false);
        var rename = new PathChange("Docs/a", ChangeKind.RenamedFrom);
        var target = new PathChange("Docs/b", ChangeKind.RenamedTo);
        UInt128 alias = ((UInt128)1 << 72) | 17;
        log.Observe(alias);
        log.Observe([rename]);
        var b = log.Begin(42, CacheKind.Directory, "two", true);
        log.Observe([target]);
        log.Observe(17u);
        Assert.Null(log.Take(11, b, out _, out _));
        var later = log.Take(42, b, out var ids, out var changes);
        Assert.True(later!.Hit);
        Assert.Equal("two", later.Key);
        Assert.True(ids.SetEquals([17u]));
        Assert.Equal([target], changes);
        Assert.Null(log.Take(42, b, out _, out _));
        log.Observe(18u);
        var first = log.Take(11, a, out ids, out changes);
        Assert.False(first!.Hit);
        Assert.Equal(CacheKind.Tracked, first.Kind);
        Assert.True(ids.SetEquals([alias, 17u, 18u]));
        Assert.Equal([rename, target], changes);
    }

    [Fact]
    public void AbandonedHitsDoNotAuthorizeLaterReplays()
    {
        var log = new CacheFills();
        var first = log.Begin(1, CacheKind.Tracked, "tracked", true);
        for (int i = 0; i < 128; i++)
            log.Begin(1, CacheKind.Directory, "others", true);
        Assert.False(log.Owns(1, first));
        var other = log.Begin(1, CacheKind.Directory, "others", false);
        var current = log.Begin(1, CacheKind.Tracked, "tracked", false);
        log.Drop(CacheKind.Directory);
        Assert.False(log.Owns(1, other));
        Assert.True(log.Owns(1, current));
        log.Clear();
        Assert.False(log.Owns(1, current));
    }

    [Fact]
    public void HotReadersDoNotEvictAColdWalkOrRepublishAnOlderDirectoryView()
    {
        var log = new CacheFills();
        var old = log.Begin(1, CacheKind.Directory, "all", false);
        var different = log.Begin(2, CacheKind.Directory, "normal", false);
        var tracked = log.Begin(3, CacheKind.Tracked, "all", false);
        log.Observe([new("Generated/new", ChangeKind.Added)]);
        for (int i = 0; i < 256; i++)
            log.Begin(4, CacheKind.Tracked, "all", true);
        Assert.True(log.Owns(1, old));
        var current = log.Begin(5, CacheKind.Directory, "all", false);
        var ticket = log.Take(5, current, out _, out var delta);
        Assert.Empty(delta);
        log.PublishedDirectory(ticket!);
        Assert.False(log.Owns(1, old));
        Assert.True(log.Owns(2, different));
        Assert.NotNull(log.Take(3, tracked, out _, out delta));
        Assert.Equal("Generated/new", Assert.Single(delta).Path);
    }

    [Fact]
    public void HistoryPressureKeepsARecentFillAndRebasesBothOffsets()
    {
        var log = new CacheFills();
        var expired = log.Begin(1, CacheKind.Tracked, "a", true);
        for (int i = 0; i < 256 * 1024 - 1; i++) log.Observe((UInt128)i);
        log.Observe([new("old", ChangeKind.Modified)]);
        var fresh = log.Begin(2, CacheKind.Directory, "b", false);
        log.Observe(24u);
        log.Observe([new("new", ChangeKind.Added)]);
        log.Observe(25u);
        Assert.False(log.Owns(1, expired));
        Assert.NotNull(log.Take(2, fresh, out var ids, out var delta));
        Assert.True(ids.SetEquals([24u, 25u]));
        Assert.Equal("new", Assert.Single(delta).Path);
    }

    [Fact]
    public void LosingEitherHistoryRejectsTheEntireOutstandingFill()
    {
        var log = new CacheFills();
        var token = log.Begin(1, CacheKind.Tracked, "a", false);
        for (int i = 0; i <= 256 * 1024; i++) log.Observe((UInt128)i);
        Assert.False(log.Owns(1, token));
        token = log.Begin(2, CacheKind.Directory, "b", false);
        log.Observe(Enumerable.Repeat(new PathChange("file", ChangeKind.Added),
            Repository.PendingPathLimit + 1).ToList());
        Assert.False(log.Owns(2, token));
        token = log.Begin(3, CacheKind.Tracked, "a", false);
        Assert.NotNull(log.Take(3, token, out var ids, out var delta));
        Assert.Empty(ids);
        Assert.Empty(delta);
    }
}
