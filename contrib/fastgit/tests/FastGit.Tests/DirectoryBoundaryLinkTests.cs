using static FastGit.ImportedDirectories;
using static FastGit.JournalFence;

namespace FastGit;

public sealed partial class JournalFenceTests
{
    // Two LINK records can leave one or three names. In the next batch
    // the file may instead have gone away with a final DELETE. Neither
    // case can borrow a name from the independent, disappearing tree.
    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public void DirectoryBoundaryCombinesLocalLinksWithDeletedTrees(bool deleted, bool multiple)
    {
        var index = GitIndex.Parse(IndexFixture.Create(2, [
            IndexFixture.Entry("alias"), IndexFixture.Entry("cache/old"), IndexFixture.Entry("cache/sub/item"),
            IndexFixture.Entry("keep"), IndexFixture.Entry("runs/old/file"), IndexFixture.Entry("runs/sibling")
        ]));
        var cache = new ReplayCache(index, SeedReplay(19, 71, 72, 73, 74, 75));
        List<Row> rows = [
            new(20, 18, Deleted), .. Written(20, 19), new(20, 19, LinkClose),
            new(241, 230, Deleted), new(20, 19, LinkClose), new(249, 241, Deleted, Dir)
        ];
        if (deleted) rows.Add(new(20, 19, Deleted));
        var batch = new ImportedDirectories();
        var budget = new ReadBudget(new TestClock(), largeRead: true);
        var parents = ReadReplay([.. rows], 100, 2, ref budget, cache.Observe, batch, out var closing);
        Assert.Null(closing);
        var edits = new FileEdits();
        foreach (var parent in parents)
        {
            if (!parent.DeletedSubtree) edits.ObserveParent(parent, "cache");
            batch.Locate(parent, parent.DeletedSubtree ? "runs" : "cache");
        }
        var byId = cache.Bits;
        Assert.Equal(0b111110, byId);
        List<PathChange> paths = [new("runs/old", ChangeKind.Removed)];
        string[] names = ["cache/a", "cache/b", "cache/c"];
        if (multiple) paths.AddRange(names.Select(n => new PathChange(n, ChangeKind.Added)));
        var original = paths.ToArray();
        var checks = new LateWriteChecks(
            id => id == Id(241) || id == Id(230) || id == Id(18) || deleted && id == Id(19),
            file => file.ParentId == Id(20) && file.Parent == "cache" ||
                file.ParentId == Id(249) && file.Parent == "runs", _ => false,
            (ids, _) => ids.SetEquals([Id(20), Id(18), Id(19), Id(249), Id(241), Id(230)]),
            new(paths, (file, _) => multiple && file.Child == Id(19) ? names : null));
        var watch = new RootWatch(paths, _ => false, LinkParents: edits.LinkParents);
        BoundaryPlan? Check(LateWriteChecks verify) =>
            batch.CheckBoundaries(multiple ? [] : ["cache"], true,
                (file, _) => !deleted && !multiple && file.Child == Id(19) ? names[0] : null,
                verify, budget, watch);
        var plan = Assert.NotNull(Check(checks));
        Assert.Equal(original, paths);
        Assert.Equal(["cache", "runs"], plan.Scopes.Select(p => p.Path).Order());
        Assert.All(plan.Scopes, p => Assert.Equal(ChangeKind.Removed, p.Kind));
        Assert.Null(Check(checks with { Confirm = (_, _) => false }));
        Assert.Equal(GapDetailCode.BoundarySuffix, batch.BoundaryFailure);
        Assert.Null(Check(checks with { Parent = f => f.ParentId != Id(20) }));
        Assert.Equal(GapDetailCode.LateLinkParent, batch.BoundaryFailure);
        Assert.Null(Check(checks with { Gone = id => id != Id(18) }));
        if (multiple)
        {
            paths.RemoveAt(paths.Count - 1);
            Assert.Null(Check(checks));
            Assert.Equal(GapDetailCode.LateLinkNotifications, batch.BoundaryFailure);
            paths.Add(original[^1]);
        }
        plan.Apply(paths, cache.Observe);
        Assert.Equal(new ReplayResult("scoped", byId, 8, 8), cache.Finish("scoped", paths, byId));
    }

