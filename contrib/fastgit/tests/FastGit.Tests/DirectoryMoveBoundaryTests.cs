using static System.Buffers.Binary.BinaryPrimitives;
using static FastGit.ImportedDirectories;
using static FastGit.JournalFence;

namespace FastGit;

public sealed partial class JournalFenceTests
{
    [Fact]
    public void DirectoryBoundaryRequiresIndependentHistoryForEachParentlessClose()
    {
        var batch = new ImportedDirectories();
        var closes = new DeferredDeletes();
        Assert.True(closes.Add(42, 800));
        long at = 100;
        void Replay(uint child, uint parent, uint reason, bool directory)
        {
            var page = ChildPage(at, 3, child, parent, reason, directory);
            if (!directory) WriteUInt32LittleEndian(page.AsSpan(8 + 68), 0x20);
            Assert.True(closes.Replay(page, ref at, 900, collectRemoved: true));
            if (directory) batch.Record(new(parent, true), child, reason, FileAttributes.Directory);
        }
        foreach (uint reason in new uint[] { 0x100, 0x102, 0x80000102, LinkClose })
            Replay(42, 41, reason, false);
        foreach (uint reason in new uint[] { 0x1000, 0x2000, 0x80002000 })
            Replay(3, 2, reason, true);
        Replay(42, 0, DeleteClose, false);
        batch.RecordTerminal();
        batch.Locate(new(2, true), "stable");
        BoundaryPlan? Check() => batch.CheckBoundaries([], true, BoundaryName, BoundaryChecks,
            watch: new([], _ => false));
        Assert.Null(Check());
        Assert.False(batch.VerifyTerminals(closes, 500));
        Assert.True(closes.Confirm(id => id == 41, [(@"E:\elsewhere", new(1, 41))], _ => new(1, 60)));
        Assert.False(batch.VerifyTerminals(closes, 400));
        Assert.Null(Check());
        Assert.True(batch.VerifyTerminals(closes, 500));
        Assert.Equal("stable", Assert.Single(Assert.NotNull(Check()).Scopes).Path);
        batch.RejectIncompleteJournal();
        Assert.Null(Check());
    }

    [Fact]
    public void DirectoryBoundaryDefersLargeLocalMovesBeforeDrainingTheWatch()
    {
        var clock = new TestClock();
        var budget = new ReadBudget(clock);
        var batch = new ImportedDirectories();
        foreach (uint reason in new uint[] { 0x1000, 0x2000, 0x80002000 })
            batch.Record(new(1, true), 2, reason, FileAttributes.Directory);
        batch.Locate(new(1, true), "area");
        batch.Locate(new(2, true), "area/live");
        for (uint i = 0; i < 20; i++) batch.Record(new(2, true), 3, 0x80000002, FileAttributes.Archive);
        Assert.False(batch.NeedsMoveRead(budget));
        for (uint i = 4; i <= 12; i++) batch.Record(new(2, true), i, 0x80000002, FileAttributes.Archive);
        Assert.True(batch.NeedsMoveRead(budget));
    }

    [Fact]
    public void DirectoryBoundaryCoversMovesAndNestedDeletesInOneSuffix()
    {
        const FileAttributes dir = FileAttributes.Directory, file = FileAttributes.Archive;
        var batch = new ImportedDirectories();
        batch.Record(new(1, true), 3, 0x100, dir);
        batch.Record(new(1, true), 3, 0x80000100, dir);
        batch.Record(new(4, true), 5, DeleteClose, file);
        batch.Record(new(3, true), 4, DeleteClose, dir);
        batch.Record(new(1, true), 3, 0x1000, dir);
        batch.Record(new(1, true), 6, 0x1000, dir);
        batch.Record(new(1, true), 3, 0x2000, dir);
        batch.Record(new(2, true), 6, 0x2000, dir);
        batch.Record(new(1, true), 3, 0x80002000, dir);
        batch.Record(new(2, true), 6, 0x80002000, dir);
        batch.Record(new(3, true), 7, 0x80000100, file);
        batch.Record(new(8, true), 9, 0x80000002, file);
        batch.Locate(new(1, true), "a");
        batch.Locate(new(2, true), "b");
        batch.Locate(new(3, true) { DeletedSubtree = true }, "a/3");
        batch.Locate(new(8, true), "matched");
        var checks = BoundaryChecks with
        {
            Gone = id => id == 4 || id == 5,
            Confirm = (ids, _) => ids.SetEquals([1, 2, 3, 4, 5, 6, 7])
        };
        var watch = new RootWatch([new("b/6", ChangeKind.Added)], _ => false);
        var plan = Assert.NotNull(batch.CheckBoundaries(["a/3"], true, BoundaryName, checks, watch: watch));
        Assert.Equal([new PathChange("a", ChangeKind.Removed), new("b", ChangeKind.Removed)],
            plan.Scopes.OrderBy(p => p.Path).ToArray());
        Assert.Equal((UInt128)7, Assert.Single(plan.Unseen));
        foreach (var invalid in new[]
        {
            checks with { Parent = p => p.ParentId != 1 },
            checks with { Parent = p => p.ParentId != 2 },
            checks with { Gone = id => id != 5 },
            checks with { Confirm = (_, _) => false }
        })
            Assert.Null(batch.CheckBoundaries(["a/3"], true, BoundaryName, invalid, watch: watch));
        Assert.Null(batch.CheckBoundaries(["a/3"], true, (p, d) =>
            p.Child == 3 ? "a/other" : BoundaryName(p, d), checks, watch: watch));
    }

