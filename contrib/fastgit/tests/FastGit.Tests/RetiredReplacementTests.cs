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

    private static DirectoryRotation? ReplaceAfterRemoval(IEnumerable<Row> rows,
        string? parent = Destination, string? target = Target,
        Func<IReadOnlySet<UInt128>, bool>? confirm = null)
    {
        var batch = RotationBatch(rows);
        batch.Locate(new(Id(1), true) { DeletedSubtree = true }, Root);
        batch.Locate(new(Id(8), true), parent);
        var budget = new ReadBudget(new TestClock(), largeRead: true);
        budget.Extend(busy: true);
        return batch.TryCombinedRotation(null, [(Root, Id(1))], false, budget,
            (file, directory) => !directory && file == new FileWrite(Destination, Id(7), Id(8), true)
                ? target : null, confirm ?? (_ => true));
    }

    [Fact]
    public void RetiredReplacementChecksTheEntireTreeAndBothParents()
    {
        var (rows, paths) = RetiredEvents();
        var expected = rows.SelectMany(r => new[] { Id(r.Child), Id(r.Parent) }).ToHashSet();
        rows.Insert(1, new(90, 91, 2));
        var change = new PathChange(Root + "/logs/log", Modified);
        paths.Insert(3, change);
        var rotation = Assert.IsType<DirectoryRotation>(ReplaceAfterRemoval(rows, confirm: expected.SetEquals));
        bool rules = false;
        Assert.True(rotation.Match(paths, [], ref rules, new() { StructuralParents = [Destination] }));
        Assert.Contains(new PathChange(Root, Removed), paths);
        Assert.Contains(new PathChange(Target, Modified), paths);
        Assert.Contains(change, paths);
        Assert.Contains(new PathChange(Destination, Modified), paths);
    }

    [Fact]
    public void RetiredReplacementRejectsMissingEvidenceAliasesAndForeignParents()
    {
        var (rows, paths) = RetiredEvents();
        var rotation = Assert.IsType<DirectoryRotation>(ReplaceAfterRemoval(rows));
        bool rules = false;
        for (int i = 0; i < rows.Count; i++)
        {
            var incomplete = rows.ToList();
            incomplete.RemoveAt(i);
            var candidate = ReplaceAfterRemoval(incomplete);
            Assert.False(candidate != null && candidate.Match([.. paths], [], ref rules, default),
                rows[i].ToString());
        }
        for (int i = 0; i < paths.Count; i++)
        {
            var incomplete = paths.ToList();
            incomplete.RemoveAt(i);
            Assert.False(rotation.Match(incomplete, [], ref rules, default), paths[i].ToString());
        }
        foreach (var bad in new Row[]
        {
            new(90, 4, 2), new(90, 7, 2), new(90, 9, Deleted), new(90, 8, 0x1000, Dir),
            new(4, 90, 2), new(1, 90, 2), new(8, 90, 2), new(90, 91, 2, Source: 1)
        }) Assert.Null(ReplaceAfterRemoval([bad, .. rows]));
        Assert.Null(ReplaceAfterRemoval(rows, parent: null));
        Assert.Null(ReplaceAfterRemoval(rows, target: null));
        Assert.Null(ReplaceAfterRemoval(rows, target: Destination + "/.gitignore"));
        Assert.Null(ReplaceAfterRemoval(rows, confirm: _ => false));
        Assert.Null(ReplaceAfterRemoval(rows.Select(r => r.Child == 9 ? r with { Child = 6 } : r)));
        Assert.Null(ReplaceAfterRemoval(rows.Select(r => r.Child == 7 ? r with { Reason = 0x10000 } : r)));
        Assert.False(rotation.Match([.. paths], [Destination], ref rules, default));
        Assert.False(rotation.Match([.. paths, new(Root, Removed)], [], ref rules, default));
        Assert.False(rotation.Match([paths[^1], .. paths.SkipLast(1)], [], ref rules, default));
        Assert.False(rotation.Match([.. paths, new(Target, Added)], [], ref rules, default));
        foreach (var bad in new[] { Current, Root + "/Settings", Root + "/.git", Root + "/New" })
            Assert.False(rotation.Match(paths.ConvertAll(p => p.Path == Root + "/scratch"
                ? p with { Path = bad } : p), [], ref rules, default));
    }

    [Fact]
    public void ExistingGuardRequiresACompleteExchangeAndRelease()
    {
        var (rows, paths) = SiblingEvents();
        rows.RemoveRange(0, 8);
        paths.RemoveRange(0, 4);
        var rotation = Assert.IsType<DirectoryRotation>(RotateSiblings(rows));
        var extra = new PathChange(Root + "/another/branch/file", Added);
        List<PathChange> batch = [extra, .. paths];
        bool rules = false;
        Assert.True(rotation.Match(batch, [Current], ref rules,
            new() { StructuralParents = [Root + "/another/branch"] }));
        Assert.Contains(extra, batch);
        Assert.Contains(new PathChange(Root, Removed), batch);
        for (int i = 0; i < rows.Count; i++)
        {
            if (rows[i].Reason == 0x102) continue;
            var incomplete = rows.ToList();
            incomplete.RemoveAt(i);
            var candidate = RotateSiblings(incomplete);
            Assert.False(candidate != null && candidate.Match([.. paths], [Current], ref rules, default),
                rows[i].ToString());
        }
        for (int i = 0; i < paths.Count; i++)
        {
            var incomplete = paths.ToList();
            incomplete.RemoveAt(i);
            Assert.False(rotation.Match(incomplete, [Current], ref rules, default), paths[i].ToString());
        }
        Assert.Null(RotateSiblings([new(1, 10, 0x100, Dir), .. rows]));
        Assert.Null(RotateSiblings([new(90, 11, 1), .. rows]));
        Assert.Null(RotateSiblings(rows.Select(r => r.Child == 11 ? r with { Child = 14 } : r)));
        Assert.Null(RotateSiblings(rows, confirm: _ => false));
        Assert.False(rotation.Match([.. paths, new(Guard, Added)], [Current], ref rules, default));
        Assert.False(rotation.Match(paths.ConvertAll(p => p.Path == Guard
            ? p with { Path = Backup } : p), [Current], ref rules, default));
    }
}
