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
