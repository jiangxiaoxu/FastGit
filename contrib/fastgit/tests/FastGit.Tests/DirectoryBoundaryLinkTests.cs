using static FastGit.ImportedDirectories;
using static FastGit.JournalFence;

namespace FastGit;

public sealed partial class JournalFenceTests
{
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
