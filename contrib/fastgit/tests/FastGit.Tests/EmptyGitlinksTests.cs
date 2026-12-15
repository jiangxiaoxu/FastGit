using static FastGit.IndexFixture;

namespace FastGit;

public sealed class EmptyGitlinksTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("fastgit-links-");
    public void Dispose() => root.Delete(recursive: true);

    private EmptyGitlinks? Capture(params byte[][] entries) =>
        EmptyGitlinks.Capture(root.FullName, GitIndex.Parse(Create(3, entries)),
            FileIdentity.At(root.FullName)!.Value.Volume);

    [Fact]
    public void RequiresEveryDirectoryIncludingHiddenEntries()
    {
        if (!OperatingSystem.IsWindows()) return;
        var entries = new[] { Entry("first", 3, mode: 0xe000),
            Entry("lib/nested", 3, mode: 0xe000) };
        root.CreateSubdirectory("first");
        Assert.Null(Capture(entries));
        var nested = root.CreateSubdirectory("lib/nested");
        var proof = Assert.IsType<EmptyGitlinks>(Capture(entries));
        Assert.True(proof.StillEmpty());
        string marker = Path.Combine(nested.FullName, ".git");
        File.WriteAllText(marker, "gitdir: ../elsewhere");
        File.SetAttributes(marker, FileAttributes.Hidden);
        Assert.False(proof.StillEmpty());
        Assert.Null(Capture(entries));
        File.Delete(marker);
        nested.CreateSubdirectory(".git");
        Assert.False(proof.StillEmpty());
        Assert.Null(Capture(entries));
    }

    [Fact]
    public void ReplacingAParentEvenWithTheSameEmptyLeafBreaksTheProof()
    {
        if (!OperatingSystem.IsWindows()) return;
        var nested = root.CreateSubdirectory("lib/nested");
        var link = Entry("lib/nested", 3, mode: 0xe000);
        var proof = Assert.IsType<EmptyGitlinks>(Capture(link));
        Directory.Move(Path.Combine(root.FullName, "lib"), Path.Combine(root.FullName, "old"));
        root.CreateSubdirectory("lib");
        Directory.Move(Path.Combine(root.FullName, "old/nested"), nested.FullName);
        Assert.False(proof.StillEmpty());
        Assert.NotNull(Capture(link));
    }

    [Fact]
    public void OnlyOrdinaryStageZeroGitlinksCanQualify()
    {
        if (!OperatingSystem.IsWindows()) return;
        root.CreateSubdirectory("lib");
        Assert.Null(Capture(Entry("lib", 3)));
        Assert.Null(Capture(Entry("lib", 3, mode: 0xe000, stage: 2)));
        Assert.Null(Capture(Entry("lib", 3, mode: 0xe000, assumeValid: true)));
        Assert.Null(Capture(Entry("lib", 3, mode: 0xe000, extra: 0x4000)));
        Assert.Null(Capture(Entry("lib", 3, mode: 0xe000, extra: 0x2000)));
        var entries = Enumerable.Range(0, 33).Select(i =>
        {
            var path = $"link{i:D2}";
            root.CreateSubdirectory(path);
            return Entry(path, 3, mode: 0xe000);
        }).ToArray();
        Assert.NotNull(Capture(entries[..32]));
        Assert.Null(Capture(entries));
    }
}
