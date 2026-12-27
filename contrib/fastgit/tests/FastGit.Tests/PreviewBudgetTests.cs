using static FastGit.IndexFixture;

namespace FastGit;

public sealed class PreviewBudgetTests
{
    private static TrackedCache Cache() =>
        new(GitIndex.Parse(Create(2, [Entry("a"), Entry("b")])));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadersShareOneBudgetAndKeepTheWholeWindowWhenItRunsOut(bool retry)
    {
        var cache = Cache();
        var fills = new CacheFills(previewBudget: 512);
        var first = fills.Begin(1, CacheKind.Tracked, "key", false);
        var peer = fills.Begin(2, CacheKind.Tracked, "key", false);
        var a = new PathChange("a", ChangeKind.Modified);
        var b = new PathChange("b", ChangeKind.Removed);
        fills.Observe(7u);
        fills.Observe([a]);
        Assert.NotNull(fills.TakePublication(1, first, true, cache, out _));
        Assert.Null(fills.TakePublication(2, peer, true, cache, out _));
        fills.Retire(1);
        Assert.NotNull(fills.TakePublication(2, peer, true, cache, out var preview));
        Assert.True(preview.Files.SetEquals([7u]));
        Assert.Equal(new byte[] { 1 }, preview.Blocked);

        var later = fills.Begin(3, CacheKind.Tracked, "key", false);
        fills.Observe(8u);
        fills.Observe([b]);
        if (retry) Assert.Null(fills.TakePublication(2, peer, true, cache, out _));
        Assert.NotNull(fills.TakePublication(2, peer, false, cache, out var final));
        Assert.True(final.Files.SetEquals([7u, 8u]));
        Assert.Null(final.Blocked);
        Assert.Equal([a, b], final.Paths);
        Assert.NotNull(fills.TakePublication(3, later, true, cache, out var current));
        Assert.True(current.Files.SetEquals([8u]));
        Assert.Equal(new byte[] { 2 }, current.Blocked);
    }

    [Fact]
    public void AnInitialMaskCanReclaimAPreviewWithoutRetiringItsReader()
    {
        var cache = Cache();
        var fills = new CacheFills(previewBudget: 1);
        var first = fills.Begin(1, CacheKind.Tracked, "key", false, refresh: []);
        Assert.NotNull(fills.TakePublication(1, first, true, cache, out _));
        var peer = fills.Begin(2, CacheKind.Tracked, "key", true, refresh: [1]);
        Assert.True(fills.Owns(2, peer));
        Assert.Null(fills.TakePublication(1, first, true, cache, out _));
        fills.Observe(7u);
        Assert.NotNull(fills.TakePublication(1, first, false, cache, out var final));
        Assert.True(final.Files.SetEquals([7u]));
    }

    [Fact]
    public void AReaderRetainsOneMaskAndDeniedProbesDoNotChangeItsVeto()
    {
        var fills = new CacheFills(previewBudget: 2);
        byte[] initial = [1];
        var first = fills.Begin(1, CacheKind.Tracked, "key", true, refresh: initial);
        var cold = fills.Begin(2, CacheKind.Tracked, "key", false, refresh: []);
        var other = fills.Begin(3, CacheKind.Tracked, "key", false, refresh: []);
        var reader = fills.Pending(1, first)!;
        var waiting = fills.Pending(3, other)!;
        Assert.NotNull(reader.Lend([2]));
        Assert.Equal(new byte[] { 1 }, initial);
        Assert.Equal(new byte[] { 3 }, reader.Borrowed);
        Assert.NotNull(fills.Pending(2, cold)!.Lend([4]));
        Assert.Null(waiting.Lend([8]));
        Assert.Empty(waiting.Borrowed!);

        var hit = fills.Begin(4, CacheKind.Tracked, "key", true, refresh: [1]);
        Assert.False(fills.Owns(1, first));
        Assert.True(fills.Owns(2, cold));
        Assert.True(fills.Cancel(4, hit));
        Assert.NotNull(waiting.Lend([16]));
        Assert.Equal(new byte[] { 16 }, waiting.Borrowed);
        var excess = fills.Begin(5, CacheKind.Tracked, "key", true, refresh: [1]);
        Assert.False(fills.Owns(5, excess));
        Assert.True(fills.Owns(2, cold));
        Assert.True(fills.Owns(3, other));
    }
}
