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

    private static RotationTree CombinedTree(bool nested, bool publish, bool probe)
    {
        List<(uint, string?, bool)> parents = [(101, Outer, true)];
        List<uint> gone = [];
        if (nested)
        {
            var stage = StagedTree();
            parents.AddRange(stage.Parents);
            gone.AddRange([.. stage.Gone, 210, 211]);
        }
        if (publish)
        {
            parents.Add((113, Outer + "/current", false));
            gone.AddRange([103, 104, 110, 111]);
        }
        return new([.. parents], [.. gone], probe)
        {
            Resolve = (file, dir) =>
            {
                if (dir && file == new FileWrite(Outer, Id(113), Id(101), true)) return Outer + "/current";
                if (!dir && file.Parent == Outer + "/current" && file.ParentId == Id(113))
                {
                    if (file.Child == Id(114)) return file.Parent + "/app";
                    if (file.Child == Id(115)) return file.Parent + "/data";
                }
                return ResolveRotation(file, dir);
            }
        };
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public void CombinedRotationRevokesTheCommonParentAndRequiresTheEntireRootProbe(
        bool nested, bool publish, bool probe)
    {
        var (rows, paths) = CombinedEvents(nested, publish, probe);
        var tree = CombinedTree(nested, publish, probe);
        var original = paths.ToArray();
        var ids = rows.SelectMany(r => new[] { Id(r.Parent), Id(r.Child) }).ToHashSet();
        if (probe)
            foreach (var e in TransientRootProbeTests.Journal)
            {
                ids.Add(e.Parent.Value);
                ids.Add(e.Child);
            }
        HashSet<string> unmatched = [];
        if (nested) unmatched.Add(Current);
        if (publish) unmatched.Add(Outer + "/current");
        paths.Add(new(Outer + "/scripts/update", Added));
        var changes = tree.Revoke(rows, paths, unmatched, Outer, ids.SetEquals);
        Assert.False(Observation.RelistParents(changes, [Outer + "/scripts"]));
        Assert.Contains(new PathChange(Outer + "/scripts/update", Added), changes);
        Assert.Contains(new PathChange(Outer + "/scripts", Modified), changes);
        foreach (var id in ids)
            Assert.Null(tree.Check(rows, paths, denied: id));

        foreach (var item in original.Where(p => p.Kind != Modified).Distinct())
        {
            var incomplete = original.ToList();
            incomplete.Remove(item);
            if (TransientRootProbeTests.Events().Contains(item))
                Assert.Null(tree.Check(rows, incomplete));
            else
                tree.Revoke(rows, incomplete, scope: Outer);
        }
    }

    [Fact]
    public void CombinedRotationRejectsCrossGroupIdentitiesIncompleteLocksAndSuffixChanges()
    {
        var (rows, paths) = CombinedEvents(true, true, true);
        var tree = CombinedTree(true, true, true);
        Assert.Null(tree.Check(rows, paths, confirm: _ => false));
        Assert.Null(tree.Check(rows.Select(r => r.Child == 211 ? r with { Child = 14 } : r), paths));
        // Intermediate data writes can coalesce. The owner's rename cannot.
        Assert.Equal(1, rows.RemoveAll(r => r.Child == 211 && r.Reason == 0x2000));
        Assert.Null(tree.Check(rows, paths));
    }
}
