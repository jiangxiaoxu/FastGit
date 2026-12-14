using static FastGit.IndexFixture;
using static FastGit.JournalFence;

namespace FastGit;

public sealed class DeletedTreeTests
{
    private static readonly UntrackedPaths Known = new(GitIndex.Parse(
        Create(2, [Entry("Code/file", 2)])));
    private const string Folder = "Scratch/Generated";
    private const string FileName = Folder + "/cache";
    private static readonly DeletedTree Rewrite =
        new("Scratch", 2) { Rewritten = true };

    private static Changes RewriteEvents() => new(false, false,
        [new("Code/file", ChangeKind.Modified),
         new(FileName, ChangeKind.Modified), new(FileName, ChangeKind.Removed),
         new(Folder, ChangeKind.Modified), new(Folder, ChangeKind.Removed)],
        null, false, false, false, default);

    [Fact]
    public void RewritingAnExistingFileRequiresTheCompleteOrderedPair()
    {
        var changes = RewriteEvents();
        Assert.True(Observation.CanRelist([Rewrite], Known, changes));
        Assert.Equal("Code/file", changes.Paths[0].Path);
        var paths = changes.Paths;
        foreach (int i in new[] { 1, 2, 4 })
        {
            var copy = paths.ToList();
            copy.RemoveAt(i);
            Assert.False(Observation.CanRelist([Rewrite], Known,
                changes with { Paths = copy }));
        }
        (paths[1], paths[2]) = (paths[2], paths[1]);
        Assert.False(Observation.CanRelist([Rewrite], Known, changes));
        (paths[1], paths[2]) = (paths[2], paths[1]);
        (paths[2], paths[4]) = (paths[4], paths[2]);
        Assert.False(Observation.CanRelist([Rewrite], Known, changes));
    }

    [Theory]
    [InlineData("Scratch/Generated/other")]
    [InlineData("Scratch/Generated/Cache")]
    [InlineData("Scratch/Generated/.gitignore")]
    [InlineData("Scratch/Generated/../cache")]
    [InlineData("Code/file")]
    public void OtherWritesCannotSubstituteForTheDeletedFile(string path)
    {
        var changes = RewriteEvents();
        changes.Paths[1] = new(path, ChangeKind.Modified);
        Assert.False(Observation.CanRelist([Rewrite], Known, changes));
    }

    [Fact]
    public void TopLevelRemovalRequiresThePreviouslyIdentifiedRoot()
    {
        var tree = new DeletedTree("", 2) { RemovedRoot = "Scratch" };
        var changes = new Changes(false, false,
            [new("Scratch/cache", ChangeKind.Removed),
             new("Scratch", ChangeKind.Removed),
             new("Code/file", ChangeKind.Modified)],
            null, false, false, false, default);
        Assert.True(Observation.CanRelist([tree], Known, changes));
        foreach (string? name in new[] { null, "", "Other", "scratch", "Code", ".git" })
            Assert.False(Observation.CanRelist([tree with { RemovedRoot = name }],
                Known, changes));
        changes.Paths.Add(new("Scratch", ChangeKind.Added));
        Assert.False(Observation.CanRelist([tree], Known, changes));
    }
}
