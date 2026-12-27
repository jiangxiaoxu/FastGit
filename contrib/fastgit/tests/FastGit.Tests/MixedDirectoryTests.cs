using static FastGit.ChangeKind;
using static FastGit.JournalFence;

namespace FastGit;

public sealed partial class JournalFenceTests
{
    private static (List<Row> Rows, List<PathChange> Paths) MixedEvents(bool retire)
    {
        // Both writers open before either closes. The older sibling was
        // already present at the start of this journal interval.
        if (retire) return (
        [
            new(3, 4, Deleted), new(3, 5, Deleted), new(1, 3, Deleted, Dir),
            new(1, 10, 0x100, Dir), new(1, 10, 0x80000100, Dir),
            new(10, 11, 0x100), new(10, 12, 0x100),
            new(10, 12, 0x102), new(10, 12, 0x80000102),
            new(10, 11, 0x102), new(10, 11, 0x80000102),
            new(10, 12, Deleted), new(10, 11, Deleted), new(1, 10, Deleted, Dir)
        ],
        [
            new(Current + "/one", Removed), new(Current + "/two", Removed), new(Current, Removed),
            new(Staging, Added), new(Staging + "/a", Added), new(Staging + "/b", Added),
            new(Staging + "/b", Removed), new(Staging + "/a", Removed), new(Staging, Removed)
        ]);

        // Each writer closes and renames its file in place before cleanup.
        return (
        [
            new(1, 10, 0x100, Dir), new(1, 10, 0x80000100, Dir),
            new(10, 11, 0x100), new(10, 11, 0x102), new(10, 11, 0x80000102),
            new(10, 11, 0x1000), new(10, 11, 0x2000), new(10, 11, 0x80002000),
            new(10, 12, 0x100), new(10, 12, 0x102), new(10, 12, 0x103), new(10, 12, 0x80000103),
            new(10, 12, 0x1000), new(10, 12, 0x2000), new(10, 12, 0x80002000),
            new(10, 11, Deleted), new(10, 12, Deleted), new(1, 10, Deleted, Dir)
        ],
        [
            new(Staging, Added),
            new(Staging + "/tmp1", Added), new(Staging + "/tmp1", RenamedFrom),
            new(Staging + "/a", RenamedTo),
            new(Staging + "/tmp2", Added), new(Staging + "/tmp2", RenamedFrom),
            new(Staging + "/b", RenamedTo),
            new(Staging + "/a", Removed), new(Staging + "/b", Removed), new(Staging, Removed)
        ]);
    }

    private static RotationTree MixedTree(bool retire) =>
        new([(1, Root, true)], retire ? [3, 4, 5, 10, 11, 12] : [10, 11, 12])
        {
            Resolve = (_, _) => throw new InvalidOperationException()
        };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MixedDirectoryConfirmsEveryIdentityAndPreservesIndependentEdits(bool retire)
    {
        var (rows, paths) = MixedEvents(retire);
        var members = rows.Select(r => Id(r.Child)).Append(Id(1)).ToHashSet();
        rows.Insert(2, new(90, 91, 1));
        paths.InsertRange(2, [new(Root, Modified), new("Code/edit", Modified)]);
        var tree = MixedTree(retire);
        var changes = tree.Revoke(rows, paths, confirm: members.SetEquals);
        Assert.False(Observation.RelistParents(changes, ["Code"]));
        Assert.Contains(new PathChange("Code", Modified), changes);
        foreach (var id in members)
            Assert.Null(tree.Check(rows, paths, denied: id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MixedDirectoryRequiresCompleteLifetimesButAllowsCoalescedNotifications(bool retire)
    {
        var (rows, paths) = MixedEvents(retire);
        MixedTree(retire).CheckOmissions(rows, paths);
    }

    [Fact]
    public void MixedDirectoryRejectsReusedMovedOrUnverifiedIdentities()
    {
        var (rows, _) = MixedEvents(false);
        var tree = MixedTree(false);
        Assert.Null(tree.Check([new(90, 11, 1), .. rows]));
        Assert.Null(tree.Check([.. rows, new(10, 91, Deleted)]));
        Assert.Null(tree.Check([new(90, 1, 0x100, Dir), new(90, 1, 0x80000100, Dir), .. rows]));
        Assert.Null(tree.Check(rows.Select(r => r.Child == 11 && r.Reason == 0x2000
            ? r with { Parent = 90 } : r)));
        var write = new Row(10, 12, 0x102);
        foreach (var bad in new[]
        {
            write with { Source = 1 }, write with { Extended = false },
            write with { Reason = 0x10102 }, write with { Attributes = FileAttributes.ReparsePoint }
        })
            Assert.Null(tree.Check(rows.Select(r => r == write ? bad : r)));

        var (retired, _) = MixedEvents(true);
        tree = MixedTree(true);
        Assert.Null(tree.Check([new(90, 4, 1), .. retired]));
        Assert.Null(tree.Check(retired.Select(r => r.Child == 11 ? r with { Child = 4 } : r)));
    }

    [Fact]
    public void MixedDirectoryKeepsAliasesAndRulesButRejectsUnlocatedParents()
    {
        var (rows, paths) = MixedEvents(false);
        var tree = MixedTree(false);
        Assert.Null(tree.Check(rows, paths, [Staging]));
        tree.Revoke(rows, [.. paths, new(Root, Added)]);
        foreach (string target in new[] { Staging + "/.gitignore", Staging + "/B", Current + "/a" })
            tree.Revoke(rows, paths.ConvertAll(p => p.Path == Staging + "/a"
                ? p with { Path = target } : p));
        paths[^1] = new(Root + "/BUILD", Removed);
        tree.Revoke(rows, paths);
    }

    [Fact]
    public void MixedDirectoryHonorsSuffixRejectionAndTheOriginalDeadline()
    {
        var (rows, paths) = MixedEvents(true);
        var tree = MixedTree(true);
        Assert.Null(tree.Check(rows, paths, confirm: _ => false));
        var clock = new TestClock();
        Assert.Null(tree.Check(rows, paths, confirm: _ =>
        {
            clock.Milliseconds = 1001;
            return true;
        }, clock: clock));
        Assert.NotNull(tree.Check(rows, paths, clock: clock));
    }
}