    [Fact]
    public void DirectoryBoundaryRequiresACompleteLocalMoveBetweenStableParents()
    {
        const FileAttributes dir = FileAttributes.Directory;
        static BoundaryPlan? Check(string? from = "left", string? to = "right", uint last = 0x80002000,
            bool ancestor = false, bool deleted = false, bool duplicate = false)
        {
            var batch = new ImportedDirectories();
            batch.Record(new(1, true), 3, 0x1000, dir);
            batch.Record(new(2, true), 3, 0x2000, dir);
            batch.Record(new(2, true), 3, last, dir);
            if (duplicate)
                foreach (uint reason in new uint[] { 0x1000, 0x2000, 0x80002000 })
                    batch.Record(new(2, true), 3, reason, dir);
            if (deleted) batch.Record(new(2, true), 3, DeleteClose, dir);
            if (ancestor)
            {
                foreach (uint reason in new uint[] { 0x1000, 0x2000, 0x80002000 })
                    batch.Record(new(4, true), 2, reason, dir);
                batch.Locate(new(4, true), "other");
            }
            batch.Locate(new(1, true), from);
            batch.Locate(new(2, true), to);
            return batch.CheckBoundaries([], true, BoundaryName, BoundaryChecks,
                watch: new([], _ => false));
        }
        Assert.NotNull(Check());
        Assert.Null(Check(from: null));
        Assert.Null(Check(to: null));
        Assert.Null(Check(from: ".git/objects"));
        Assert.Null(Check(from: ""));
        Assert.Null(Check(to: ""));
        Assert.Null(Check(to: "other/2", ancestor: true));
        Assert.Null(Check(deleted: true));
        Assert.Null(Check(duplicate: true));
        foreach (uint reason in new uint[] { 0x2000, 0x80000000, 0x80002800, 0x80010000 })
            Assert.Null(Check(last: reason));
    }

    [Fact]
    public void DirectoryBoundaryReplaysOnlyTheSameRootDeparture()
    {
        var cursor = new Watermark(5, 80, 100);
        var child = new ParentId(((UInt128)1 << 80) + 3, true);
        DirectoryLocations Replay(Watermark mark)
        {
            var cache = new DirectoryLocations();
            cache.RememberLocal(child, "prior");
            cache.EndBatch();
            cache.BeginBatch(cursor);
            cache.Observe(child, 0x1000, 1, 120);
            cache.Observe(child, 0x2000, 2, 122);
            cache.Observe(child, 0x80002000, 2, 124);
            Assert.NotNull(cache.RootMove);
            cache.EndBatch(DrainOutcome.Deferred, cursor);
            cache.BeginBatch(mark);
            Assert.Null(cache.RootMove);
            return cache;
        }
        var valid = Replay(cursor);
        valid.Observe(child, 0x1000, 1, 120);
        valid.Observe(child, 0x2000, 2, 122);
        valid.Observe(child, 0x80002000, 2, 124);
        Assert.Equal(new DirectoryLocations.Departure(child.Value, 1, 120, "prior"), valid.RootMove);
        valid.EndBatch();
        Assert.Null(valid.RootMove);
        var stale = Replay(cursor with { Next = 101 });
        stale.Observe(child, 0x1000, 1, 120);
        Assert.Null(stale.RootMove);
        foreach (Action<DirectoryLocations> conflict in new Action<DirectoryLocations>[]
        {
            c => c.Observe(child, 0x1000, 1, 119),
            c => c.Observe(child, 0x1000, 7, 120),
            c => c.Observe(new(3, true), 0x1000, 1, 120),
            c => c.Observe(child, 0x100, 1, 119),
            c => c.EndBatch(DrainOutcome.Lost)
        })
        {
            var cache = Replay(cursor);
            conflict(cache);
            cache.Observe(child, 0x1000, 1, 120);
            Assert.Null(cache.RootMove);
        }
    }

