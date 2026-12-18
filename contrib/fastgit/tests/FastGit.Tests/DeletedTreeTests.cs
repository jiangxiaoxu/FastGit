using static FastGit.JournalFence;

namespace FastGit;

public sealed class DeletedTreeTests
{
    private const string Folder = "Scratch/Generated";
    private const string FileName = Folder + "/cache";
    private static readonly DeletedTree Rewrite =
        new("Scratch", 2) { Rewritten = true };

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
