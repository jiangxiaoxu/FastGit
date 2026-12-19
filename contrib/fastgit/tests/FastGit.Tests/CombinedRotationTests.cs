using static FastGit.ChangeKind;
using static FastGit.JournalFence;

namespace FastGit;

public sealed partial class JournalFenceTests
{
    private const string Outer = "Assets";

    private static (List<Row> Rows, List<PathChange> Paths) CombinedEvents(bool nested, bool publish, bool probe)
    {
        var (siblings, names) = SiblingEvents();
        var outer = siblings.Select(r => r with { Parent = r.Parent + 100, Child = r.Child + 100 }).ToList();
        var events = names.Select(p => p with { Path = p.Path.Replace(Root, Outer) }).ToList();
        List<Row> rows = [];
        List<PathChange> paths = [];
        if (nested)
        {
            // The first lock has its own identities but reuses the same names.
            Row GuardRow(Row r) => r with
            {
                Parent = r.Parent == 101 ? r.Parent : r.Parent + 100,
                Child = r.Child + 100
            };
            rows.AddRange(outer.Take(8).Select(GuardRow));
            rows.AddRange(RotationRecords());
            rows.AddRange(outer.TakeLast(5).Select(GuardRow));
            paths.AddRange(events.Take(4));
            paths.AddRange(RotationPaths().Skip(4));
            paths.AddRange(events.TakeLast(4));
        }
        if (probe) paths.AddRange(TransientRootProbeTests.Events());
        if (publish)
        {
            rows.AddRange(outer);
            paths.AddRange(events);
        }
        return (rows, paths);
    }

    private static DirectoryRotation? Combined(List<Row> rows, bool nested, bool probe,
        Func<IReadOnlySet<UInt128>, bool>? confirm = null)
    {
        var batch = RotationBatch(rows);
        if (probe)
            foreach (var e in TransientRootProbeTests.Journal)
                batch.Record(e.Parent, e.Child, e.Reason, e.Attributes);

        var budget = new ReadBudget(new TestClock(), largeRead: true);
        budget.Extend(busy: true);
        List<(string, UInt128)> areas = [(Outer, Id(101))];
        if (nested) areas.Add((Staging, Id(2)));
        return batch.TryCombinedRotation(nested ? (Root, Id(1)) : null, areas, probe, budget,
            (file, dir) =>
            {
                if (dir && file == new FileWrite(Outer, Id(113), Id(101), true)) return Outer + "/current";
                if (!dir && file.Parent == Outer + "/current" && file.ParentId == Id(113))
                {
                    if (file.Child == Id(114)) return file.Parent + "/app";
                    if (file.Child == Id(115)) return file.Parent + "/data";
                }
                return ResolveRotation(file, dir);
            }, confirm ?? (_ => true));
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public void CombinedRotationRequiresAllWatchGroups(bool nested, bool publish, bool probe)
    {
        var (rows, paths) = CombinedEvents(nested, publish, probe);
        var rotation = Assert.IsType<DirectoryRotation>(Combined(rows, nested, probe));
        bool rules = false;
        var original = paths.ToArray();
        HashSet<string> unmatched = [];
        if (nested) unmatched.Add(Current);
        if (publish) unmatched.Add(Outer + "/current");
        paths.Add(new(Outer + "/scripts/update", Added));
        Assert.True(rotation.Match(paths, unmatched, ref rules,
            new() { StructuralParents = [Outer + "/scripts"] }));
        Assert.Contains(new PathChange(Outer + "/scripts/update", Added), paths);
        Assert.Contains(new PathChange(Outer + "/scripts", Modified), paths);
        Assert.Empty(unmatched);
        Assert.Equal(original, paths.Take(original.Length));
        Assert.Contains(new PathChange(Outer, Removed), paths);
        Assert.False(rules);

        foreach (var item in original.Where(p => p.Kind != Modified).Distinct())
        {
            var incomplete = original.ToList();
            incomplete.Remove(item);
            Assert.False(rotation.Match(incomplete, [], ref rules, default));
        }
    }

    [Fact]
    public void CombinedRotationRejectsCrossGroupIdentitiesIncompleteLocksAndSuffixChanges()
    {
        var (rows, _) = CombinedEvents(true, true, true);
        Assert.Null(Combined(rows, true, true, _ => false));
        Assert.Null(Combined(rows.Select(r => r.Child == 211 ? r with { Child = 14 } : r).ToList(),
            true, true));
        // Intermediate data writes can coalesce. The owner's rename cannot.
        Assert.Equal(1, rows.RemoveAll(r => r.Child == 211 && r.Reason == 0x2000));
        Assert.Null(Combined(rows, true, true));
    }
}
