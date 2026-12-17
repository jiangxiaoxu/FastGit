using static FastGit.ChangeKind;

namespace FastGit;

public sealed class RepositoryLayoutTests : IDisposable
{
    private readonly DirectoryInfo root =
        Directory.CreateTempSubdirectory("fastgit-metadata-");

    public void Dispose() => root.Delete(recursive: true);

    [Fact]
    public void MissingInputsStillDependOnTheirAncestors()
    {
        string tools = Path.Combine(root.FullName, "tools");
        string local = Path.Combine(tools, "local");
        var inputs = new MetadataInputs([Path.Combine(local, "options")]);
        Assert.True(inputs.Changed(root.FullName, "TOOLS/local/options", Modified));
        Assert.True(inputs.Changed(root.FullName, "tools/local", Added));
        Assert.True(inputs.Changed(root.FullName, "TOOLS", RenamedTo));
        Assert.False(inputs.Changed(root.FullName, "tools", Modified));
        Assert.False(inputs.Changed(root.FullName, "tools/local/options.lock", Added));
        Assert.True(inputs.Contains(tools, default));
        Assert.True(inputs.Contains(local, default));
        Assert.False(inputs.Contains(Path.Combine(tools, "local-copy"), default));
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

    [Fact]
    public void AnAliasMatchesOnlyBelowTheSamePhysicalParent()
    {
        if (!OperatingSystem.IsWindows()) return;
        // Use another spelling of the same directory without reserving a drive.
        string alias = @"\\?\" + root.FullName;
        var inputs = new MetadataInputs([Path.Combine(alias, "tools", "local", "options")]);
        string other = root.CreateSubdirectory("other").FullName;
        foreach (var kind in new[] { Added, Removed, RenamedFrom, RenamedTo })
        {
            Assert.True(inputs.Changed(root.FullName, "Tools", kind));
            Assert.False(inputs.Changed(other, "tools", kind));
        }

        string tools = root.CreateSubdirectory("tools").FullName;
        Assert.True(inputs.Changed(root.FullName, "tools/local", Removed));
        Assert.False(inputs.Changed(root.FullName, "tools/local", Modified));
        string local = root.CreateSubdirectory("tools/local").FullName;
        string sibling = root.CreateSubdirectory("other/local").FullName;
        Assert.True(inputs.Changed(root.FullName, "tools/local/OPTIONS", Modified));
        Assert.False(inputs.Changed(root.FullName, "other/local/options", Modified));
        Assert.True(inputs.Contains(tools, FileIdentity.At(tools)!.Value));
        Assert.True(inputs.Contains(local, FileIdentity.At(local)!.Value));
        Assert.False(inputs.Contains(sibling, FileIdentity.At(sibling)!.Value));
    }
}
