using static FastGit.ChangeKind;
using static FastGit.JournalFence;

namespace FastGit;

public sealed partial class JournalFenceTests
{
    // Three siblings, two retired trees and one survivor. The anonymous
    // records contain IDs, not names. Supply the watch and physical
    // evidence independently, including a write in an unrelated branch.
    [Theory]
    [InlineData("siblings", true)]
    [InlineData("unmatched", true)]
    [InlineData("cross-parent", true)]
    [InlineData("all-retired", true)]
    [InlineData("other-volume-history", false)]
    [InlineData("lost-watch", false)]
    [InlineData("partial-rename", false)]
    [InlineData("reused", false)]
    [InlineData("wrong-owner", false)]
    [InlineData("survivor-moved", false)]
    [InlineData("not-gone", false)]
    [InlineData("outside-alias", false)]
    [InlineData("metadata", false)]
    [InlineData("ancestor-returns", false)]
    [InlineData("changed-during-check", false)]
    public void DirectoryRangeReplayRetiresAllProvenParents(string scenario, bool accepted)
    {
        const uint deleted = 0x80000200;
        var batch = new ImportedDirectories();
        HashSet<UInt128> expected = [92], gone = [];
        void Rename(uint id, uint from, uint to)
        {
            batch.Record(new(from, true), id, 0x1000, FileAttributes.Directory);
            batch.Record(new(to, true), id, 0x2000, FileAttributes.Directory);
            if (scenario != "partial-rename" || id != 108)
                batch.Record(new(to, true), id, 0x80002000, FileAttributes.Directory);
            expected.UnionWith([from, to, id]);
        }
        void Retire(uint id, uint first, uint count)
        {
            for (uint child = first; child < first + count; child++)
            {
                batch.Record(new(id, true), child, deleted, FileAttributes.Archive);
                gone.Add(child);
            }
            batch.Record(new(92, true), id, deleted, FileAttributes.Directory);
            gone.Add(id);
        }

        bool cross = scenario is "cross-parent" or "metadata";
        Rename(108, 92, 92);
        Rename(94, 92, cross ? 50u : 92u);
        Retire(108, 109, 13);
        Rename(91, 92, 92);
        Retire(91, 93, 1);
        if (scenario == "all-retired") Retire(94, 122, 1);
        if (scenario == "reused") batch.Record(new(92, true), 108, 0x80000100, FileAttributes.Directory);
        if (scenario == "outside-alias")
            batch.Record(new(80, true), 93, 0x80000002, FileAttributes.Archive);
        if (scenario == "ancestor-returns")
        {
            Rename(92, 81, 80);
            Rename(92, 80, 81);
            batch.Locate(new(81, true), "assets");
        }
        if (scenario == "other-volume-history") batch.RejectIncompleteJournal();
        batch.Locate(new(80, true), null);
        batch.Locate(new(92, true) { DeletedSubtree = true }, "assets/store");
        if (cross) batch.Locate(new(50, true), scenario == "metadata" ? ".git/tmp" : "build");
        expected.UnionWith(gone);

        List<PathChange> paths = [new("code/edit", Modified)];
        if (scenario != "unmatched") paths.Add(new("assets/store/log", Modified));
        if (cross) paths.Add(new("build/other", Modified));
        var original = paths.ToArray();
        var checks = BoundaryChecks with
        {
            Gone = id => gone.Contains(id) && (scenario != "not-gone" || id != 111),
            Parent = p => scenario != "wrong-owner" && (p.ParentId == 92 && p.Parent == "assets/store" ||
                p.ParentId == 50 && p.Parent == "build"),
            Confirm = (ids, _) => scenario != "changed-during-check" && ids.SetEquals(expected)
        };
        var plan = batch.CheckBoundaries(scenario == "unmatched" ? ["assets/store"] : [], true,
            (file, dir) => dir && file.Child == 94 && scenario != "survivor-moved"
                ? file.Parent + "/live" : null, checks,
            watch: scenario == "lost-watch" ? null : new(paths, _ => false));

        Assert.Equal(accepted, plan.HasValue);
        Assert.Equal(original, paths);
        if (plan is not { } verified) return;
        verified.Apply(paths, _ => throw new InvalidOperationException());
        Assert.False(verified.RootChanged);
        Assert.Equal(original, paths.Take(original.Length));
        Assert.Equal(cross ? ["assets/store", "build"] : ["assets/store"],
            paths.Skip(original.Length).Select(p => p.Path).Order().ToArray());
        Assert.All(verified.Scopes, p => Assert.Equal(Removed, p.Kind));
    }
}
