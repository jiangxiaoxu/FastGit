using System.Runtime.InteropServices;

namespace FastGit;

public sealed partial class WorktreeLinksTests : IDisposable
{
    private readonly DirectoryInfo temp =
        Directory.CreateTempSubdirectory("fastgit-links-");
    private readonly string root;
    private readonly string file;
    private const string Tracked = "Source/Long filename.txt";
    private const string Ignored = "Saved/测试/second.txt";

    public WorktreeLinksTests()
    {
        root = temp.CreateSubdirectory("Repo").FullName;
        file = Path.Combine(root, Tracked);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "before");
    }

    public void Dispose() => temp.Delete(recursive: true);

    private void Link(string name)
    {
        string path = Path.Combine(root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Assert.NotEqual(0, CreateHardLinkW(path, file, 0));
    }

    [Fact]
    public void EnumeratesEveryNameFromEitherSideOfAnIgnoredWrite()
    {
        if (!OperatingSystem.IsWindows()) return;
        Link(Ignored);
        Link("another.txt");
        File.AppendAllText(Path.Combine(root, Ignored), " after");
        string[] expected = [Ignored, Tracked, "another.txt"];
        foreach (var modified in expected)
        {
            var names = WorktreeLinks.Resolve(root, modified);
            Assert.NotNull(names);
            Assert.Equal(expected, names.Order(StringComparer.Ordinal));
            foreach (var name in names)
                Assert.Equal("before after", File.ReadAllText(
                    Path.Combine(root, name)));
        }
    }

    [Fact]
    public void RejectsAReplacementWithItsOwnSetOfLinks()
    {
        if (!OperatingSystem.IsWindows()) return;
        Link(Ignored);
        string alias = Path.Combine(root, Ignored);
        using var original = FileIdentity.OpenLink(alias);
        Assert.NotNull(WorktreeLinks.Resolve(root, Ignored, observed: original));
        File.Move(alias, alias + ".old");
        File.WriteAllText(alias, "other");
        Assert.NotEqual(0, CreateHardLinkW(alias + ".new", alias, 0));
        Assert.NotNull(WorktreeLinks.Resolve(root, Ignored));
        Assert.Null(WorktreeLinks.Resolve(root, Ignored, observed: original));
    }

    [Fact]
    public void MatchesTheJournalChildAndAnExactParentOfAnyLink()
    {
        if (!OperatingSystem.IsWindows()) return;
        Link(Ignored);
        var child = FileIdentity.At(file)!.Value;
        FileIdentity DirectoryId(string dir) =>
            FileIdentity.At(Path.Combine(root, dir))!.Value;
        var source = DirectoryId("Source");
        var alternate = DirectoryId("Saved/测试");
        var write = new JournalFence.FileWrite("Source", child.Id, source.Id,
            child.Id > ulong.MaxValue || source.Id > ulong.MaxValue);

        var names = WorktreeLinks.Resolve(root, Ignored, write);
        Assert.NotNull(names);
        Assert.Equal(new[] { Ignored, Tracked }, names.Order(StringComparer.Ordinal));
        Assert.NotNull(WorktreeLinks.Resolve(root, Tracked, write with
        {
            Parent = "Saved/测试", ParentId = alternate.Id
        }));
        Assert.Null(WorktreeLinks.Resolve(root, Ignored,
            write with { Parent = "source" }));
        Assert.Null(WorktreeLinks.Resolve(root, Ignored,
            write with { ParentId = alternate.Id }));
        Assert.Null(WorktreeLinks.Resolve(root, Ignored, write with
        {
            Parent = "Saved", ParentId = DirectoryId("Saved").Id
        }));
        UInt128 high = (UInt128)1 << 96;
        Assert.Null(WorktreeLinks.Resolve(root, Ignored,
            write with { Child = child.Id ^ high }));
        Assert.Null(WorktreeLinks.Resolve(root, Ignored,
            write with { ParentId = source.Id ^ high }));

        // Move the same file back under a replacement parent. Current
        // names and link count still match the old journal observation.
        Directory.Move(Path.Combine(root, "Source"), Path.Combine(root, "old"));
        Directory.CreateDirectory(Path.Combine(root, "Source"));
        File.Move(Path.Combine(root, "old", Path.GetFileName(file)), file);
        Assert.Equal(child, FileIdentity.At(file));
        Assert.NotEqual(source, DirectoryId("Source"));
        Assert.NotNull(WorktreeLinks.Resolve(root, Ignored));
        Assert.Null(WorktreeLinks.Resolve(root, Ignored, write));
    }

    [Fact]
    public void RejectsMissingOrSingleNamesAndChangesInSpelling()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.Null(WorktreeLinks.Resolve(root, Tracked));
        Assert.Null(WorktreeLinks.Resolve(root, "missing"));
        Assert.Null(WorktreeLinks.Resolve(root, "Source"));
        Link(Ignored);
        Assert.Null(WorktreeLinks.Resolve(root, Tracked.ToUpperInvariant()));
        Assert.Null(WorktreeLinks.Resolve(root.ToUpperInvariant(), Tracked));
        Assert.Null(WorktreeLinks.Resolve(root, "./" + Tracked));
        Assert.Null(WorktreeLinks.Resolve(root, Tracked + ":stream"));
        Assert.Null(WorktreeLinks.Resolve(root, Tracked.Replace('/', '\\')));
    }

    [Theory]
    [InlineData("../Repo-2/other.txt")]
    [InlineData(".git/index")]
    [InlineData("Saved/.Git/config")]
    [InlineData("Source/.gitignore")]
    [InlineData("Saved/.gitattributes")]
    [InlineData(".gitmodules")]
    public void AThirdUnsafeNameRejectsTheWholeSet(string name)
    {
        if (!OperatingSystem.IsWindows()) return;
        Link(Ignored);
        Link(name);
        Assert.Null(WorktreeLinks.Resolve(root, Ignored));
        Assert.Null(WorktreeLinks.Resolve(root, Tracked));
    }

    [Fact]
    public void RejectsUnboundedLinkExpansion()
    {
        if (!OperatingSystem.IsWindows()) return;
        for (int i = 0; i < 64; i++) Link($"Saved/link-{i}");
        Assert.Null(WorktreeLinks.Resolve(root, Tracked));
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CreateHardLinkW(string link, string existing,
        nint security);
}
