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
        cache.EndBatch();
        Assert.False(cache.IsOutside(Second));
        Assert.False(cache.IsOutside(First with { Extended = false }));
        Assert.False(cache.IsOutside(First with { DeletedSubtree = true }));
        Assert.True(cache.IsOutside(First with { FirstChild = 42, Ambiguous = true }));
        cache.Clear();
        Assert.False(cache.IsOutside(First));
    }

    [Fact]
    public void ADeferredProbeKeepsOnlyPreviouslyCommittedUnchangedExteriorIds()
    {
        var cache = new DirectoryLocations();
        var fresh = new ParentId(11, true);
        var local = new ParentId(12, true);
        cache.RememberOutside(First);
        cache.RememberOutside(Second);
        cache.RememberLocal(local, "Code");
        cache.EndBatch();
        cache.Observe(Second, 0x80000200);
        cache.RememberOutside(fresh);
        cache.EndBatch(DrainOutcome.Deferred);

        Assert.True(cache.IsOutside(First));
        Assert.False(cache.IsOutside(Second));
        Assert.False(cache.IsOutside(fresh));
        Assert.False(cache.WasLocal(local));
        cache.RememberOutside(fresh);
        cache.EndBatch();
        Assert.True(cache.IsOutside(fresh));
        cache.EndBatch(DrainOutcome.Lost);
        Assert.Equal(0, cache.OutsideCount);
    }

    [Fact]
    public void DeferredRemovalsRequireTheSameCursorAndPhysicalEvent()
    {
        const uint deleted = 0x80000200;
        var cursor = new Watermark(5, 80, 100);
        UInt128 parent = ((UInt128)1 << 88) | 7;
        var id = new ParentId(parent, true) { FirstChild = First.Value };
        DirectoryLocations Replay(Watermark mark)
        {
            var cache = new DirectoryLocations();
            cache.RememberLocal(First, "earlier");
            cache.EndBatch();
            cache.BeginBatch(cursor);
            cache.Observe(First, deleted, parent, 120);
            Assert.Equal("earlier", cache.RemovedName(id));
            cache.RememberLocal(Second, "provisional");
            cache.EndBatch(DrainOutcome.Deferred, cursor);
            cache.BeginBatch(mark);
            Assert.False(cache.WasLocal(First));
            Assert.False(cache.WasLocal(Second));
            Assert.Null(cache.RemovedName(id));
            return cache;
        }

        var valid = Replay(cursor);
        valid.Observe(Second, deleted, parent, 119);
        valid.Observe(First, deleted, parent, 120);
        Assert.Null(valid.RemovedName(id));
        var names = valid.TakeRemovedNames();
        Assert.NotNull(names);
        var matched = Assert.Single(names);
        Assert.Equal(First.Key, matched.Key);
        Assert.Equal(new DirectoryLocations.Removal("earlier", parent, 120, true), matched.Value);
        foreach (var mark in new[] { cursor with { First = 81 }, cursor with { Next = 101 },
            cursor with { Journal = 6 } })
        {
            var changed = Replay(mark);
            changed.Observe(First, deleted, parent, 120);
            Assert.Null(changed.TakeRemovedNames());
        }
        foreach (Action<DirectoryLocations> conflict in new Action<DirectoryLocations>[]
        {
            c => c.Observe(First, deleted, parent, 119),
            c => c.Observe(First, deleted, 7, 120),
            c => c.Observe(First, 0x100, parent, 115),
            c => c.Observe(Second, 0x2000),
            c => c.Clear(),
            c => c.EndBatch(DrainOutcome.Lost),
            c => c.EndBatch()
        })
        {
            var stale = Replay(cursor);
            conflict(stale);
            stale.Observe(First, deleted, parent, 120);
            Assert.Null(stale.TakeRemovedNames());
        }
    }

    [Fact]
    public void EstimationAndDeferredReadsDoNotEvictTheOlderGeneration()
    {
        var cache = new DirectoryLocations();
        for (uint i = 1; i <= DirectoryLocations.Limit; i++)
            cache.RememberOutside(new(i, true));
        cache.EndBatch();
        Assert.True(cache.IsOutside(Second, promote: false));
        Assert.Equal(DirectoryLocations.Limit, cache.OutsideCount);
        Assert.True(cache.IsOutside(Second));
        cache.RememberOutside(First);
        cache.EndBatch(DrainOutcome.Deferred);
        Assert.Equal(DirectoryLocations.Limit, cache.OutsideCount);
        Assert.False(cache.IsOutside(First));
    }

    [Theory]
    [InlineData(0x1000u)]
    [InlineData(0x80002000u)]
    [InlineData(0x100000u)]
    [InlineData(0x80010000u)]
    [InlineData(0x800u)]
    public void ADeferredProbeCannotResurrectAnInvalidatedLocation(uint reason)
    {
        var cache = new DirectoryLocations();
        cache.RememberOutside(First);
        cache.EndBatch();
        cache.Observe(new(4, true), reason);
        cache.RememberOutside(Second);
        cache.EndBatch(DrainOutcome.Deferred);
        Assert.Equal(0, cache.OutsideCount);
    }

    [Theory]
    [InlineData(0x100u)]
    [InlineData(0x80000200u)]
    public void DirectoryBirthAndRemovalInvalidateTheExactId(uint reason)
    {
        var cache = new DirectoryLocations();
        cache.RememberOutside(First);
        cache.RememberOutside(Second);
        cache.EndBatch();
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
        cache.EndBatch();
        cache.Observe(new(4, true), reason);
        Assert.Equal(0, cache.OutsideCount);
    }

    [Fact]
    public void OnlyRecentlyUsedIdsSurviveRotation()
    {
        var cache = new DirectoryLocations();
        cache.RememberOutside(First);
        cache.RememberOutside(Second);
        cache.EndBatch();
        for (uint i = 0; i < DirectoryLocations.Limit * 2; i++)
        {
            cache.RememberOutside(new(4 + i, true));
            Assert.True(cache.IsOutside(First));
            cache.EndBatch();
            Assert.InRange(cache.OutsideCount, 1, DirectoryLocations.Limit);
        }
        Assert.False(cache.IsOutside(Second));
    }

    [Theory]
    [InlineData(8192, false)]
    [InlineData(8192, true)]
    [InlineData(8193, false)]
    public void TopLevelDeletionsStayScopedAcrossTheOldLocalLimit(int count, bool repeat)
    {
        const string root = @"\\?\D:\Repo";
        var cache = new DirectoryLocations();
        cache.RememberLocal(First, "Scratch");
        for (uint i = 1; i < count; i++)
            cache.RememberLocal(new(i + 2, true), $"Other/{i}");
        if (repeat) cache.RememberLocal(Second, "Other/1");
        cache.EndBatch();

        cache.Observe(First, 0x80000200);
        var parent = new ParentId(1, true)
        {
            FirstChild = First.Value,
            DeletedSubtree = true,
            Edits = new() { Direct = 1, Removed = 2 }
        };
        List<DeletedTree>? trees = null;
        Assert.True(CollectDirectory(root, root, [], parent, ref trees, cache));
        cache.EndBatch();
        Assert.NotNull(trees);
        Assert.Equal("Scratch", Assert.Single(trees).KnownPath);
        foreach (var notified in new[] { "Scratch", "scratch" })
        {
            List<PathChange> paths = [new(notified + "/file", ChangeKind.Removed),
                new(notified, ChangeKind.Removed)];
            bool rules = false;
            Assert.True(Observation.ScopeDeletions(trees, paths, ref rules));
            Assert.Equal(notified != "Scratch", rules);
            Assert.Equal(new PathChange(notified, ChangeKind.Removed), Assert.Single(paths));
        }
    }

    [Fact]
    public void LocalRotationPreservesThePreviousGenerationAndRefreshedNames()
    {
        // 4096 entries of 984 UTF-16 characters plus 80 bytes fill 8 MiB.
        const int capacity = 4096;
        var path = string.Join("/", Enumerable.Repeat(new string('x', 196), 5));
        var updated = path.ToUpperInvariant();
        var cache = new DirectoryLocations();
        uint next = 4;
        ParentId Add()
        {
            var id = new ParentId(next++, true);
            cache.RememberLocal(id, path);
            return id;
        }
        string? Remove(ParentId id)
        {
            cache.Observe(id, 0x80000200);
            return cache.RemovedName(new ParentId(1, true) { FirstChild = id.Value });
        }

        var oldest = Add();
        var reused = Add();
        var evicted = Add();
        var promoted = Add();
        for (int i = 4; i < capacity; i++) Add();
        // Replacing a name in a full generation must credit its previous size.
        cache.RememberLocal(evicted, "short");
        cache.RememberLocal(evicted, path);

        var middle = Add();
        var moved = Add();
        cache.RememberLocal(promoted, updated);
        for (int i = 3; i < capacity; i++) Add();
        cache.Observe(reused, 0x100);
        Assert.Null(Remove(reused));
        Assert.Equal(path, Remove(oldest));

        var newest = Add();
        Assert.Null(Remove(evicted));
        Assert.Equal(updated, Remove(promoted));
        Assert.Equal(path, Remove(middle));
        Assert.Equal(path, Remove(newest));
        cache.Observe(new(1, true), 0x1000);
        Assert.Null(Remove(moved));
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