    [Fact]
    public void DirectoryBoundaryBindsARootDepartureToItsOldNameAndBothNotifications()
    {
        var batch = new ImportedDirectories();
        batch.Record(new(3, true), 5, 0x80000002, FileAttributes.Archive);
        batch.Record(new(1, true), 3, 0x1000, FileAttributes.Directory);
        batch.Record(new(2, true), 3, 0x2000, FileAttributes.Directory);
        batch.Record(new(2, true), 3, 0x80002000, FileAttributes.Directory);
        batch.Locate(new(1, true), "");
        batch.Locate(new(2, true), "area");
        batch.Locate(new(3, true), "area/3");
        var before = new PathChange("prior", ChangeKind.Removed);
        var after = new PathChange("area/3", ChangeKind.Added);
        var origin = new DirectoryLocations.Departure(3, 1, 120, "prior");
        var watch = new RootWatch([before, after], p => p == "prior", Move: origin);
        BoundaryPlan? Check(RootWatch w) => batch.CheckBoundaries(["area/3"], false, BoundaryName,
            BoundaryChecks with { Confirm = (members, _) => members.SetEquals([1, 2, 3, 5]) }, watch: w);
        var plan = Assert.NotNull(Check(watch));
        Assert.True(plan.RootChanged);
        Assert.Equal(new PathChange("area", ChangeKind.Removed), Assert.Single(plan.Scopes));
        foreach (var bad in new[]
        {
            watch with { Move = null }, watch with { Move = origin with { Child = 4 } },
            watch with { Missing = _ => false }, watch with { Paths = [before] },
            watch with { Paths = [after, before] }, watch with { Paths = [before, after, before] },
            watch with { Paths = [before with { Path = "Prior" }, after] },
            watch with { Paths = [before, after with { Path = "area/other" }] }
        })
            Assert.Null(Check(bad));
    }

    [Fact]
    public void DirectoryBoundaryAcceptsOnlyClosedFileMovesAcrossMixedParents()
    {
        uint[] secured = [0x8000, 0x8800, 0x9800, 0xa800, 0x8000a800, 0x80000000];
        static BoundaryPlan? Check(uint[] sequence, bool exterior = false)
        {
            var batch = new ImportedDirectories();
            for (uint id = 1; id <= 4; id++)
            {
                batch.Record(new(id + 10, true), id + 20, DeleteClose, FileAttributes.Archive);
                batch.Record(new(id, true), id + 10, DeleteClose, FileAttributes.Directory);
                batch.Record(new(id, true), id + 30, 0x80000100, FileAttributes.Directory);
            }
            foreach (uint reason in sequence) batch.Record(new(1, true), 41, reason, FileAttributes.Archive);
            batch.Record(new(2, true), 42, 0x1000, FileAttributes.Archive);
            batch.Record(new(3, true), 42, 0x2000, FileAttributes.Archive);
            batch.Record(new(3, true), 42, 0x80002000, FileAttributes.Archive);
            if (exterior)
            {
                batch.Record(new(50, true), 42, 0x80000002, FileAttributes.Archive);
                batch.Locate(new(50, true), null);
            }
            for (uint id = 1; id <= 4; id++)
                batch.Locate(new(id, true) { DeletedSubtree = true }, $"p{id}");
            return batch.CheckBoundaries([], true, BoundaryName, BoundaryChecks with
            {
                Confirm = (ids, _) => ids.Count == 18 && ids.Contains(42)
            });
        }
        Assert.Equal(4, Assert.NotNull(Check(secured)).Scopes.Count);
        Assert.Null(Check(secured, exterior: true));
        Assert.Null(Check(secured[..4]));
        Assert.Null(Check(secured[1..]));
        Assert.Null(Check([.. secured[..3], 0x2000, 0x80002000]));
    }
}
