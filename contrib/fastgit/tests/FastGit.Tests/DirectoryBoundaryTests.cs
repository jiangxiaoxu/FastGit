using static System.Buffers.Binary.BinaryPrimitives;
using static FastGit.ImportedDirectories;
using static FastGit.IndexFixture;
using static FastGit.JournalFence;

namespace FastGit;

public sealed partial class JournalFenceTests
{
    private static readonly LateWriteChecks BoundaryChecks = new(
        _ => true, _ => true, _ => false, (_, _) => true);

    private static string BoundaryName(FileWrite file, bool _) => file.Parent + "/" + file.Child;

    // Reuse an existing journal read. No disk delay or additional volume
    // activity is needed to expire the subsequent validation.
    private static void AssertBoundaryTimeout(JournalFence fence, ReadMetrics read)
    {
        var clock = new TestClock();
        var budget = new ReadBudget(clock, largeRead: true);
        budget.Extend(busy: true);
        var batch = new ImportedDirectories();
        batch.Record(new(2, true), 3, 0x80002000, FileAttributes.Archive);
        batch.Locate(new(2, true), "a");
        batch.Complete(fence, budget, default, new());
        Assert.Null(batch.CheckBoundaries(["a"], false, BoundaryName, BoundaryChecks with
        {
            Confirm = (_, _) => { clock.Milliseconds = 43; return true; }
        }, budget));
        Assert.Equal(GapDetailCode.BoundaryTimeLimit, batch.BoundaryFailure);
        Assert.Equal(read with { ElapsedMs = 43, BudgetMs = 42, TimeoutStage = ReadStage.Boundaries },
            fence.LastRead);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DirectoryBoundaryDependsOnEachIdOrderOnly(bool separateParents)
    {
        uint[] rename = [0x1000, 0x2000, 0x80002000];
        UInt128 other = ((UInt128)1 << 96) + 3;
        string[] roots = separateParents ? ["a", "b"] : ["a"];
        UInt128[] members = separateParents ? [2, 3, other, 5] : [2, 3, other];
        // All 20 merges of two triples, preserving order only within each identity.
        foreach (var order in EventOrders.Merge("LLL", "RRR"))
        {
            var batch = new ImportedDirectories();
            int left = 0, right = 0;
            foreach (char step in order)
                if (step == 'L')
                    batch.Record(new(2, true), 3, rename[left++], FileAttributes.Archive);
                else
                    batch.Record(new(separateParents ? 5u : 2u, true), other,
                        rename[right++], FileAttributes.Archive);
            batch.Record(new(7, true), 8, 0x80000002, FileAttributes.Archive);
            batch.Locate(new(7, true), "matched");
            if (separateParents) batch.Locate(new(5, true), "b");
            batch.Locate(new(2, true), "a");

            var checkedIds = new HashSet<UInt128>();
            var plan = Assert.NotNull(batch.CheckBoundaries([.. roots], false, (file, directory) =>
            {
                Assert.False(directory);
                checkedIds.Add(file.Child);
                return BoundaryName(file, directory);
            }, BoundaryChecks with
            {
                Parent = file =>
                {
                    checkedIds.Add(file.ParentId);
                    return file.Parent == (file.ParentId == 2 ? "a" : "b");
                },
                Confirm = (ids, _) => ids.SetEquals(members)
            }));
            Assert.Equal(members.Order(), checkedIds.Order());
            Assert.Equal(roots.Select(path => new PathChange(path, ChangeKind.Removed)),
                plan.Scopes.OrderBy(scope => scope.Path));
        }
    }

    [Fact]
    public void DirectoryBoundaryRequiresClosedUnambiguousIdentities()
    {
        static ImportedDirectories Sample(params uint[] reasons)
        {
            var batch = new ImportedDirectories();
            foreach (uint reason in reasons)
                batch.Record(new(2, true), 3, reason, FileAttributes.Archive);
            batch.Locate(new(2, true), "a");
            return batch;
        }
        static BoundaryPlan? Check(ImportedDirectories batch) =>
            batch.CheckBoundaries(["a"], false, BoundaryName, BoundaryChecks);

        var valid = Sample(0x80002000);
        Assert.NotNull(Check(valid));
        Assert.Null(valid.CheckBoundaries(["a", "missing"], false, BoundaryName, BoundaryChecks));
        Assert.Equal(GapDetailCode.BoundaryScope, valid.BoundaryFailure);
        foreach (uint[] reasons in new uint[][]
        {
            [0x1000], [0x2000], [0x1000, 0x2000], [0x1000, 0x80002000],
            [0x2000, 0x1000, 0x80002000], [0x80002000, 2], [0x80010000],
            [0x100, 0x80000000], [0x100, 0x80000002], [0x102, 0x80000100]
        })
            Assert.Null(Check(Sample(reasons)));
        foreach (string? path in new[] { null, "A/item", "b/item", "a/sub/item", "a/.gitignore" })
            Assert.Null(valid.CheckBoundaries(["a"], false, (_, _) => path, BoundaryChecks));
        foreach (uint id in new uint[] { 2, 3 })
        {
            var conflict = Sample(0x80002000);
            conflict.Record(new(7, true), id, 0x80000002, FileAttributes.Archive);
            conflict.Locate(new(7, true), null);
            Assert.Null(Check(conflict));
        }
        foreach (var (child, attributes, source) in new[]
        {
            (0u, FileAttributes.Archive, 0u), (4u, FileAttributes.Directory, 0u),
            (4u, FileAttributes.Archive, 1u)
        })
        {
            var unknown = Sample(0x80002000);
            unknown.Record(new(2, true), child, 0x80002000, attributes, source);
            Assert.Null(Check(unknown));
        }
        var aliases = Sample(0x80002000);
        aliases.Record(new(2, true), 4, 0x80002000, FileAttributes.Archive);
        Assert.Null(aliases.CheckBoundaries(["a"], false,
            (file, _) => file.Child == 3 ? "a/live" : "a/LIVE", BoundaryChecks));
        valid.RejectIncompleteJournal();
        Assert.Null(Check(valid));
        Assert.Equal(GapDetailCode.BoundaryCapture, valid.BoundaryFailure);
        valid.Begin();
        Assert.Null(valid.BoundaryFailure);
    }

    [Fact]
    public void DirectoryBoundaryChecksTheLifetimeOfTheSurvivingParent()
    {
        static BoundaryPlan? Check(bool closed)
        {
            var batch = new ImportedDirectories();
            batch.Record(new(1, true), 2, 0x100, FileAttributes.Directory);
            if (closed) batch.Record(new(1, true), 2, 0x80000100, FileAttributes.Directory);
            batch.Record(new(2, true), 3, 0x80002000, FileAttributes.Archive);
            batch.Locate(new(1, true), "outer");
            batch.Locate(new(2, true), "outer/2");
            return batch.CheckBoundaries(["outer/2"], false, BoundaryName,
                BoundaryChecks with { Confirm = (ids, _) => ids.SetEquals([1, 2, 3]) });
        }
        Assert.NotNull(Check(true));
        Assert.Null(Check(false));
    }

    [Fact]
    public void DirectoryBoundaryRequiresBottomUpDeletionWithoutReuse()
    {
        static BoundaryPlan? Check(bool missing = false, bool late = false, bool reuse = false,
            uint leaf = DeleteClose)
        {
            var batch = new ImportedDirectories();
            if (!late) batch.Record(new(12, true), 13, leaf, FileAttributes.Archive);
            if (!missing) batch.Record(new(11, true), 12, DeleteClose, FileAttributes.Directory);
            batch.Record(new(10, true), 11, DeleteClose, FileAttributes.Directory);
            if (late) batch.Record(new(12, true), 13, leaf, FileAttributes.Archive);
            if (reuse) batch.Record(new(10, true), 11, 0x80000100, FileAttributes.Directory);
            batch.Locate(new(10, true) { DeletedSubtree = true }, "a");
            return batch.CheckBoundaries([], true, BoundaryName, BoundaryChecks);
        }
        Assert.NotNull(Check());
        Assert.Null(Check(missing: true));
        Assert.Null(Check(late: true));
        Assert.Null(Check(reuse: true));
        Assert.Null(Check(leaf: 0x80000002)); // Closed write, no proof the child disappeared.
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DirectoryBoundaryRequiresFirstCreateBeforeUseAsParent(bool removed)
    {
        BoundaryPlan? Check(bool late)
        {
            var batch = new ImportedDirectories();
            if (!late) batch.Record(new(10, true), 11, 0x100, FileAttributes.Directory);
            batch.Record(new(11, true), 13, DeleteClose, FileAttributes.Archive);
            if (late) batch.Record(new(10, true), 11, 0x100, FileAttributes.Directory);
            batch.Record(new(10, true), 11, 0x80000100, FileAttributes.Directory);
            if (removed) batch.Record(new(10, true), 11, DeleteClose, FileAttributes.Directory);
            batch.Locate(new(10, true) { DeletedSubtree = removed }, "a");
            if (!removed) batch.Locate(new(11, true), "a/11");
            return batch.CheckBoundaries(removed ? [] : ["a/11"], removed, BoundaryName, BoundaryChecks);
        }

        Assert.NotNull(Check(late: false));
        Assert.Null(Check(late: true));
    }

    private static ImportedDirectories RootForest(bool move = false)
    {
        const FileAttributes file = FileAttributes.Archive, dir = FileAttributes.Directory;
        var batch = new ImportedDirectories();
        void Row(uint parent, uint child, uint reason, FileAttributes attr) =>
            batch.Record(new(parent, true), child, reason, attr);
        Row(1, 2, 0x100, dir);
        Row(1, 2, 0x80000100, dir);
        foreach (uint reason in new uint[] { 0x100, 0x102, 0x80000102, 2, 0x80000002, 0x1000 })
            Row(2, 3, reason, file);
        Row(1, 4, 0x100, file);
        Row(1, 4, 0x80000100, file);
        foreach (uint reason in new uint[] { 0x2000, 0x80002000, DeleteClose })
            Row(move ? 7u : 2u, 3, reason, file);
        Row(7, 8, DeleteClose, file);
        Row(6, 7, DeleteClose, dir);
        Row(1, 2, DeleteClose, dir);
        Row(9, 10, DeleteClose, file);
        Row(1, 9, DeleteClose, dir);
        batch.Locate(new(1, true) { DeletedSubtree = true }, "");
        batch.Locate(new(6, true) { DeletedSubtree = true }, "other/parent");
        return batch;
    }

    [Fact]
    public void RootBoundariesKeepUnrelatedTrackedEntriesAcrossMixedDeletions()
    {
        var locations = new DirectoryLocations();
        locations.RememberLocal(new(9, true), "old");
        locations.Observe(new(9, true), DeleteClose, 1, 120);
        var cursor = new Watermark(5, 80, 100);
        locations.EndBatch(DrainOutcome.Deferred, cursor);
        locations.BeginBatch(cursor);
        locations.Observe(new(9, true), DeleteClose, 1, 120);
        var known = locations.TakeRemovedNames();
        locations.EndBatch();
        Assert.Null(locations.TakeRemovedNames());
        PathChange[] events =
        [
            new("temporary", ChangeKind.Added), new("temporary/item", ChangeKind.Added),
            new("new", ChangeKind.Added), new("temporary/item", ChangeKind.RenamedFrom),
            new("temporary/second", ChangeKind.RenamedTo), new("temporary/second", ChangeKind.Removed),
            new("temporary", ChangeKind.Removed), new("old/file", ChangeKind.Removed),
            new("old", ChangeKind.Removed)
        ];
        var watch = new RootWatch(events, path => path is "temporary" or "old", known);
        var checks = BoundaryChecks with
        {
            Parent = p => p.ParentId == 1 && p.Parent == "" ||
                p.ParentId == 6 && p.Parent == "other/parent",
            Gone = id => id != 4,
            Confirm = (ids, _) => ids.SetEquals([1, 2, 3, 4, 6, 7, 8, 9, 10])
        };
        static string? Resolve(FileWrite file, bool directory) =>
            file.Child == 4 && file.ParentId == 1 && !directory ? "new" : null;
        var batch = RootForest();
        var plan = Assert.NotNull(batch.CheckBoundaries([], true, Resolve, checks, watch: watch));
        Assert.True(plan.RootChanged);
        List<PathChange> paths = [.. events];
        var unseen = new List<UInt128>();
        plan.Apply(paths, unseen.Add);
        Assert.Equal((UInt128)4, Assert.Single(unseen));
        Assert.DoesNotContain(paths, item => item.Path.Length == 0);
        Assert.Contains(new("other/parent", ChangeKind.Removed), paths);
        Assert.Contains(new("new", ChangeKind.Removed), paths);
        var cache = new TrackedCache(GitIndex.Parse(Create(2,
            [Entry("keep"), Entry("new"), Entry("old/missing"), Entry("other/parent/lost"),
             Entry("temporary/alias")])));
        var data = new byte[5 * 20];
        for (int i = 0; i < 5; i++)
        {
            WriteInt32LittleEndian(data.AsSpan(i * 20), i);
            WriteUInt128LittleEndian(data.AsSpan(i * 20 + 4), (uint)(100 + i));
        }
        Assert.True(cache.Apply(data, []));
        cache.Invalidate(paths);
        Assert.Equal((byte)1, cache.Bitmap()[0]);

        foreach (var bad in new[]
        {
            watch with { Known = null }, watch with { Missing = p => p == "old" },
            watch with { Paths = events[1..] }, watch with { Paths = events[..^1] },
            watch with { Paths = [.. events, new("temporary", ChangeKind.Removed)] },
            watch with { Paths = [.. events, new("old/new", ChangeKind.Added)] },
            watch with { Paths = [.. events[..^1], new("Old", ChangeKind.Removed)] },
            watch with { Paths = [new("TEMPORARY", ChangeKind.Added), .. events[1..]] },
            watch with { Paths = [new(".git", ChangeKind.Removed), .. events] }
        })
            Assert.Null(batch.CheckBoundaries([], true, Resolve, checks, watch: bad));
        Assert.Equal(GapDetailCode.BoundaryRoot, batch.BoundaryFailure);
        Assert.Null(batch.CheckBoundaries([], true, Resolve, checks));
        Assert.Null(batch.CheckBoundaries([], true, Resolve, checks with
            { Gone = id => id != 3 }, watch: watch));
        Assert.Null(batch.CheckBoundaries([], true, Resolve, checks with
            { Parent = p => p.ParentId != 1 }, watch: watch));
        Assert.Null(batch.CheckBoundaries([], true, Resolve, checks with
            { Confirm = (_, _) => false }, watch: watch));
        Assert.Null(RootForest(move: true).CheckBoundaries([], true, Resolve, checks, watch: watch));
    }

    [Fact]
    public void DirectoryBoundaryRevokesMixedTreesAndAliasesAcrossPendingFill()
    {
        const FileAttributes file = FileAttributes.Archive, dir = FileAttributes.Directory;
        (uint Parent, uint Child, uint Reason, FileAttributes Attr)[] rows =
        [
            (20, 21, 0x1000, file), (12, 13, DeleteClose, file), (11, 12, DeleteClose, dir),
            (20, 21, 0x2000, file), (10, 11, DeleteClose, dir), (10, 14, 0x80000100, dir),
            (14, 15, 0x80000100, file), (20, 21, 0x80002000, file)
        ];
        var batch = new ImportedDirectories();
        var page = Page(100, 100 + rows.Length,
            rows.Select(row => ((ushort)3, (UInt128)row.Parent)).ToArray());
        for (int i = 0; i < rows.Length; i++)
        {
            var (parent, child, reason, attr) = rows[i];
            var record = page.AsSpan(8 + i * 80);
            WriteUInt128LittleEndian(record[8..], child);
            WriteUInt32LittleEndian(record[56..], reason);
            WriteUInt32LittleEndian(record[68..], (uint)attr);
            batch.Record(new(parent, true), child, reason, attr);
        }

        var cache = new TrackedCache(GitIndex.Parse(Create(2,
            [Entry("a/deep/item"), Entry("b/item"), Entry("keep"),
             Entry("old/create"), Entry("old/delete"), Entry("old/rename")])));
        UInt128[] ids = [31, 32, 33, 15, 13, 21];
        byte[] data = new byte[20 * ids.Length];
        for (int i = 0; i < ids.Length; i++)
        {
            WriteInt32LittleEndian(data.AsSpan(i * 20), i);
            WriteUInt128LittleEndian(data.AsSpan(i * 20 + 4), ids[i]);
        }
        Assert.True(cache.Apply(data, []));
        var fills = new CacheFills();
        var ticket = fills.Begin(1, CacheKind.Tracked, "stat", false);
        void Observe(UInt128 id) { cache.Invalidate(id); fills.Observe(id); }
        var clock = new TestClock();
        var budget = new ReadBudget(clock);
        var parents = new ParentId[4];
        long cursor = 100;
        int count = 0;
        Assert.True(JournalFence.ParsePage(page, ref cursor, parents, ref count,
            ref budget, out _, observeFile: Observe));
        Assert.Equal((byte)0b001111, cache.Bitmap()[0]);
        Assert.Equal(3, count);
        foreach (var parent in parents.AsSpan(0, count))
            batch.Locate(parent, parent.Value == 20 ? "b" : parent.Value == 10 ? "a" : "a/14");

        var checks = BoundaryChecks with
        {
            Gone = id => id == 11 || id == 12 || id == 13,
            Confirm = (members, _) => members.SetEquals([10, 11, 12, 13, 14, 15, 20, 21])
        };
        var plan = Assert.NotNull(batch.CheckBoundaries([], true, BoundaryName, checks));
        List<PathChange> paths = [];
        plan.Apply(paths, Observe);
        Assert.Contains(new("a", ChangeKind.Removed), paths);
        Assert.Contains(new("b", ChangeKind.Removed), paths);
        cache.Invalidate(paths);
        fills.Observe(paths);
        Assert.Equal((byte)0b000100, cache.Bitmap()[0]);
        Assert.NotNull(fills.Take(1, ticket, out var changed, out var delta));
        Assert.True(changed.IsSupersetOf([13, 15, 21]));
        Assert.True(cache.Apply(data, changed, delta));
        Assert.Equal((byte)0b000100, cache.Bitmap()[0]);

        foreach (uint id in new uint[] { 11, 12, 13 })
            Assert.Null(batch.CheckBoundaries([], true, BoundaryName, checks with { Gone = x => x != id }));
        Assert.Null(batch.CheckBoundaries([], true,
            (child, directory) => directory ? "a/other" : BoundaryName(child, false), checks));
        Assert.Null(batch.CheckBoundaries([], true, BoundaryName, checks with { Parent = _ => false }));
        Assert.Null(batch.CheckBoundaries([], true, BoundaryName, checks with { Confirm = (_, _) => false }));
        budget.Extend();
        Assert.Null(batch.CheckBoundaries([], true, BoundaryName, checks with
        {
            Confirm = (_, _) => { clock.Milliseconds = 100; return true; }
        }, budget));
    }
}
