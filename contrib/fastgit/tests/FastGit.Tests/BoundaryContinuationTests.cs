using static FastGit.ImportedDirectories;
using static FastGit.IndexFixture;
using static FastGit.JournalFence;

namespace FastGit;

public sealed partial class JournalFenceTests
{
    [Fact]
    public void DirectoryBoundaryContinuationVerifiesBothSidesOfAReplacement()
    {
        Row[] tail = [.. Written(12, 14), new(12, 13, Deleted), .. Renamed(12, 12, 14)];
        var expected = new ReplayResult("scoped", 0b111011, 0b100010, 0b100010);
        Assert.Equal(expected, ReplayContinuation(tail, replace: true));
        Assert.Equal(expected, ReplayContinuation(tail, replace: true, width: 64));
        Assert.Equal(expected, ReplayContinuation(tail, replace: true, fault: "independent"));
        // A name still in the live set can be reused only after a verified deletion.
        Row[] noDelete = [.. tail[..3], .. tail[4..]];
        Assert.Equal(expected, ReplayContinuation(tail, replace: true, liveBefore: true));
        Assert.Equal("fallback", ReplayContinuation(noDelete, replace: true, liveBefore: true).Decision);

        foreach (string fault in new[] { "not-gone", "missing", "wrong-parent", "prior-use",
            "late", "journal", "timeout", "partial-move", "empty-directory", "history-budget", "moved" })
            Assert.Equal("fallback", ReplayContinuation(tail, replace: true, fault: fault).Decision);
        foreach (Row[] invalid in new Row[][]
        {
            [], noDelete, [tail[0], .. tail],
            [.. tail[..5], tail[6]], // missing NEW_NAME
            [tail[0] with { Source = 1 }, .. tail[1..]],
            [new(90, 14, 1), .. tail], [.. tail, new(90, 14, 1)]
        })
            Assert.Equal("fallback", ReplayContinuation(invalid, replace: true).Decision);
    }

    [Fact]
    public void DirectoryBoundaryContinuationRequiresClosedParentsAndReopensEachWriter()
    {
        Row[] tail =
        [
            new(12, 15, 0x100, Dir), new(12, 15, 0x80000100, Dir),
            new(15, 14, 0x100), new(12, 16, 0x100), new(12, 16, 0x102)
        ];
        Assert.Equal(new ReplayResult("scoped", 0b111011, 0b100000, 0b100000), ReplayContinuation(tail));
        Assert.Equal("fallback", ReplayContinuation([tail[0], .. tail[2..]]).Decision);
        Assert.Equal("fallback", ReplayContinuation([tail[0], tail[2], tail[1], .. tail[3..]]).Decision);
        Assert.Equal("fallback", ReplayContinuation(tail, fault: "missing").Decision);
        Assert.Equal("fallback", ReplayContinuation(tail, fault: "missing-sibling").Decision);
    }

    [Fact]
    public void DirectoryBoundaryContinuationKeepsARewriteInItsOriginalParent()
    {
        Row[] tail = [new(12, 13, 4), new(12, 13, 6), new(12, 13, 0x80000006)];
        Assert.Equal(new ReplayResult("scoped", 0b111011, 0b100011, 0b100011), ReplayContinuation(tail));
        Assert.Equal("fallback", ReplayContinuation([tail[0], tail[1] with { Parent = 90 }, tail[2]]).Decision);
    }

    [Fact]
    public void DirectoryBoundaryContinuationRequiresARevokedParent()
    {
        // The identity of runs2 anchors runs2/branch. Its other children
        // are still cached, so a new file there cannot join the proof.
        Assert.Equal(new ReplayResult("scoped", 0b111011, 0b100010, 0b100010),
            ReplayContinuation([new(18, 14, 0x100)], anchor: true));
        Assert.Equal("fallback", ReplayContinuation([new(90, 14, 0x100)], anchor: true).Decision);
    }

