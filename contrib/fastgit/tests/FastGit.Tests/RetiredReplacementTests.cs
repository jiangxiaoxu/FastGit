using static FastGit.ChangeKind;
using static FastGit.JournalFence;

namespace FastGit;

public sealed partial class JournalFenceTests
{
    private const string Destination = Root + "/settings/local", Target = Destination + "/state";

    private static bool IndependentBatch(IReadOnlyList<Row> rows, List<PathChange> paths,
        string? live = Target, bool removed = true, bool suffix = true)
    {
        var batch = RotationBatch(rows);
        batch.Locate(new(Id(1), true) { DeletedSubtree = true }, "Other");
        batch.Locate(new(Id(2), true), Destination);
        var budget = new ReadBudget(new TestClock(), largeRead: true);
        budget.Extend(busy: true);
        return batch.CheckReplacement(Destination, paths, budget,
            write => write == new FileWrite(Destination, Id(5), Id(2), true) ? live : null,
            id => removed && (id == Id(3) || id == Id(4)),
            (ids, _) => suffix && ids.Contains(Id(2)) && ids.Contains(Id(5)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void IndependentReplacementNeedsItsOwnOrderedJournalAndWatch(bool repeat)
    {
        string temp = Destination + "/tmp";
        List<Row> rows = [];
        List<PathChange> paths = [];
        for (uint child = repeat ? 4u : 5u; child <= 5; child++)
        {
            rows.AddRange([new(2, child, 0x100), new(2, child, 0x102), new(2, child, 0x80000102)]);
            paths.Add(new(temp, Added));
            if (repeat)
            {
                rows.Add(new(2, child - 1, Deleted));
                paths.Add(new(temp, Removed));
            }
            else paths.AddRange([new(temp, RenamedFrom), new(Target, RenamedTo)]);
            rows.AddRange([new(2, child, 0x1000), new(2, child, 0x2000), new(2, child, 0x80002000)]);
        }
        if (repeat) paths.Add(new(Target, Modified));
        Assert.True(IndependentBatch(rows, paths));
        Assert.False(IndependentBatch(rows, paths, live: null));
        Assert.False(IndependentBatch(rows, paths, live: Destination + "/STATE"));
        Assert.False(IndependentBatch(rows, paths, suffix: false));
        Assert.False(IndependentBatch(rows, [.. paths, new(Destination + "/other", Modified)]));
        Assert.False(IndependentBatch(rows, [.. paths, new(Destination + "/STATE", Modified)]));
        if (repeat) Assert.False(IndependentBatch(rows, paths, removed: false));
        for (int i = 0; i < rows.Count; i++)
        {
            var incomplete = rows.ToList();
            incomplete.RemoveAt(i);
            Assert.False(IndependentBatch(incomplete, paths), rows[i].ToString());
        }
        for (int i = 0; i < paths.Count; i++)
        {
            var incomplete = paths.ToList();
            incomplete.RemoveAt(i);
            Assert.False(IndependentBatch(rows, incomplete), paths[i].ToString());
        }
        foreach (var bad in new Row[]
        {
            new(2, 5, 1), new(2, 5, 0x10000), new(90, 2, 0x1000, Dir), new(90, 5, 2),
            new(5, 90, 2), new(90, 91, 2, Source: 1), new(90, 91, 2, Extended: false)
        }) Assert.False(IndependentBatch([bad, .. rows], paths));
        foreach (string bad in new[] { Target, Destination + "/.gitignore", Destination + "/sub/name",
            Destination.ToUpperInvariant() + "/tmp" })
            Assert.False(IndependentBatch(rows,
                paths.ConvertAll(p => p.Path == temp ? p with { Path = bad } : p)), bad);
    }

    private static (List<Row> Rows, List<PathChange> Paths) RetiredEvents() => (
    [
        new(3, 4, Deleted), new(3, 5, Deleted), new(1, 3, Deleted, Dir),
        new(1, 6, 0x100), new(1, 6, 0x102), new(1, 6, 0x80000102), new(1, 6, Deleted),
        new(1, 7, 0x100), new(1, 7, 0x102), new(1, 7, 0x80000102),
        new(8, 9, Deleted), new(1, 7, 0x1000), new(8, 7, 0x2000), new(8, 7, 0x80002000)
    ],
    [
        new(Current + "/a", Removed), new(Current + "/b", Removed), new(Current, Removed),
        new(Root + "/scratch", Added), new(Root + "/scratch", Removed),
        new(Root + "/new", Added), new(Root + "/new", Removed), new(Target, Modified)
    ]);

    private static RotationTree ReplacementTree(string? parent = Destination, string? target = Target) =>
        new([(1, Root, true), (8, parent, false)], [3, 4, 5, 6, 9])
        {
            Resolve = (file, directory) =>
                !directory && file == new FileWrite(Destination, Id(7), Id(8), true) ? target : null
        };

    [Fact]
    public void RetiredReplacementChecksTheEntireTreeAndBothParents()
    {
        var (rows, paths) = RetiredEvents();
        var expected = rows.SelectMany(r => new[] { Id(r.Child), Id(r.Parent) }).ToHashSet();
        rows.Insert(1, new(90, 91, 2));
        var change = new PathChange(Root + "/logs/log", Modified);
        paths.Insert(3, change);
        var tree = ReplacementTree();
        var changes = tree.Revoke(rows, paths, confirm: expected.SetEquals);
        Assert.False(Observation.RelistParents(changes, [Destination]));
        Assert.Contains(new PathChange(Target, Modified), changes);
        Assert.Contains(change, changes);
        Assert.Contains(new PathChange(Destination, Modified), changes);
        foreach (var id in expected)
            Assert.Null(tree.Check(rows, paths, denied: id));
    }

    [Fact]
    public void RetiredReplacementRejectsMissingEvidenceAliasesAndForeignParents()
    {
        var (rows, paths) = RetiredEvents();
        var tree = ReplacementTree();
        tree.CheckOmissions(rows, paths);
        foreach (var bad in new Row[]
        {
            new(90, 4, 2), new(90, 7, 2), new(90, 9, Deleted), new(90, 8, 0x1000, Dir),
            new(4, 90, 2), new(1, 90, 2), new(8, 90, 2), new(90, 91, 2, Source: 1)
        }) Assert.Null(tree.Check([bad, .. rows]));
        Assert.Null(ReplacementTree(parent: null).Check(rows));
        Assert.Null(ReplacementTree(target: null).Check(rows));
        Assert.Null(ReplacementTree(target: Destination + "/.gitignore").Check(rows));
        Assert.Null(tree.Check(rows, confirm: _ => false));
        Assert.Null(tree.Check(rows.Select(r => r.Child == 9 ? r with { Child = 6 } : r)));
        Assert.Null(tree.Check(rows.Select(r => r.Child == 7 ? r with { Reason = 0x10000 } : r)));
        Assert.Null(tree.Check(rows, paths, [Root + "/Settings"]));
        tree.Revoke(rows, paths, [Destination]);
        tree.Revoke(rows, [.. paths, new(Root, Removed)]);
        tree.Revoke(rows, [paths[^1], .. paths.SkipLast(1)]);
        tree.Revoke(rows, [.. paths, new(Target, Added)]);
        foreach (var name in new[] { Current, Root + "/Settings", Root + "/.git", Root + "/New" })
            tree.Revoke(rows, paths.ConvertAll(p => p.Path == Root + "/scratch"
                ? p with { Path = name } : p));
    }

    [Fact]
    public void ExistingGuardRequiresACompleteExchangeAndRelease()
    {
        var (rows, paths) = SiblingEvents();
        rows.RemoveRange(0, 8);
        paths.RemoveRange(0, 4);
        var tree = SiblingTree();
        var extra = new PathChange(Root + "/another/branch/file", Added);
        var changes = tree.Revoke(rows, [extra, .. paths], [Current]);
        Assert.False(Observation.RelistParents(changes, [Root + "/another/branch"]));
        Assert.Contains(extra, changes);
        Assert.Contains(new PathChange(Root + "/another/branch", Modified), changes);
        tree.CheckOmissions(rows, paths, [Current]);
        Assert.Null(tree.Check([new(1, 10, 0x100, Dir), .. rows]));
        Assert.Null(tree.Check([new(90, 11, 1), .. rows]));
        Assert.Null(tree.Check(rows.Select(r => r.Child == 11 ? r with { Child = 14 } : r)));
        Assert.Null(tree.Check(rows, confirm: _ => false));
        tree.Revoke(rows, [.. paths, new(Guard, Added)], [Current]);
        tree.Revoke(rows, paths.ConvertAll(p => p.Path == Guard
            ? p with { Path = Backup } : p), [Current]);
    }
}
