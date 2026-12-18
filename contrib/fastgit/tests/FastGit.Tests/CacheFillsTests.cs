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
    public void ReclaimingRulesCancelsOnlyHitsOnTheEvictedDirectoryView()
    {
        var log = new CacheFills();
        var hit = log.Begin(1, CacheKind.Directory, "all", true);
        var cold = log.Begin(2, CacheKind.Directory, "all", false);
        var added = new PathChange("docs/a", ChangeKind.Added);
        log.Observe(17u);
        log.Observe([added]);
        var other = log.Begin(3, CacheKind.Directory, "normal", true);
        var tracked = log.Begin(3, CacheKind.Tracked, "all", true);
        var laterHit = log.Begin(4, CacheKind.Directory, "all", true);

        log.DropDirectoryHits("all");
        Assert.False(log.Owns(1, hit));
        Assert.False(log.Owns(4, laterHit));
        var removed = new PathChange("docs/b", ChangeKind.Removed);
        log.Observe(18u);
        log.Observe([removed]);
        Assert.NotNull(log.Take(2, cold, out var ids, out var delta));
        Assert.True(ids.SetEquals([17u, 18u]));
        Assert.Equal([added, removed], delta);
        foreach (var token in new[] { other, tracked })
        {
            Assert.NotNull(log.Take(3, token, out ids, out delta));
            Assert.True(ids.SetEquals([18u]));
            Assert.Equal([removed], delta);
        }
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

    [Theory]
    [InlineData(128 * 1024, 4)]
    [InlineData(64 * 1024, 128)] // 16 MiB of UTF-16 names
    public void LargePathHistoriesKeepEveryEventInOrder(int count, int length)
    {
        var log = new CacheFills();
        var first = log.Begin(1, CacheKind.Directory, "a", false);
        var change = new PathChange(new string('a', length), ChangeKind.Modified);
        var prefix = Enumerable.Repeat(change, count).ToList();
        log.Observe(prefix);
        var later = log.Begin(2, CacheKind.Directory, "b", false);
        List<PathChange> tail = [new("Docs/A", ChangeKind.RenamedFrom),
            new("Docs/a", ChangeKind.RenamedTo), change, change];
        log.Observe(tail);
        Assert.NotNull(log.Take(2, later, out _, out var delta));
        Assert.Equal(tail, delta);
        Assert.NotNull(log.Take(1, first, out _, out delta));
        Assert.Equal(prefix.Concat(tail), delta);
    }

    [Fact]
    public void LargeFileHistoriesDeduplicateIdsWithinEachFill()
    {
        const int count = 256 * 1024;
        var log = new CacheFills();
        var first = log.Begin(1, CacheKind.Tracked, "a", false);
        for (int i = 0; i < count; i++) log.Observe((UInt128)i);
        var later = log.Begin(2, CacheKind.Tracked, "b", false);
        log.Observe(17u);
        log.Observe((UInt128)count);
        log.Observe(17u);
        Assert.NotNull(log.Take(1, first, out var ids, out _));
        Assert.True(ids.SetEquals(Enumerable.Range(0, count + 1).Select(i => (UInt128)i)));
        Assert.NotNull(log.Take(2, later, out ids, out _));
        Assert.True(ids.SetEquals([17u, (UInt128)count]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HistoryPressurePreservesPathsAndIdsForARecentFill(bool returnFirst)
    {
        var log = new CacheFills(historyBudget: 4096);
        var first = log.Begin(1, CacheKind.Tracked, "a", false);
        for (int i = 0; i < 30; i++) log.Observe((UInt128)i);
        log.Observe([new("old", ChangeKind.Modified)]);
        var fresh = log.Begin(2, CacheKind.Directory, "b", false);
        var added = new PathChange("new", ChangeKind.Added);
        log.Observe(24u);
        log.Observe([added]);
        if (returnFirst) Assert.NotNull(log.Take(1, first, out _, out _));
        else Assert.True(log.Owns(1, first));
        var modified = new PathChange(new string('b', 1400), ChangeKind.Modified);
        log.Observe([modified]);
        log.Observe(25u);
        Assert.False(log.Owns(1, first));
        Assert.NotNull(log.Take(2, fresh, out var ids, out var delta));
        Assert.True(ids.SetEquals([24u, 25u]));
        Assert.Equal([added, modified], delta);
    }

    [Fact]
    public void NewFileIdsCanDisplaceAnOlderPathHistory()
    {
        var log = new CacheFills(historyBudget: 2048);
        var first = log.Begin(1, CacheKind.Directory, "a", false);
        log.Observe([new(new string('x', 600), ChangeKind.Removed)]);
        var fresh = log.Begin(2, CacheKind.Tracked, "b", false);
        Assert.True(log.Owns(1, first));
        for (int i = 0; i < 10; i++) log.Observe((UInt128)i);
        Assert.False(log.Owns(1, first));
        Assert.NotNull(log.Take(2, fresh, out var ids, out var delta));
        Assert.True(ids.SetEquals(Enumerable.Range(0, 10).Select(i => (UInt128)i)));
        Assert.Empty(delta);
    }

    [Fact]
    public void OversizedChangeRejectsTheEntireFillWithoutLeakingItsTail()
    {
        var log = new CacheFills(historyBudget: 2048);
        var token = log.Begin(1, CacheKind.Tracked, "a", false);
        log.Observe(17u);
        log.Observe([new("before", ChangeKind.Added),
            new(new string('x', 1100), ChangeKind.Modified), new("after", ChangeKind.Removed)]);
        Assert.Null(log.Take(1, token, out var ids, out var delta));
        Assert.Empty(ids);
        Assert.Empty(delta);
        token = log.Begin(2, CacheKind.Directory, "b", false);
        Assert.NotNull(log.Take(2, token, out ids, out delta));
        Assert.Empty(ids);
        Assert.Empty(delta);
    }
}
