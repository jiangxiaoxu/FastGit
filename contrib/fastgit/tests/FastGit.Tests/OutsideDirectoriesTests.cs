using static FastGit.JournalFence;

namespace FastGit;

public sealed class OutsideDirectoriesTests
{
    private static readonly ParentId First = new(((UInt128)1 << 80) | 3, true);
    private static readonly ParentId Second = new(3, true);

    [Fact]
    public void ALocationIsSpecificToTheFullIdAndRecordFormat()
    {
        var cache = new OutsideDirectories();
        cache.Remember(First);
        Assert.False(cache.Contains(Second));
        Assert.False(cache.Contains(First with { Extended = false }));
        Assert.False(cache.Contains(First with { DeletedSubtree = true }));
        Assert.True(cache.Contains(First with { FirstChild = 42, Ambiguous = true }));
        cache.Clear();
        Assert.False(cache.Contains(First));
    }

    [Theory]
    [InlineData(0x100u)]
    [InlineData(0x80000200u)]
    public void DirectoryBirthAndRemovalInvalidateTheExactId(uint reason)
    {
        var cache = new OutsideDirectories();
        cache.Remember(First);
        cache.Remember(Second);
        cache.Observe(First, reason);
        Assert.False(cache.Contains(First));
        Assert.True(cache.Contains(Second));
    }

    [Theory]
    [InlineData(0x1000u)]
    [InlineData(0x80002000u)]
    [InlineData(0x100000u)]
    [InlineData(0x80010000u)]
    [InlineData(0x800u)]
    public void AnUnseenAncestorCanInvalidateEveryLocation(uint reason)
    {
        var cache = new OutsideDirectories();
        cache.Remember(First);
        cache.Remember(Second);
        cache.Observe(new(4, true), reason);
        Assert.Equal(0, cache.Count);
    }

    [Fact]
    public void OnlyRecentlyUsedIdsSurviveRotation()
    {
        var cache = new OutsideDirectories();
        cache.Remember(First);
        cache.Remember(Second);
        for (uint i = 0; i < OutsideDirectories.Limit * 2; i++)
        {
            cache.Remember(new(4 + i, true));
            Assert.True(cache.Contains(First));
            Assert.InRange(cache.Count, 1, OutsideDirectories.Limit);
        }
        Assert.False(cache.Contains(Second));
    }
}
