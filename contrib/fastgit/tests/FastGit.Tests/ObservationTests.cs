using static FastGit.Observation;
using static FastGit.IndexFixture;

namespace FastGit;

[Collection("Volume journal")]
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
        Assert.Equal(expected, CanRelist([tree], Known, changes));
        Assert.Equal(5, changes.Paths.Count);
        Assert.False(CanRelist([tree], null, changes));
        Assert.False(CanRelist([tree], new UntrackedPaths(Index, defer: true),
            changes));
    }

    [Fact]
    public void RelistingRequiresAContinuousUnchangedIndex()
    {
        var changes = Removal("Tools");
        var tree = new JournalFence.DeletedTree("Tools", 3);
        Assert.False(CanRelist([tree], Known, changes with { Lost = true }));
        Assert.False(CanRelist([tree], Known, changes with { Index = true }));
        Assert.False(CanRelist([tree], Known, changes with { Refs = true }));
        Assert.False(CanRelist([tree], Known, changes with { Objects = true }));
        Assert.False(CanRelist([tree], Known,
            changes with { Metadata = true }));
        Assert.False(CanRelist([tree with { Count = 4 }], Known, changes));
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
        Assert.False(CanRelist([new("Tools", 3)], Known, changes));
    }

    [Fact]
    public void LocalJournalMatchesTemporaryTreeAndConcurrentTrackedEdit()
    {
        var root = Directory.CreateTempSubdirectory("fastgit-relist-");
        try
        {
            string tracked = Path.Combine(root.FullName, "tracked");
            var paths = new UntrackedPaths(GitIndex.Parse(
                Create(2, [Entry("tracked", 2)])));
            File.WriteAllText(tracked, "initial");
            var scratch = root.CreateSubdirectory("Scratch");

            // The volume journal can also contain unrelated parents
            // that disappeared before the drain. Retry those gaps only.
            List<string> gaps = [];
            for (int attempt = 0; attempt < 8; attempt++)
            {
                using var watch = new DirectoryWatch(root.FullName, true);
                using var fence = JournalFence.TryOpen(root.FullName);
                if (fence == null) return;
                var tmp = scratch.CreateSubdirectory("Generated");
                File.WriteAllText(Path.Combine(tmp.FullName, "cache"), "x");
                watch.CollectWorktree();
                tmp.Delete(recursive: true);
                File.AppendAllText(tracked, "edit");

                HashSet<string> parents = new(StringComparer.Ordinal);
                var gap = fence.Drain(parents, out _, out var trees, out _);
                if (gap != null && gap != JournalFence.DeletedDirectory)
                {
                    gaps.Add(gap);
                    continue;
                }
                Assert.Null(gap);
                Assert.Contains("Scratch", parents);
                Assert.Contains("", parents);
                Assert.Equal(new JournalFence.DeletedTree("Scratch", 2,
                    Created: 2), Assert.Single(trees!));

                var changes = new Changes(false, false, [], null, false,
                    false, false, default);
                Assert.True(SpinWait.SpinUntil(() =>
                {
                    Assert.True(watch.Drain(changes.Paths));
                    return changes.Paths.Contains(new("tracked",
                        ChangeKind.Modified));
                }, TimeSpan.FromSeconds(3)));
                Assert.True(CanRelist(trees!, paths, changes),
                    string.Join(", ", changes.Paths));
                Assert.True(changes.Paths.Remove(new(
                    "Scratch/Generated/cache", ChangeKind.Removed)));
                Assert.False(CanRelist(trees!, paths, changes));
                return;
            }
            Assert.Fail("Unable to resolve a continuous USN batch. " +
                string.Join(", ", gaps));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void TemporaryTreesNeedEveryCreationAndRemoval()
    {
        var changes = Removal("Tools");
        changes.Paths.InsertRange(0,
        [
            new("Tools/Generated", ChangeKind.Added),
            new("Tools/Generated/group", ChangeKind.Added),
            new("Tools/Generated/group/file", ChangeKind.Added),
            new("Tools", ChangeKind.Modified),
            new("Code/file", ChangeKind.Modified),
            new("Logs/active.log", ChangeKind.Modified)
        ]);
        var tree = new JournalFence.DeletedTree("Tools", 3, Created: 3);
        Assert.True(CanRelist([tree], Known, changes));
        Assert.Equal(11, changes.Paths.Count);
        Assert.False(CanRelist([tree with { Created = 2 }], Known, changes));
        changes.Paths.Add(new("Tools/Generated", ChangeKind.Added));
        Assert.False(CanRelist([tree], Known, changes));
    }

    [Fact]
    public void RequiresSeparateCountsAndClosedForestsPerParent()
    {
        var changes = Removal("Tools");
        changes.Paths.AddRange(Removal("Scratch").Paths);
        var first = new JournalFence.DeletedTree("Tools", 3);
        var second = new JournalFence.DeletedTree("Scratch", 3);
        Assert.True(CanRelist([first, second], Known, changes));
        Assert.False(CanRelist([first, first], Known, changes));
        Assert.False(CanRelist([first with { Count = 2 },
            second with { Count = 4 }], Known, changes));
        changes.Paths.Add(new("Tools/other", ChangeKind.Removed));
        first = first with { Count = 4 };
        Assert.False(CanRelist([first, second], Known, changes));
        first = first with { Roots = 2 };
        Assert.True(CanRelist([first, second], Known, changes));
    }

    [Theory]
    [InlineData("", "Scratch")]
    [InlineData("", "Code")]
    [InlineData("", "code")]
    [InlineData("Code", "Scratch")]
    [InlineData("code", "Scratch")]
    public void MatchingCountsCannotIdentifyAChildOfATrackedParent(
        string parent, string child)
    {
        // A delayed Scratch/file + Scratch can have the same shape as
        // Code/file + Code. The journal gives no deleted child names.
        string top = parent.Length == 0 ? child : parent + "/" + child;
        var changes = Removal("Tools") with
        {
            Paths = [new(top + "/file", ChangeKind.Removed),
                new(top, ChangeKind.Removed)]
        };
        var tree = new JournalFence.DeletedTree(parent, 2);
        Assert.False(CanRelist([tree], Known, changes));
    }

    [Theory]
    [InlineData("Tools/.gitignore")]
    [InlineData("Tools/.GITATTRIBUTES")]
    [InlineData("Tools/Generated/.gitmodules")]
    [InlineData("nested/.git/index")]
    [InlineData("Code")]
    [InlineData("Code/FILE")]
    [InlineData("Tools/../outside")]
    public void AmbiguousEditsCannotAccompanyARelist(string path)
    {
        var changes = Removal("Tools");
        changes.Paths.Add(new(path, ChangeKind.Modified));
        Assert.False(CanRelist([new("Tools", 3)], Known, changes));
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
        Assert.Equal("rule", renewal.Blocker);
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
        renewal.Block("index");
        Assert.Equal("watch-only", renewal.Blocker);
        Assert.Equal(Lifetime.Current, renewal.Decide(30_000));
        Assert.Equal(Lifetime.Expired, renewal.Decide(30_001));
    }

    [Theory]
    [InlineData("index")]
    [InlineData("index-lock")]
    [InlineData("index-identity")]
    [InlineData("rule")]
    [InlineData("refs")]
    [InlineData("metadata")]
    [InlineData("prefetch")]
    [InlineData("ambiguous-usn")]
    [InlineData("unmatched-usn")]
    [InlineData("gap")]
    [InlineData("baseline")]
    public void PreservesTheFirstBlockerUntilRebuild(string reason)
    {
        var renewal = new Renewal(true);
        Assert.Null(renewal.Blocker);
        renewal.Block(reason);
        renewal.ObservePath(".gitignore");
        renewal.Block("index-lock");
        Assert.Equal(reason, renewal.Blocker);
        Assert.True(IsRenewalBlocker(renewal.Blocker));
        Assert.Equal(Lifetime.Expired, renewal.Decide(300_001));
    }

    [Fact]
    public void DetailsBelongToTheFirstRenewalBlocker()
    {
        var renewal = new Renewal(true);
        renewal.Block("lfs", "object store");
        renewal.Block("lfs", "temporary name");
        renewal.Block("index");
        Assert.Equal("lfs", renewal.Blocker);
        Assert.Equal("object store", renewal.Detail);
        Assert.Equal(Lifetime.Expired, renewal.Decide(300_001));

        renewal = new Renewal(true);
        renewal.Block("refs");
        renewal.Block("lfs", "temporary name");
        Assert.Null(renewal.Detail);
    }

    [Fact]
    public void RenewalReportsOnlyKnownCategories()
    {
        Assert.True(IsRenewalBlocker("watch-only"));
        Assert.False(IsRenewalBlocker(null));
        Assert.False(IsRenewalBlocker("index.lock"));
        Assert.False(IsRenewalBlocker(".git/worktrees/test/index"));
    }
}
