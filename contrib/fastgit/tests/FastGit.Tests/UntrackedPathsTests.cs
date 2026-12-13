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