    [Fact]
    public void DirectoryBoundaryRejectsPartialOrSharedLinkHistories()
    {
        BoundaryPlan? Check(string owner, uint[] reasons, params LinkRecord[] other)
        {
            var batch = new ImportedDirectories();
            foreach (var row in other)
                batch.Record(new(row.Parent, true), row.Child, row.Reason, row.Attributes);
            foreach (var reason in reasons) batch.Record(LinkFolder, LinkedId, reason, Archive);
            batch.Record(new(11, true), 14, Deleted, Archive);
            batch.Record(new(10, true), 11, Deleted, Dir);
            batch.Locate(new(10, true) { DeletedSubtree = true }, "runs");
            batch.Locate(LinkFolder, owner);
            batch.Locate(new(30, true), null);
            return batch.CheckBoundaries([], true, BoundaryName,
                BoundaryChecks with { Watch = new([], (_, _) => null) },
                watch: new([], _ => false, LinkParents: new HashSet<string> { owner }));
        }
        Assert.NotNull(Check("cache", LinkReasons));
        Assert.Null(Check(".git", LinkReasons));
        Assert.Null(Check("", LinkReasons));
        Assert.Null(Check("cache", [LinkClose]));
        Assert.Null(Check("cache", LinkReasons[1..]));
        Assert.Null(Check("cache", [.. LinkReasons, Deleted, LinkClose]));
        Assert.Null(Check("cache", LinkReasons, new LinkRecord(11, LinkedId, Deleted)));
        Assert.Null(Check("cache", LinkReasons, new LinkRecord(30, LinkedId, 0x80000002)));
        Assert.Null(Check("cache", LinkReasons, new LinkRecord(12, 14, Deleted)));
        Assert.Null(Check("cache", LinkReasons, new LinkRecord(30, 12, 0x100, Dir)));
        Assert.Null(Check("cache", LinkReasons, new(10, 15, 0x1000, Dir),
            new(10, 15, 0x2000, Dir), new(10, 15, 0x80002000, Dir)));
        foreach (var code in new[] { GapDetailCode.LateLinkHistory, GapDetailCode.LateLinkParent,
                     GapDetailCode.LateLinkIdentity, GapDetailCode.LateLinkNotifications })
            Assert.Equal(code.Text(), ActivityEntry.SafeBoundaryDetail(code.Text()));
    }

    private static ImportedDirectories LinkedBoundary(bool close = true)
    {
        const FileAttributes dir = FileAttributes.Directory, file = FileAttributes.Archive;
        var batch = new ImportedDirectories();
        // Two exterior files, one later deleted. LinkedId and the first
        // local directory share a low half but have distinct physical IDs.
        foreach (uint reason in LinkReasons)
            batch.Record(new(30, true), LinkedId, reason, file);
        for (uint id = 10; id < 13; id++)
        {
            batch.Record(new(id, true), id + 1, 0x100, dir);
            batch.Record(new(id, true), id + 1, 0x80000100, dir);
        }
        foreach (uint reason in LinkReasons)
            batch.Record(new(30, true), ExteriorId, reason, file);
        for (uint id = 12; id >= 10; id--)
            batch.Record(new(id, true), id + 1, DeleteClose, dir);
        batch.Record(new(30, true), ExteriorId, DeleteClose, file);
        foreach (uint reason in new uint[] { 0x100, 0x80000100, 2 })
            batch.Record(new(10, true), 14, reason, file);
        if (close) batch.Record(new(10, true), 14, 0x80000002, file);
        batch.Locate(new(10, true) { DeletedSubtree = true }, "a");
        batch.Locate(new(30, true), null);
        return batch;
    }

    private static LateWriteChecks LinkedBoundaryChecks => new(
        id => id == 11 || id == 12 || id == 13 || id == ExteriorId,
        file => file.Parent == "a" && file.ParentId == 10,
        id => id == 30 || id == 31,
        (ids, _) => ids.SetEquals([10, 11, 12, 13, 14, 30, 31, LinkedId, ExteriorId]),
        new([], (_, _) => null, (id, parents, _) =>
        {
            parents.Add(31); // A live name predating the journal interval.
            return id == LinkedId && parents.Contains(30);
        }));

    [Fact]
    public void DirectoryBoundaryConfirmsTheTreeAndExteriorLinksTogether()
    {
        var batch = LinkedBoundary();
        var checks = LinkedBoundaryChecks;
        var plan = Assert.NotNull(batch.CheckBoundaries([], true, BoundaryName, checks));
        Assert.Equal(new PathChange("a", ChangeKind.Removed), Assert.Single(plan.Scopes));
        Assert.Empty(plan.Unseen);

        foreach (var failed in new[]
        {
            checks with { Watch = null },
            checks with { Watch = checks.Watch!.Value with { Outside = (_, _, _) => false } },
            checks with { Gone = id => id != ExteriorId },
            checks with { Outside = id => id != 31 },
            checks with { Confirm = (_, _) => false }
        })
            Assert.Null(batch.CheckBoundaries([], true, BoundaryName, failed));
        Assert.Null(LinkedBoundary(false).CheckBoundaries([], true, BoundaryName, checks));
        batch.RejectIncompleteJournal();
        Assert.Null(batch.CheckBoundaries([], true, BoundaryName, checks));
    }

    [Fact]
    public void DirectoryBoundaryRejectsLinkEvidenceCrossingTheLocalTree()
    {
        // Even an otherwise matched watch parent cannot lend its file
        // or directory ID to a linked file outside the watch.
        var checks = LinkedBoundaryChecks with { Confirm = (_, _) => true };
        foreach (var row in new LinkRecord[]
        {
            new(20, LinkedId, 0x80000002), new(20, LinkedId, LinkClose),
            new(10, LinkedId, LinkClose), new(30, 14, LinkClose),
            new(30, LinkedId, 0x80010002), new(30, LinkedId, 2),
            new(30, ExteriorId, LinkClose), new(30, 20, 0x1000, FileAttributes.Directory)
        })
        {
            var batch = LinkedBoundary();
            batch.Record(new(row.Parent, true), row.Child, row.Reason, row.Attributes);
            batch.Locate(new(20, true), "matched");
            Assert.Null(batch.CheckBoundaries([], true, BoundaryName, checks));
        }
    }
}
