using static FastGit.ImportedDirectories;
using static FastGit.JournalFence;

namespace FastGit;

public sealed partial class JournalFenceTests
{
    private readonly record struct LinkRecord(uint Parent, UInt128 Child, uint Reason,
        FileAttributes Attributes = FileAttributes.Archive);

    // Identical low halves. One ID spans a disappearing and a freshly
    // created exterior tree. The other is local only for the first watch.
    private static UInt128 ExteriorId => LinkedId + ((UInt128)1 << 96);
    private static List<LinkRecord> MixedLinks()
    {
        const FileAttributes dir = FileAttributes.Directory;
        List<LinkRecord> rows =
        [
            new(40, 41, 0x100, dir), new(40, 41, 0x80000100, dir),
            new(32, ExteriorId, LinkClose), new(31, 32, DeleteClose, dir),
            new(40, 31, DeleteClose, dir), new(41, 42, 0x100, dir),
            new(2, 3, 0x80000001), new(41, 42, 0x80000100, dir),
            new(42, ExteriorId, LinkClose), new(12, 99, DeleteClose)
        ];
        foreach (var reason in LinkReasons) rows.Add(new(12, LinkedId, reason));
        return rows;
    }

    private static ImportedDirectories MixedBatch(List<LinkRecord> rows, bool peer = false)
    {
        var batch = new ImportedDirectories();
        foreach (var row in rows)
            batch.Record(new(row.Parent, true), row.Child, row.Reason, row.Attributes);
        batch.Locate(new(40, true) { DeletedSubtree = true }, null);
        batch.Locate(new(41, true), null);
        batch.Locate(new(42, true), null);
        batch.Locate(new(2, true), "late");
        batch.Locate(LinkFolder, peer ? null : "cache");
        return batch;
    }

    private static LateWriteChecks MixedChecks(bool peer = false)
    {
        string[] names = ["cache/a", "cache/b", "cache/c"];
        return LinkChecks with
        {
            Gone = id => !peer && id == 99,
            Parent = file => !peer && LinkChecks.Parent(file),
            Outside = id => id == 40 || id == 41 || id == 42 || id == 43 || peer && id == 12,
            Watch = new(peer ? [] : names.Select(n => new PathChange(n, ChangeKind.Added)).ToList(),
                (file, _) => !peer && file.Child == LinkedId ? names : null,
                (id, parents, _) =>
                {
                    if (id == LinkedId) return peer && parents.Contains(12);
                    if (id != ExteriorId) return false;
                    parents.Add(43); // Original name never mentioned in the read.
                    return true;
                })
        };
    }

