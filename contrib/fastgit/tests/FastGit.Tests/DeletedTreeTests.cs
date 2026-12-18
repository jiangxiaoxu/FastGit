using static FastGit.JournalFence;

namespace FastGit;

public sealed class DeletedTreeTests
{
    private const string Folder = "Scratch/Generated";
    private const string FileName = Folder + "/cache";
    private static readonly DeletedTree Rewrite =
        new("Scratch", 2) { Rewritten = true };
    private static readonly DeletedTree LinkChange = new("", 1) { LeafLinkChanged = true };
    private static readonly PathChange LeafWrite = new("Probe/leaf", ChangeKind.Modified);
    private static readonly PathChange RemovedParent = new("Probe", ChangeKind.Removed);

    private static List<PathChange> RewriteEvents() =>
        [new("Code/file", ChangeKind.Modified),
         new(FileName, ChangeKind.Modified), new(FileName, ChangeKind.Removed),
         new(Folder, ChangeKind.Modified), new(Folder, ChangeKind.Removed)];

    private static bool Matches(List<PathChange> paths)
    {
        bool rules = false;
        bool success = Observation.ScopeDeletions([Rewrite], paths, ref rules);
        Assert.False(rules);
        return success;
    }

    [Fact]
    public void RewritingAnExistingFileRequiresTheCompleteOrderedPair()
    {
        var paths = RewriteEvents();
        foreach (int i in new[] { 1, 2, 4 })
        {
            var copy = paths.ToList();
            copy.RemoveAt(i);
            Assert.False(Matches(copy));
        }
        (paths[1], paths[2]) = (paths[2], paths[1]);
        Assert.False(Matches(paths));
        (paths[1], paths[2]) = (paths[2], paths[1]);
        (paths[2], paths[4]) = (paths[4], paths[2]);
        Assert.False(Matches(paths));

        paths = RewriteEvents();
        Assert.False(Matches([.. paths, new("Code/other", ChangeKind.Added)]));
        Assert.False(Matches([.. paths, new("Code/other", ChangeKind.Removed)]));
        Assert.True(Matches(paths));
        Assert.Equal([new("Code/file", ChangeKind.Modified),
            new("Scratch", ChangeKind.Removed)], paths);
    }

    [Theory]
    [InlineData("Scratch/Generated/other")]
    [InlineData("Scratch/Generated/Cache")]
    [InlineData("Scratch/Generated/.gitignore")]
    [InlineData("Scratch/Generated/../cache")]
    [InlineData("Code/file")]
    public void OtherWritesCannotSubstituteForTheDeletedFile(string path)
    {
        var paths = RewriteEvents();
        paths[1] = new(path, ChangeKind.Modified);
        Assert.False(Matches(paths));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("Scratch", true)]
    [InlineData("scratch", false)]
    [InlineData("Other", false)]
    public void TopLevelRewriteRequiresAnExactMatchForAKnownDirectory(string? known, bool accepted)
    {
        const string root = @"\\?\D:\Repo";
        var child = new ParentId(((UInt128)1 << 80) + 42, true);
        var parent = new ParentId(7, true)
        {
            FirstChild = child.Value,
            DeletedSubtree = true,
            Rewrite = RewriteStage.TreeRemoved,
            Edits = new() { Direct = 1, Removed = 1, Unsafe = true }
        };
        var locations = new DirectoryLocations();
        if (known != null) locations.RememberLocal(child, known);
        locations.Observe(child, 0x80000200);
        List<DeletedTree>? trees = null;
        Assert.True(CollectDirectory(root, root, [], parent, ref trees, locations));
        var tree = Assert.Single(trees!);
        Assert.Equal(new DeletedTree("", 2) { Rewritten = true, KnownPath = known }, tree);

        List<PathChange> paths =
            [new("Code/file", ChangeKind.Modified),
             new("Scratch/cache", ChangeKind.Modified), new("Scratch/cache", ChangeKind.Removed),
             new("Scratch", ChangeKind.Modified), new("Scratch", ChangeKind.Removed)];
        bool rules = false;
        bool MatchesTree(List<PathChange> batch) => Observation.ScopeDeletions([tree], batch, ref rules);
        Assert.False(MatchesTree(RewriteEvents())); // The removed folder must be top-level.
        Assert.False(MatchesTree([paths[0], .. paths.Skip(2)]));
        Assert.False(MatchesTree([paths[0], paths[2], paths[1], .. paths.Skip(3)]));
        Assert.False(MatchesTree([.. paths, new("Other", ChangeKind.Added)]));
        Assert.False(rules);
        Assert.Equal(accepted, MatchesTree(paths));
        if (!accepted) return;
        Assert.Equal(known == null, rules);
        Assert.Equal([new("Code/file", ChangeKind.Modified),
            new("Scratch", ChangeKind.Removed)], paths);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("Probe", true)]
    [InlineData("probe", false)]
    [InlineData("Other", false)]
    public void ALeafLinkChangeKeepsTheParentRemovalAndRetiresAllViews(string? known, bool accepted)
    {
        // ReFS reports the directory removal without a removal of the leaf.
        var marker = new PathChange("Code/branch/marker", ChangeKind.Modified);
        List<PathChange> paths = [LeafWrite, RemovedParent, marker, marker];
        var original = paths.ToArray();
        bool rules = false;
        Assert.Equal(accepted, Observation.ScopeDeletions(
            [LinkChange with { KnownPath = known }], paths, ref rules));
        Assert.Equal(original, paths);
        if (accepted) Assert.True(rules);
    }

