namespace FastGit;

public sealed class RepositoryLayoutTests : IDisposable
{
    private readonly DirectoryInfo root =
        Directory.CreateTempSubdirectory("fastgit-metadata-");

    public void Dispose() => root.Delete(recursive: true);

    [Fact]
    public void RootWatchCoversOnlyAnIndexUnderTheWorktree()
    {
        var git = Path.Combine(root.FullName, ".git");
        var index = Path.Combine(git, "index");
        var actual = new RepositoryLayout(root.FullName, git, git, index, 20);
        Assert.Equal(".git/index", actual.RelativeIndex);
        var linked = Path.GetFullPath(Path.Combine(root.FullName, "..", "git", "worktrees", "test"));
        var external = new RepositoryLayout(root.FullName, linked, git,
            Path.Combine(linked, "index"), 32);
        Assert.Null(external.RelativeIndex);
        Assert.Equal(actual, new RepositoryLayout(root.FullName, git, git, index, 20));
    }

    [Fact]
    public void InputAnchorsFollowTheNearestExistingPhysicalDirectory()
    {
        if (!OperatingSystem.IsWindows()) return;
        string local = Path.Combine(root.FullName, "tools", "local");
        string file = Path.Combine(local, "options");
        string[] paths = [file, @"\\?\" + file, Path.Combine(local, "other")];
        var outer = FileIdentity.At(root.FullName)!.Value;
        Assert.Equal(outer.Id, Assert.Single(RepositoryLayout.InputAnchors(
            paths, outer.Volume)!));
        Directory.CreateDirectory(local);
        var inner = FileIdentity.At(local)!.Value;
        Assert.Equal(inner.Id, Assert.Single(RepositoryLayout.InputAnchors(
            paths, outer.Volume)!));
        Assert.Empty(RepositoryLayout.InputAnchors(paths, outer.Volume ^ 1)!);
        Assert.Null(RepositoryLayout.InputAnchors([Path.GetPathRoot(file)!], outer.Volume));
    }

    [Fact]
    public void InputParentsCheckEveryDirectoryByNameAndPhysicalIdentity()
    {
        if (!OperatingSystem.IsWindows()) return;
        string other = root.CreateSubdirectory("other").FullName;
        string local = Path.Combine(root.FullName, "local");
        string file = Path.Combine(local, "config");
        var first = (other, FileIdentity.At(other)!.Value);
        // A missing input still matches its parent by name.
        Assert.True(RepositoryLayout.HasInputIn([file],
            [first, (local.ToUpperInvariant(), default)]));
        Assert.False(RepositoryLayout.HasInputIn([file],
            [first, (root.FullName, default)]));

        Directory.CreateDirectory(local);
        var id = FileIdentity.At(local)!.Value;
        string[] aliases = [@"\\?\" + file, @"\\?\" + Path.Combine(local, "exclude")];
        Assert.True(RepositoryLayout.HasInputIn(aliases, [first, (local, id)]));
        Assert.False(RepositoryLayout.HasInputIn(aliases,
            [first, (local, id with { Volume = id.Volume ^ 1 })]));
        // A subsequent batch must resolve the input parents again.
        string moved = Path.Combine(root.FullName, "moved");
        Directory.Move(local, moved);
        Assert.False(RepositoryLayout.HasInputIn(aliases, [first, (moved, id)]));
    }
}