    private static LateWritePlan? RecoverMixed(ImportedDirectories batch, LateWriteChecks checks,
        ReadBudget budget = default) =>
        batch.CheckWrites(["late"], (file, _) => file.Child == 3 ? "late/item" : null,
            budget, checks, checkLinks: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MixedLinksUseOneFenceForAllPhysicalFilesParentsAndAncestors(bool peer)
    {
        var batch = MixedBatch(MixedLinks(), peer);
        Assert.False(batch.OnlyExternalLinks());
        HashSet<UInt128> expected = [2, 3, 12, 31, 32, 40, 41, 42, 43, LinkedId, ExteriorId];
        if (!peer) expected.Add(99);
        var checks = MixedChecks(peer) with { Confirm = (ids, _) => ids.SetEquals(expected) };
        var plan = Assert.NotNull(RecoverMixed(batch, checks));
        List<PathChange> paths = [];
        plan.Apply(paths, _ => Assert.Fail("Changed IDs were already withdrawn by the journal."));
        Assert.Contains(new("late/item", ChangeKind.Modified), paths);
        Assert.Equal(peer ? 1 : 2, paths.Count);
        if (!peer) Assert.Contains(new("cache", ChangeKind.Removed), paths);

        Assert.Null(RecoverMixed(batch, checks with { Confirm = (_, _) => false }));
        Assert.Null(RecoverMixed(batch, checks with { Watch = null }));
        foreach (uint blocked in new uint[] { 40, 41, 42, 43 })
            Assert.Null(RecoverMixed(batch, checks with { Outside = id => id != blocked }));
        var watch = checks.Watch!.Value;
        Assert.Null(RecoverMixed(batch, checks with
        {
            Watch = watch with { Outside = (_, _, _) => false }
        }));
        if (peer) return;
        watch.Paths.RemoveAt(1);
        Assert.Null(RecoverMixed(batch, checks));
        Assert.Equal(GapDetailCode.LateLinkNotifications, batch.LateWriteFailure);
    }

    [Fact]
    public void MixedLinksRequireCompleteDirectoryLifetimesAndIsolatedFileIds()
    {
        var rows = MixedLinks();
        var checks = MixedChecks();
        void Reject(List<LinkRecord> events) => Assert.Null(RecoverMixed(MixedBatch(events), checks));
        foreach (int skip in new[] { 0, 1, 3, 4, 5, 7 })
            Reject([.. rows[..skip], .. rows[(skip + 1)..]]);
        const FileAttributes dir = FileAttributes.Directory;
        foreach (var conflict in new LinkRecord[]
        {
            new(2, ExteriorId, 0x80000001), new(12, ExteriorId, LinkClose),
            new(42, LinkedId, LinkClose), new(42, 2, LinkClose), new(42, 3, LinkClose),
            new(42, 31, LinkClose), new(42, 43, LinkClose), new(42, 12, LinkClose),
            new(42, 41, 0x100, dir), new(42, 43, 0x80001000, dir),
            new(42, ExteriorId, 0x80001000), new(42, ExteriorId, 0x80010002),
            new(42, ExteriorId, LinkClose, FileAttributes.Archive | FileAttributes.Device)
        })
        {
            Reject([conflict, .. rows]);
            Reject([.. rows, conflict]);
        }
        Reject([.. rows, new(32, ExteriorId, LinkClose)]);
        Reject([.. rows, new(42, ExteriorId, 0x100)]);
        Reject([.. rows, new(42, ExteriorId, 1)]);
        Reject([.. rows, new(42, ExteriorId, 1), new(41, ExteriorId, 0x80000001)]);
        Reject([.. rows, new(42, ExteriorId, DeleteClose), new(42, ExteriorId, LinkClose)]);
        var batch = MixedBatch(rows);
        batch.RejectIncompleteJournal();
        Assert.Null(RecoverMixed(batch, checks));
    }

    [Fact]
    public void ExteriorLinkDeletionRequiresBothTheCloseAndMissingIdentity()
    {
        var rows = MixedLinks();
        var checks = MixedChecks();
        var missing = checks with
        {
            Gone = id => id == 99 || id == ExteriorId,
            Watch = checks.Watch!.Value with { Outside = (_, _, _) => false }
        };
        Assert.Null(RecoverMixed(MixedBatch(rows), missing));
        rows.Add(new(42, ExteriorId, DeleteClose));
        var batch = MixedBatch(rows);
        Assert.Null(RecoverMixed(batch, checks));
        Assert.NotNull(RecoverMixed(batch, missing));
        var clock = new TestClock();
        var budget = new ReadBudget(clock);
        budget.Extend();
        Assert.Null(RecoverMixed(batch, missing with
        {
            Outside = id => { if (id == 42) clock.Milliseconds = 100; return true; }
        }, budget));
        Assert.Equal(GapDetailCode.LateWriteTimeLimit, batch.LateWriteFailure);
    }
}

public sealed partial class WorktreeLinksTests
{
    [Fact]
    public void ExteriorNamesMustAllReopenOutsideTheWatchIncludingUnreportedAliases()
    {
        if (!OperatingSystem.IsWindows()) return;
        string source = Path.Combine(temp.FullName, "source");
        string other = temp.CreateSubdirectory("other").FullName;
        File.WriteAllText(source, "data");
        using var handle = FileIdentity.OpenLink(source);
        var fileId = FileIdentity.Read(handle).Id;
        HashSet<UInt128> parents = [];
        bool Verify() => WorktreeLinks.Outside(root, fileId, handle, parents, default);
        Assert.True(Verify());
        Assert.Equal(FileIdentity.At(temp.FullName)!.Value.Id, Assert.Single(parents));
        Assert.NotEqual(0, CreateHardLinkW(Path.Combine(other, "another"), source, 0));
        Assert.True(Verify());
        Assert.Equal(2, parents.Count);
        Assert.Contains(FileIdentity.At(other)!.Value.Id, parents);
        Assert.False(WorktreeLinks.Outside(root, fileId ^ ((UInt128)1 << 96), handle, [], default));
        Assert.NotEqual(0, CreateHardLinkW(Path.Combine(root, "unreported"), source, 0));
        Assert.False(Verify());
    }
}