    [Fact]
    public void ALeafLinkChangeRequiresAnOrderedPairAndOnlyIndependentWrites()
    {
        bool rules = false;
        bool Accepts(List<PathChange> paths) => Observation.ScopeDeletions([LinkChange], paths, ref rules);
        var other = new PathChange("Code/file", ChangeKind.Modified);
        Assert.False(Accepts([LeafWrite]));
        Assert.False(Accepts([RemovedParent]));
        Assert.False(Accepts([RemovedParent, LeafWrite]));
        Assert.False(Accepts([other, LeafWrite, RemovedParent]));
        Assert.False(Accepts([LeafWrite, other, RemovedParent]));
        Assert.False(Accepts([LeafWrite with { Kind = ChangeKind.Removed }, RemovedParent]));
        Assert.False(Accepts([LeafWrite, RemovedParent with { Kind = ChangeKind.Modified }]));
        foreach (string path in new[] { "probe/leaf", "Probe2/leaf", "Probe/sub/leaf",
            "Probe/.gitignore", "Probe/../leaf" })
            Assert.False(Accepts([new(path, ChangeKind.Modified), RemovedParent]), path);
        foreach (string path in new[] { "Probe/leaf", "PROBE/sub/file", "Other",
            "Code/.gitignore", "Code/.git/config" })
            Assert.False(Accepts([LeafWrite, RemovedParent, new(path, ChangeKind.Modified)]), path);
        foreach (var kind in new[] { ChangeKind.Added, ChangeKind.Removed,
            ChangeKind.RenamedFrom, ChangeKind.RenamedTo })
            Assert.False(Accepts([LeafWrite, RemovedParent, other with { Kind = kind }]), kind.ToString());
        Assert.True(Accepts([LeafWrite, RemovedParent, new("Probe2/leaf", ChangeKind.Modified)]));
    }

    [Fact]
    public void ALeafLinkChangeCannotBorrowAnotherDeletion()
    {
        bool rules = false;
        List<PathChange> paths = [LeafWrite, RemovedParent];
        foreach (var tree in new[] { new DeletedTree("", 1), LinkChange with { Parent = "Code" },
            LinkChange with { Count = 2 }, LinkChange with { Created = 1 },
            LinkChange with { Rewritten = true } })
            Assert.False(Observation.ScopeDeletions([tree], paths, ref rules), tree.ToString());
        Assert.False(Observation.ScopeDeletions([LinkChange, new("Code", 2)], paths, ref rules));
        foreach (var edits in new FileEdits[] { new() { UnsafeDirectory = true },
            new() { StructuralParents = ["Code"] }, new() { LinkParents = ["Code"] } })
            Assert.False(Observation.ScopeDeletions([LinkChange], paths, ref rules, edits));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void TopLevelRemovalInvalidatesAllDirectoryViewsAndKeepsTrackedEvents(int created)
    {
        var tree = new DeletedTree("", 2, Created: created, DirectCreated: created);
        List<PathChange> paths =
            [new("Scratch/cache", ChangeKind.Removed),
             new("Scratch", ChangeKind.Removed),
             new("Code/file", ChangeKind.Modified)];
        if (created == 1) paths.Add(new("New", ChangeKind.Added));
        var expected = paths.Skip(1).ToArray();
        bool rules = false;
        Assert.False(Observation.ScopeDeletions([tree with { Count = 3 }], paths, ref rules));
        Assert.False(rules);
        Assert.True(Observation.ScopeDeletions([tree], paths, ref rules));
        Assert.True(rules);
        Assert.Equal(expected, paths);
    }

    [Theory]
    [InlineData("Code/Current", "Code/Current")]
    [InlineData("Code/Old", "Code")]
    [InlineData("Code/current", "Code")]
    public void OnlyAnIdentifiedForestCanSpareItsSiblings(string notified, string expected)
    {
        var child = new ParentId(((UInt128)1 << 80) + 42, true);
        var parent = new ParentId(7, true)
        {
            FirstChild = child.Value,
            DeletedSubtree = true,
            Edits = new() { Direct = 1, Removed = 2 }
        };
        var locations = new DirectoryLocations();
        locations.RememberLocal(child, "Code/Current");
        locations.Observe(child, 0x80000200);
        List<DeletedTree>? trees = null;
        Assert.True(CollectDirectory(@"\\?\D:\Repo", @"\\?\D:\Repo\Code",
            [], parent, ref trees, locations));
        List<PathChange> paths = [new(notified + "/file", ChangeKind.Removed),
            new(notified, ChangeKind.Removed)];
        bool rules = false;
        Assert.True(Observation.ScopeDeletions(trees!, paths, ref rules));
        Assert.False(rules);
        Assert.Equal(new PathChange(expected, ChangeKind.Removed), Assert.Single(paths));
    }
}
