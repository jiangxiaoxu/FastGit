using System.Text;
using static FastGit.IndexFixture;

namespace FastGit;

public sealed class UntrackedPathsTests
{
    private static readonly UntrackedPaths Scope = new(GitIndex.Parse(Create(2,
        [Entry("Content/Maps/existing.umap", 2), Entry("Content/Models/a.uasset", 2), Entry("external", 2, mode: 0xe000)])));

    [Theory]
    [InlineData("Content/Incoming/Sub/level.umap", "Content/Incoming")]
    [InlineData("Content/Maps/new.umap", "Content/Maps/new.umap")]
    [InlineData("Other.dir/One/file", "Other.dir")]
    [InlineData("Content/Maps/existing.umap", null)]
    [InlineData("Content/Maps", null)]
    [InlineData("content/Maps/level.umap", null)]
    [InlineData("Content/Maps/EXISTING.umap", null)]
    [InlineData("external/new", null)]
    [InlineData("Content/.git/index", null)]
    public void UsesTheHighestWhollyUntrackedSubtree(string path, string? expected) =>
        Assert.Equal(expected, Scope.Boundary(path));

    [Fact]
    public void FoldsOnlyWhollyUntrackedSubtrees()
    {
        var all = StatusRecords.Parse(
            "? Content/Maps/new\0? Other/a\0? Other/b\0? nested/\0"u8
                .ToArray());
        var normal = StatusRecords.Parse([]);
        Assert.True(Scope.Fold(all, normal));
        Assert.Equal(new[] { "Content/Maps/new", "Other/", "nested/" },
            normal.Untracked);
        var conflict = StatusRecords.Parse(
            "? Content/Maps/existing.umap/child\0"u8.ToArray());
        Assert.False(Scope.Fold(conflict, normal));
        Assert.Equal(3, normal.Untracked.Count);
    }

    [Fact]
    public void RemovesOverlappingSpecsBeforeAskingGitToCollapse()
    {
        HashSet<string> paths =
            ["Dir/Sub/file", "Dir/Sub", "Dir", "Dir.suffix", "dir/a"];
        StatusRecords.RemoveDescendants(paths);
        Assert.True(paths.SetEquals(["Dir", "Dir.suffix", "dir/a"]));
    }

    [Fact]
    public void ShrinksWideLeavesWithoutWideningToTheRoot()
    {
        var files = Enumerable.Range(0, 300).Select(i => $"Dir/Sub/{i}");
        var compact = StatusRecords.Compact(files.Append("unrelated"));
        Assert.NotNull(compact);
        Assert.Equal(new[] { "Dir/Sub", "unrelated" },
            compact.Order(StringComparer.Ordinal));
        Assert.Null(StatusRecords.Compact(
            Enumerable.Range(0, 300).Select(i => $"root-{i}")));
    }

    [Fact]
    public void ReplacesOnlySelectedSubtreesAndRegeneratesCachedBytes()
    {
        var records = StatusRecords.Parse(Encoding.UTF8.GetBytes("? A.long\0? A/one\0? A/two\0? Z\0"));
        Assert.False(records.ReplaceUntracked(["A"], ["A.long"]));
        Assert.True(records.ReplaceUntracked(["A", "Z"], ["A/three"]));
        Assert.Equal("? A.long\0? A/three\0", Encoding.UTF8.GetString(records.Render(StatusFormat.V2, true, true)));
        Assert.True(records.ReplaceUntracked(["A"], []));
        Assert.Equal("? A.long\0", Encoding.UTF8.GetString(records.Render(StatusFormat.V2, true, true)));
    }
}
