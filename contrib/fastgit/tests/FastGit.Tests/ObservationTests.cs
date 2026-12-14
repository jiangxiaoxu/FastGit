using static FastGit.Observation;
using static FastGit.IndexFixture;

namespace FastGit;

public sealed class ObservationTests
{
    private static readonly GitIndex Index = GitIndex.Parse(Create(2,
        [Entry("Code/file", 2), Entry("external", 2, mode: 0xe000)]));
    private static readonly UntrackedPaths Known = new(Index);

    private static Changes Removal(string parent)
    {
        string top = parent + "/Generated";
        return new(false, false,
            [new(top + "/group/file", ChangeKind.Removed),
             new(top + "/group", ChangeKind.Modified),
             new(top + "/group", ChangeKind.Removed),
             new(top, ChangeKind.Modified), new(top, ChangeKind.Removed)],
            null, false, false, false, default);
    }

    [Theory]
    [InlineData("Tools", true)]
    [InlineData("Tools/nested", true)]
    [InlineData("Code/Generated", true)]
    [InlineData("code/Generated", false)]
    [InlineData("Code", false)]
    [InlineData("Code/file", false)]
    [InlineData("external", false)]
    [InlineData("", false)]
    [InlineData(".git", false)]
    [InlineData("Tools/.GIT/refs", false)]
    [InlineData("Tools/../Code", false)]
    public void OnlyRelistsUnderProvenUntrackedParents(
        string parent, bool expected)
    {
        var changes = Removal(parent);
        var tree = new JournalFence.DeletedTree(parent, 3);
        Assert.Equal(expected, CanRelist(tree, Known, changes));
        Assert.Equal(5, changes.Paths.Count);
        Assert.False(CanRelist(tree, null, changes));
        Assert.False(CanRelist(tree, new UntrackedPaths(Index, defer: true),
            changes));
    }

    [Fact]
    public void RelistingRequiresAContinuousUnchangedIndex()
    {
        var changes = Removal("Tools");
        var tree = new JournalFence.DeletedTree("Tools", 3);
        Assert.False(CanRelist(tree, Known, changes with { Lost = true }));
        Assert.False(CanRelist(tree, Known, changes with { Index = true }));
        Assert.False(CanRelist(tree, Known, changes with { Refs = true }));
        Assert.False(CanRelist(tree, Known, changes with { Objects = true }));
        Assert.False(CanRelist(tree, Known, changes with { Metadata = true }));
        Assert.False(CanRelist(tree with { Count = 4 }, Known, changes));
    }

    [Theory]
    [InlineData(0, "Tools/Generated/group/file", (int)ChangeKind.Added)]
    [InlineData(0, "Tools/Generated/group/file", (int)ChangeKind.RenamedTo)]
    [InlineData(0, "Tools/Generated/group/file", (int)ChangeKind.RenamedFrom)]
    [InlineData(0, "Tools/Generated/Group/file", (int)ChangeKind.Removed)]
    [InlineData(0, "Tools/Generated/group", (int)ChangeKind.Removed)]
    [InlineData(0, "Tools/Generated/.git", (int)ChangeKind.Removed)]
    [InlineData(0, "Tools/sibling", (int)ChangeKind.Removed)]
    [InlineData(0, "Code/file", (int)ChangeKind.Removed)]
    [InlineData(1, "Tools/sibling", (int)ChangeKind.Modified)]
    [InlineData(4, "Tools/Generated", (int)ChangeKind.Modified)]
    [InlineData(4, "tools/Generated", (int)ChangeKind.Removed)]
    public void RequiresOneExactRemovedTree(
        int position, string path, int kind)
    {
        var changes = Removal("Tools");
        changes.Paths[position] = new(path, (ChangeKind)kind);
        Assert.False(CanRelist(new("Tools", 3), Known, changes));
    }

    [Theory]
    [InlineData("Tools/test.txt")]
    [InlineData("Tools")]
    [InlineData(".github/workflows/build.yml")]
    [InlineData("dir/.gitignore.bak")]
    [InlineData("untracked.gitattributes")]
    [InlineData("subdir/.gitmodules-old")]
    public void OrdinaryPathsAllowPeriodicVerification(string path)
    {
        var renewal = new Renewal(true);
        renewal.ObservePath(path);
        Assert.Equal(Lifetime.Current, renewal.Decide(300_000));
        Assert.Equal(Lifetime.Verify, renewal.Decide(300_001));
        renewal.ObservePath("Tools/another.txt");
        Assert.Equal(Lifetime.Verify, renewal.Decide(310_000));
    }

    [Theory]
    [InlineData(".gitignore")]
    [InlineData("Tools/.GITIGNORE")]
    [InlineData("nested/dir/.gitattributes")]
    [InlineData(".GitModules")]
    [InlineData("nested/.git")]
    [InlineData("nested/.GIT/refs/heads/main")]
    public void RulesAndNestedRepositoriesPreventRenewal(string path)
    {
        var renewal = new Renewal(true);
        renewal.ObservePath("Tools/readme");
        renewal.ObservePath(path);
        renewal.ObservePath("Tools/other");
        Assert.Equal(Lifetime.Expired, renewal.Decide(300_001));
    }

    [Fact]
    public void OrdinaryPathsNeverReinstateAnUncertainBaseline()
    {
        var renewal = new Renewal(true);
        renewal.Block();
        renewal.ObservePath("Tools/test.txt");
        Assert.Equal(Lifetime.Current, renewal.Decide(300_000));
        Assert.Equal(Lifetime.Expired, renewal.Decide(300_001));
    }

    [Fact]
    public void WatchOnlySnapshotsStillRequireAnEarlyRebuild()
    {
        var renewal = new Renewal(false);
        renewal.ObservePath("Tools/test.txt");
        Assert.Equal(Lifetime.Current, renewal.Decide(30_000));
        Assert.Equal(Lifetime.Expired, renewal.Decide(30_001));
    }
}
