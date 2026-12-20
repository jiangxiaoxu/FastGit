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

    private static DirectoryRotation? MixedRotation(IEnumerable<Row> rows,
        Func<IReadOnlySet<UInt128>, bool>? confirm = null, TestClock? clock = null)
    {
        var budget = new ReadBudget(clock ?? new TestClock(), largeRead: true);
        budget.Extend(busy: true);
        return RotationBatch(rows).TryCombinedRotation(null, [(Root, Id(1))], false, budget,
            (_, _) => throw new InvalidOperationException(), confirm ?? (_ => true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MixedDirectoryConfirmsEveryIdentityAndPreservesIndependentEdits(bool retire)
    {
        var (rows, paths) = MixedEvents(retire);
        var members = rows.Select(r => Id(r.Child)).Append(Id(1)).ToHashSet();
        rows.Insert(2, new(90, 91, 1));
        paths.InsertRange(2, [new(Root, Modified), new("Code/edit", Modified)]);
        var rotation = Assert.IsType<DirectoryRotation>(MixedRotation(rows, members.SetEquals));
        var original = paths.ToArray();
        bool rules = false;
        Assert.True(rotation.Match(paths, [], ref rules, new() { StructuralParents = ["Code"] }));
        Assert.False(rules);
        Assert.Equal(original, paths.Take(original.Length));
        Assert.Contains(new PathChange(Root, Removed), paths);
        Assert.Contains(new PathChange("Code", Modified), paths);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MixedDirectoryRequiresEveryStructuralRecordAndNotification(bool retire)
    {
        var (rows, paths) = MixedEvents(retire);
        bool rules = false;
        for (int i = 0; i < rows.Count; i++)
        {
            if (rows[i].Reason is 0x102 or 0x103) continue;
            var missing = rows.ToList();
            missing.RemoveAt(i);
            var candidate = MixedRotation(missing);
            Assert.False(candidate != null && candidate.Match([.. paths], [], ref rules, default),
                rows[i].ToString());
        }
        var rotation = Assert.IsType<DirectoryRotation>(MixedRotation(rows));
        for (int i = 0; i < paths.Count; i++)
        {
            var missing = paths.ToList();
            missing.RemoveAt(i);
            Assert.False(rotation.Match(missing, [], ref rules, default), paths[i].ToString());
        }
    }

    [Fact]
    public void MixedDirectoryRejectsReusedMovedOrUnverifiedIdentities()
    {
        var (rows, _) = MixedEvents(false);
        Assert.Null(MixedRotation([new(90, 11, 1), .. rows]));
        Assert.Null(MixedRotation([.. rows, new(10, 91, Deleted)]));
        Assert.Null(MixedRotation([new(90, 1, 0x100, Dir), new(90, 1, 0x80000100, Dir), .. rows]));
        Assert.Null(MixedRotation(rows.Select(r => r.Child == 11 && r.Reason == 0x2000
            ? r with { Parent = 90 } : r)));
        var write = new Row(10, 12, 0x102);
        foreach (var bad in new[]
        {
            write with { Source = 1 }, write with { Extended = false },
            write with { Reason = 0x10102 }, write with { Attributes = FileAttributes.ReparsePoint }
        })
            Assert.Null(MixedRotation(rows.Select(r => r == write ? bad : r)));

        var (retired, _) = MixedEvents(true);
        Assert.Null(MixedRotation([new(90, 4, 1), .. retired]));
        Assert.Null(MixedRotation(retired.Select(r => r.Child == 11 ? r with { Child = 4 } : r)));
    }

    [Fact]
    public void MixedDirectoryRejectsAliasesRulesAndUnmatchedEdits()
    {
        var (rows, paths) = MixedEvents(false);
        var rotation = Assert.IsType<DirectoryRotation>(MixedRotation(rows));
        bool rules = false;
        Assert.False(rotation.Match([.. paths], [Staging], ref rules, default));
        Assert.False(rotation.Match([.. paths, new(Root, Added)], [], ref rules, default));
        foreach (string target in new[] { Staging + "/.gitignore", Staging + "/B", Current + "/a" })
            Assert.False(rotation.Match(paths.ConvertAll(p => p.Path == Staging + "/a"
                ? p with { Path = target } : p), [], ref rules, default), target);
        paths[^1] = new(Root + "/BUILD", Removed);
        Assert.False(rotation.Match(paths, [], ref rules, default));
    }

    [Fact]
    public void MixedDirectoryHonorsSuffixRejectionAndTheOriginalDeadline()
    {
        var (rows, paths) = MixedEvents(true);
        Assert.Null(MixedRotation(rows, _ => false));
        var clock = new TestClock();
        Assert.Null(MixedRotation(rows, _ =>
        {
            clock.Milliseconds = 40;
            return true;
        }, clock));
        var rotation = Assert.IsType<DirectoryRotation>(MixedRotation(rows, clock: clock));
        clock.Milliseconds += 40;
        bool rules = false;
        Assert.False(rotation.Match(paths, [], ref rules, default));
    }
}
