using static FastGit.ImportedDirectories;
using static FastGit.IndexFixture;
using static FastGit.JournalFence;

namespace FastGit;

public sealed partial class JournalFenceTests
{
    [Fact]
    public void DirectoryBoundaryKeepsAnIndependentCloseSeparateFromTheRootWitness()
    {
        const long from = 104;
        Row[] rows = [
            .. Written(41, 42), new(41, 42, LinkClose),
            new(10, 9, 0x1000, Dir), new(10, 9, 0x2000, Dir), new(10, 9, 0x80002000, Dir),
            new(0, 42, DeleteClose)
        ];
        DeferredDeletes Capture(ImportedDirectories batch)
        {
            var budget = new ReadBudget(new TestClock(), largeRead: true);
            // Keep the old ID deliberately, even for the closing file.
            // The proof must still reject the overlap on its own.
            ReadReplay(rows.AsSpan(4), from, 1, ref budget, _ => { }, batch, out var pending);
            batch.Locate(new(Id(10), true), "");
            var history = Assert.IsType<DeferredDeletes>(pending);
            long at = 100;
            Assert.True(history.Replay(ReplayPage(at, rows), ref at, 108, collectRemoved: true));
            return history;
        }
        static bool Confirm(DeferredDeletes history) =>
            history.Confirm(id => id == Id(41), [(@"E:\other", new(1, Id(41)))], _ => new(1, Id(60)));

        var batch = new ImportedDirectories();
        var closes = Capture(batch);
        var index = GitIndex.Parse(Create(2, [Entry("old/a")]));
        BoundaryPlan? Check(uint witness)
        {
            var tracked = new TrackedCache(index);
            Assert.True(tracked.Apply(SeedReplay(witness), [], singleLink: false));
            var watch = new RootWatch([new("old", ChangeKind.RenamedFrom), new("new", ChangeKind.RenamedTo)],
                path => path == "old", Tracked: tracked, PriorChild: _ => "new/a");
            return batch.CheckBoundaries([], false, (_, _) => "new", BoundaryChecks, watch: watch);
        }
        Assert.False(batch.VerifyTerminals(closes, from));
        Assert.True(Confirm(closes));
        batch.VerifyLateTerminals(closes, from);
        Assert.Null(Check(43));
        Assert.False(batch.VerifyTerminals(closes, from - 1));
        Assert.True(batch.VerifyTerminals(closes, from));
        Assert.True(Assert.NotNull(Check(43)).RootChanged);
        Assert.Null(Check(42));
        Assert.Null(Check(41));
        var other = Capture(new());
        Assert.True(Confirm(other));
        Assert.False(batch.VerifyTerminals(other, from));
        Assert.Null(Check(43));
        Assert.True(batch.VerifyTerminals(closes, from));
        closes.Rewind();
        Assert.Null(Check(43));
    }

    [Fact]
    public void DirectoryBoundaryCanBindAnUnknownRootNameByAnUnchangedDirectChild()
    {
        var index = GitIndex.Parse(Create(2, [
            Entry("keep"), Entry("new/other"), Entry("old/a"), Entry("old/b")
        ]));
        var seed = SeedReplay(41, 42, 43, 44);
        var tracked = new TrackedCache(index);
        Assert.True(tracked.Apply(seed, [], singleLink: false));
        var before = new PathChange("old", ChangeKind.RenamedFrom);
        var after = new PathChange("new", ChangeKind.RenamedTo);
        var edit = new PathChange("new/b", ChangeKind.Modified);
        var names = new RootWatch([before, after, edit], path => path == "old", Tracked: tracked,
            PriorChild: file => file == new FileWrite("new", Id(43), Id(9), true) ? "new/a" : null);
        var rows = new Row[] {
            new(10, 9, 0x1000, Dir), new(10, 9, 0x2000, Dir), new(10, 9, 0x80002000, Dir),
            new(9, 44, 2), new(9, 44, 0x80000002)
        };
        BoundaryPlan? Check(RootWatch watch, Row? extra = null, string edited = "new/b",
            bool suffix = true)
        {
            var batch = new ImportedDirectories();
            foreach (var row in rows)
                batch.Record(new(Id(row.Parent), true), Id(row.Child), row.Reason, row.Attributes);
            if (extra is { } use)
                batch.Record(new(Id(use.Parent), true), Id(use.Child), use.Reason, use.Attributes);
            batch.Locate(new(Id(10), true), "");
            batch.Locate(new(Id(9), true), "new");
            batch.Locate(new(Id(7), true), null);
            return batch.CheckBoundaries([], false, (_, directory) => directory ? "new" : edited,
                BoundaryChecks with
                {
                    Confirm = (ids, _) => suffix && ids.SetEquals([Id(10), Id(9), Id(43), Id(44)])
                }, watch: watch);
        }
        var plan = Assert.NotNull(Check(names));
        Assert.True(plan.RootChanged);
        var cache = new ReplayCache(index, seed);
        cache.Observe(Id(44));
        var changes = names.Paths.ToList();
        plan.Apply(changes, cache.Observe);
        Assert.Equal(new ReplayResult("scoped", 7, 1, 1), cache.Finish("scoped", changes, cache.Bits));
        Assert.Null(Check(names, suffix: false));
        Assert.Null(Check(names, edited: "new/A"));
        foreach (var invalid in new[] {
            names with { PriorChild = _ => null }, names with { PriorChild = _ => "new/A" },
            names with { Tracked = null }, names with { Missing = _ => false },
            names with { Paths = [before, edit, after] },
            names with { Paths = [before, after, new("new/a", ChangeKind.Modified)] },
            names with { Paths = [before, after, new("NEW/other", ChangeKind.Modified)] },
            names with { Paths = [new("old/a", ChangeKind.Removed), before, after] }
        })
            Assert.Null(Check(invalid));
        foreach (var invalid in new Row[] {
            new(7, 43, 0x80000000), new(43, 51, 0x100), new(7, 50, LinkClose),
            new(7, 51, 0x100, Dir), new(10, 9, 0x80002000, Dir)
        })
            Assert.Null(Check(names, invalid));
        tracked.Invalidate(Id(43));
        Assert.Null(Check(names));
    }

    [Fact]
    public void DirectoryBoundaryUsesOnlyTheFirstUnambiguousVerifiedDirectSlot()
    {
        static TrackedCache Seed(string a, string b)
        {
            var cache = new TrackedCache(GitIndex.Parse(Create(2, [Entry(a), Entry(b)])));
            Assert.True(cache.Apply(SeedReplay(3, 4), [], win32Names: true));
            return cache;
        }
        Assert.Null(Seed("Old/a", "old/b").FirstDirectChild("old"));
        Assert.Null(Seed("Old/a", "Old/b").FirstDirectChild("old"));
        Assert.Null(Seed("old/a/item", "old/b").FirstDirectChild("old"));
        Assert.Null(Seed("old/.gitignore", "old/b").FirstDirectChild("old"));
        Assert.Null(Seed("old/一", "old/二").FirstDirectChild("old"));
        var cache = Seed("old/a", "old/b");
        Assert.Equal((Id(3), "a"), Assert.NotNull(cache.FirstDirectChild("old")));
        cache.Transition(GitIndex.Parse(Create(2, [Entry("a"), Entry("old/a"), Entry("old/b")])), []);
        Assert.Equal((Id(3), "a"), Assert.NotNull(cache.FirstDirectChild("old")));
        cache.Invalidate(Id(3));
        Assert.Null(cache.FirstDirectChild("old"));
    }
}
