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

    [Theory]
    [InlineData(513, 1)]
    [InlineData(1024, 1)]
    [InlineData(1025, 2)]
    [InlineData(4096, 4)]
    [InlineData(4097, 0)]
    public void BoundsScopedCallsForShortDisjointRoots(int count, int calls)
    {
        var roots = Enumerable.Range(0, count).Select(i => $"root-{i:D4}")
            .ToHashSet(StringComparer.Ordinal);
        var groups = UntrackedPaths.Batches(roots);
        if (calls == 0)
        {
            Assert.Null(groups);
            return;
        }
        Assert.NotNull(groups);
        Assert.Equal(calls, groups.Count);
        Assert.All(groups, group => Assert.InRange(group.Count, 1, 1024));
        Assert.Equal(count, groups.Sum(group => group.Count));
        Assert.True(roots.SetEquals(groups.SelectMany(group => group)));
    }

    [Fact]
    public void PrefersOneExactQueryThenCompactsBeforeSplitting()
    {
        var leaves = Enumerable.Range(0, 300).Select(i => $"Dir/Sub/{i}")
            .ToHashSet(StringComparer.Ordinal);
        Assert.Same(leaves, Assert.Single(UntrackedPaths.Batches(leaves)!));
        leaves.UnionWith(Enumerable.Range(300, 725).Select(i => $"Dir/Sub/{i}"));
        var compact = Assert.Single(UntrackedPaths.Batches(leaves)!);
        Assert.Equal("Dir/Sub", Assert.Single(compact));
    }

    [Fact]
    public void SplitsLongRootsAtTheUtf16CommandLineLimit()
    {
        // 125 names at 128 UTF-16 units each, including quotes and space.
        string suffix = new string('x', 120) + "\U0001f4c2";
        var roots = Enumerable.Range(0, 128).Select(i => $"{i:D3}{suffix}")
            .ToHashSet(StringComparer.Ordinal);
        var groups = UntrackedPaths.Batches(roots);
        Assert.NotNull(groups);
        Assert.Equal(new[] { 125, 3 }, groups.Select(group => group.Count));
        Assert.Null(UntrackedPaths.Batches([new string('x', 15998)]));
        Assert.Null(UntrackedPaths.Batches(Enumerable.Range(0, 5)
            .Select(i => i + new string('x', 7997)).ToHashSet(StringComparer.Ordinal)));
    }

    [Fact]
    public void SharesTheByteBudgetAcrossRepliesAndChargesForShortNames()
    {
        int remaining = 2 * 32 + 33 + 31;
        Assert.Equal(new[] { "a", "dir/" }, UntrackedPaths.ReadOthers(
            Result.Ok("a\0dir/\0"u8.ToArray()), ref remaining));
        string path = new('\u00e9', 16);
        Assert.Equal(new[] { path }, UntrackedPaths.ReadOthers(
            Result.Ok(Encoding.UTF8.GetBytes(path + "\0")), ref remaining));
        Assert.Equal(31, remaining);
        Assert.Null(UntrackedPaths.ReadOthers(Result.Ok("b\0"u8.ToArray()), ref remaining));
    }

    [Fact]
    public void RejectsFailedOrInvalidUntrackedReplies()
    {
        int remaining = StatusRecords.ByteLimit;
        Assert.Null(UntrackedPaths.ReadOthers(new Result(1, [], []), ref remaining));
        Assert.Null(UntrackedPaths.ReadOthers(new Result(0, [], [1]), ref remaining));
        Assert.Throws<DecoderFallbackException>(() =>
            UntrackedPaths.ReadOthers(Result.Ok([0xff, 0]), ref remaining));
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
