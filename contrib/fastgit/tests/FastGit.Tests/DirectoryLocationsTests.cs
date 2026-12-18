using static FastGit.JournalFence;

namespace FastGit;

public sealed class DirectoryLocationsTests
{
    private static readonly ParentId First = new(((UInt128)1 << 80) | 3, true);
    private static readonly ParentId Second = new(3, true);

    [Fact]
    public void ALocationIsSpecificToTheFullIdAndRecordFormat()
    {
        var cache = new DirectoryLocations();
        cache.RememberOutside(First);
        Assert.False(cache.IsOutside(Second));
        Assert.False(cache.IsOutside(First with { Extended = false }));
        Assert.False(cache.IsOutside(First with { DeletedSubtree = true }));
        Assert.True(cache.IsOutside(First with { FirstChild = 42, Ambiguous = true }));
        cache.Clear();
        Assert.False(cache.IsOutside(First));
    }

    [Theory]
    [InlineData(0x100u)]
    [InlineData(0x80000200u)]
    public void DirectoryBirthAndRemovalInvalidateTheExactId(uint reason)
    {
        var cache = new DirectoryLocations();
        cache.RememberOutside(First);
        cache.RememberOutside(Second);
        cache.Observe(First, reason);
        Assert.False(cache.IsOutside(First));
        Assert.True(cache.IsOutside(Second));
    }

    [Theory]
    [InlineData(0x1000u)]
    [InlineData(0x80002000u)]
    [InlineData(0x100000u)]
    [InlineData(0x80010000u)]
    [InlineData(0x800u)]
    public void AnUnseenAncestorCanInvalidateEveryLocation(uint reason)
    {
        var cache = new DirectoryLocations();
        cache.RememberOutside(First);
        cache.RememberOutside(Second);
        cache.Observe(new(4, true), reason);
        Assert.Equal(0, cache.OutsideCount);
    }

    [Fact]
    public void OnlyRecentlyUsedIdsSurviveRotation()
    {
        var cache = new DirectoryLocations();
        cache.RememberOutside(First);
        cache.RememberOutside(Second);
        for (uint i = 0; i < DirectoryLocations.Limit * 2; i++)
        {
            cache.RememberOutside(new(4 + i, true));
            Assert.True(cache.IsOutside(First));
            Assert.InRange(cache.OutsideCount, 1, DirectoryLocations.Limit);
        }
        Assert.False(cache.IsOutside(Second));
    }

    [Fact]
    public void OnlyTheCompleteDirectoryIdFromThisDeletionCarriesAName()
    {
        var cache = new DirectoryLocations();
        var parent = new ParentId(7, true) { FirstChild = First.Value };
        cache.RememberLocal(First, "Code/Generated");
        Assert.Null(cache.RemovedName(parent));
        cache.Observe(Second, 0x80000200);
        Assert.Null(cache.RemovedName(parent));
        cache.Observe(First, 0x80000200);
        Assert.Equal("Code/Generated", cache.RemovedName(parent));
        Assert.Null(cache.RemovedName(parent with { Extended = false }));
        cache.EndBatch();
        Assert.Null(cache.RemovedName(parent));
        cache.Observe(First, 0x80000200);
        Assert.Null(cache.RemovedName(parent));
    }

    [Theory]
    [InlineData(0x100u)]
    [InlineData(0x1000u)]
    [InlineData(0x2000u)]
    [InlineData(0x80010000u)]
    [InlineData(0x800u)]
    public void ReuseOrAnAncestorMoveRevokesTheResolvedName(uint reason)
    {
        var cache = new DirectoryLocations();
        var parent = new ParentId(7, true) { FirstChild = First.Value };
        cache.RememberLocal(First, "Code/Generated");
        cache.Observe(reason == 0x100 ? First : Second, reason);
        cache.Observe(First, 0x80000200);
        Assert.Null(cache.RemovedName(parent));
    }
}