    // Directory 11 moves within runs. Its sibling 12 is a newly closed
    // directory with an already written file. The initial read observes
    // ID 13, while only the continuation can retire aliases of 14 and 16.
    private static ReplayResult ReplayContinuation(Row[] tail, bool replace = false,
        string? fault = null, int width = 1, bool anchor = false, bool liveBefore = false)
    {
        uint owner = fault == "moved" ? 11u : 10u;
        string build = owner == 11 ? "runs/live/build" : "runs/build";
        Row[] rows =
        [
            new(10, 11, 0x1000, Dir), new(10, 11, 0x2000, Dir), new(10, 11, 0x80002000, Dir),
            new(owner, 12, 0x100, Dir), new(owner, 12, 0x80000100, Dir), .. Written(12, 13)
        ];
        if (replace) rows = [.. rows, .. Renamed(12, 12, 13)];
        if (anchor) rows = [.. rows, new(90, 18, 0x100, Dir), new(90, 18, 0x80000100, Dir),
            .. Written(18, 19)];
        if (fault == "partial-move") rows = [.. rows[..2], .. rows[3..]];
        if (fault == "prior-use") rows = [new(90, 14, 0x80000002), .. rows];
        if (fault == "empty-directory") rows = [.. rows, new(10, 30, Deleted, Dir)];

        var cache = new ReplayCache(GitIndex.Parse(Create(2, [
            Entry("alias/a"), Entry("alias/b"), Entry("alias/old"),
            Entry("runs/build/item"), Entry("runs/old/item"), Entry("runs2/neighbor")
        ])), SeedReplay(14, 16, 13, 50, 51, 52));
        var clock = new TestClock();
        var budget = new ReadBudget(clock, largeRead: true);
        budget.Extend(busy: true);
        var batch = new ImportedDirectories();
        var start = new Watermark(1, 100, 100);
        var end = start with { Next = start.Next + rows.Length };
        var mark = end with { Next = end.Next + tail.Length };
        foreach (var parent in ReadReplay(rows, start.Next, width, ref budget, cache.Observe, batch, out _))
            batch.Locate(parent, (uint)(parent.Value >> 80) switch
            {
                10 => "runs", 11 => "runs/live", 12 => build, 18 => "runs2/branch", 90 => "runs2",
                _ => throw new InvalidOperationException()
            });
        byte byId = cache.Bits;
        bool reopened = false;
        string? Resolve(FileWrite file, bool directory)
        {
            if (file.Child == Id(14))
            {
                reopened = true;
                if (fault == "timeout") clock.Milliseconds = 1_000;
                if (fault == "missing") return null;
                if (fault == "wrong-parent") return "runs/wrong";
            }
            return ((uint)(file.Child >> 80), directory) switch
            {
                (11, true) => "runs/live", (12, true) => build,
                (13, false) when !replace || liveBefore => build + "/item",
                (14, false) when anchor => file.Parent + "/new",
                (14, false) => replace ? build + "/item" : "runs/build/sub/new",
                (15, true) => "runs/build/sub",
                (16, false) when fault != "missing-sibling" => "runs/build/other",
                (18, true) => "runs2/branch", (19, false) => "runs2/branch/first",
                _ => null
            };
        }
        // A final journal query must also cover changes racing the reopen.
        Watermark? Query() => !reopened ? mark : fault switch
        {
            "late" or "independent" => mark with { Next = mark.Next + 1 },
            "history-budget" => mark with { Next = mark.Next + ReadBudget.MaxHistoryBytes },
            "journal" => mark with { Journal = 2 },
            _ => mark
        };
        ReadOnlyMemory<byte> Read(long at)
        {
            if (at == mark.Next)
            {
                if (fault == "independent") return ReplayPage(at, [new(90, 91, 1)]);
                // The first seven records already consumed part of the history budget.
                Assert.Equal("late", fault);
                return ReplayPage(at, [new(90, 14, 1)]);
            }
            int offset = (int)(at - end.Next);
            return ReplayPage(at, tail.AsSpan(offset, Math.Min(width, tail.Length - offset)));
        }
        var checks = BoundaryChecks with
        {
            Gone = id => id == Id(30) || id == Id(13) && fault != "not-gone",
            Confirm = (ids, limit) => CheckRotationSuffix(start, end, limit, ids, Read, Query)
        };
        var watch = new RootWatch([], _ => false);
        HashSet<string> unmatched = anchor ? ["runs2/branch"] : [];
        if (fault == null) Assert.Null(batch.CheckBoundaries(unmatched, false, Resolve, checks, budget, watch));
        var plan = batch.CheckBoundaries(unmatched, false, Resolve, checks, budget, watch,
            follow: (ids, limit, extend) => CheckRotationSuffix(start, end, limit, ids, Read, Query, extend: extend));
        Assert.Equal(byId, cache.Bits);
        List<PathChange> paths = [];
        if (plan == null) return cache.Finish("fallback", paths, byId);
        Assert.False(plan.Value.RootChanged);
        Assert.Equal(anchor ? ["runs", "runs2/branch"] : ["runs"],
            plan.Value.Scopes.Select(p => p.Path).Order().ToArray());
        Assert.All(plan.Value.Scopes, p => Assert.Equal(ChangeKind.Removed, p.Kind));
        plan.Value.Apply(paths, cache.Observe);
        return cache.Finish("scoped", paths, byId);
    }
}
