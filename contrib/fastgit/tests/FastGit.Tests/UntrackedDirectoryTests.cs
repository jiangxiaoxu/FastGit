using static FastGit.IndexFixture;

namespace FastGit;

public sealed class UntrackedDirectoryTests : IDisposable
{
    private readonly DirectoryInfo root =
        Directory.CreateTempSubdirectory("fastgit-discovery-");

    public void Dispose() => root.Delete(recursive: true);

    private void Write(string path)
    {
        string file = Path.Combine(root.FullName, path);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "");
    }

    private TreeScan Scan(params byte[][] entries) =>
        TreeScan.Read(root.FullName, GitIndex.Parse(Create(2, entries)),
            trustCTime: true, indexSeconds: 1_800_000_000);

    [Fact]
    public void OnlyDropsCompletelyEnumeratedTreesWithNoVisibleFiles()
    {
        if (!OperatingSystem.IsWindows()) return;
        root.CreateSubdirectory("empty/child");
        Write("ignored/deep/drop.tmp");
        Write("mixed/keep.tmp");
        Write("mixed/sub/drop.tmp");
        Write("nested/sub/.git/config");
        Write("linked/.git");
        Write("excluded/skip.tmp");
        Write("plain");
        File.SetAttributes(Path.Combine(root.FullName, "mixed/keep.tmp"),
            FileAttributes.Hidden);
        var tree = Scan();
        var scopes = tree.Others.ToHashSet(StringComparer.Ordinal);
        Assert.True(scopes.Remove("excluded"));
        Assert.Equal("excluded", Assert.Single(tree.IgnoredRoots(scopes)));
        int calls = 0;
        tree.PruneIgnoredDirectories(scopes, paths =>
        {
            calls++;
            Assert.Equal(new[]
            {
                "ignored/deep/drop.tmp", "mixed/keep.tmp", "mixed/sub/drop.tmp"
            }, paths);
            return ["mixed/keep.tmp"];
        });
        Assert.Equal(1, calls);
        Assert.Equal(new[] { "linked", "mixed", "nested", "plain" },
            scopes.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void CancelledPruningLeavesTheRequestedScopesIntact()
    {
        if (!OperatingSystem.IsWindows()) return;
        Write("one/leaf.txt");
        var tree = Scan();
        var scopes = tree.Others.ToHashSet(StringComparer.Ordinal);
        var stop = new CancellationToken(true);
        var error = Assert.Throws<OperationCanceledException>(() =>
            tree.PruneIgnoredDirectories(scopes, _ => throw new InvalidOperationException(), stop));
        Assert.Equal(stop, error.CancellationToken);
        Assert.Equal("one", Assert.Single(scopes));
    }

    [Fact]
    public void OnlyConfirmsWhollyUntrackedOrdinaryRootDirectories()
    {
        if (!OperatingSystem.IsWindows()) return;
        Write("Cache/tracked");
        Write("Cache/nested/drop.tmp");
        Write("Temp/cache.db");
        Write("other.tmp");
        var tree = Scan(Entry("Cache/tracked"));
        Assert.Equal("Temp", Assert.Single(tree.IgnoredRoots([])));
        Assert.Empty(tree.IgnoredRoots(["Temp"]));
        Assert.Equal(FileIdentity.Links.Single, FileIdentity.Inspect(
            Path.Combine(root.FullName, "Temp/cache.db")));
        Assert.Equal(FileIdentity.Links.Unknown, FileIdentity.Inspect(
            Path.Combine(root.FullName, "Temp")));
        Assert.Equal(FileIdentity.Links.Unknown, FileIdentity.Inspect(
            Path.Combine(root.FullName, "missing")));
    }

    [Fact]
    public void KeepsSubtreesForGitIfFilteringFailsOrAPathIsReplaced()
    {
        if (!OperatingSystem.IsWindows()) return;
        root.CreateSubdirectory("empty");
        Write("changed/item");
        var tree = Scan();
        var scopes = tree.Others.ToHashSet(StringComparer.Ordinal);
        tree.PruneIgnoredDirectories(scopes, _ => null);
        Assert.True(scopes.SetEquals(tree.Others));

        Directory.Delete(Path.Combine(root.FullName, "changed"), true);
        Write("changed");
        tree.PruneIgnoredDirectories(scopes, _ =>
            throw new InvalidOperationException("No ordinary leaves remain."));
        Assert.Equal("changed", Assert.Single(scopes));
    }

    [Fact]
    public void OverBudgetUtf8PathsNeverYieldAPartialListing()
    {
        if (!OperatingSystem.IsWindows()) return;
        string deep = "wide/" + string.Join('/',
            Enumerable.Repeat(new string('\u6d4b', 200), 8));
        var dir = root.CreateSubdirectory(deep);
        for (int i = 0; i < 900; i++)
            File.WriteAllText(Path.Combine(dir.FullName, $"file-{i}"), "");
        Write(deep + "/tracked");

        var tracked = Scan(Entry(deep + "/tracked"));
        Assert.Equal(900, tracked.OtherCount);
        Assert.Empty(tracked.Others);

        var tree = Scan();
        var scopes = tree.Others.ToHashSet(StringComparer.Ordinal);
        tree.PruneIgnoredDirectories(scopes, _ =>
            throw new InvalidOperationException("Partial query."));
        Assert.Equal("wide", Assert.Single(scopes));
    }
}
