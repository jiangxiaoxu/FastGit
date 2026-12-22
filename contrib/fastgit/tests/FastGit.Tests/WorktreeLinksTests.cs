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

    private string[]? Resolve(string name, JournalFence.FileWrite? write = null,
        Microsoft.Win32.SafeHandles.SafeFileHandle? observed = null, string? spelling = null)
    {
        string path = Path.Combine(root, name);
        string parent = Path.GetDirectoryName(path)!;
        if (FileIdentity.At(path) is not { } child || FileIdentity.At(parent) is not { } dir)
            return null;
        string relative = Path.GetRelativePath(root, parent).Replace('\\', '/');
        var actual = write ?? new JournalFence.FileWrite(relative == "." ? "" : relative,
            child.Id, dir.Id, child.Id > ulong.MaxValue || dir.Id > ulong.MaxValue);
        using var opened = observed == null ? FileIdentity.OpenLink(path) : null;
        return WorktreeLinks.Resolve(spelling ?? root, actual, observed ?? opened!,
            [new(name, ChangeKind.Modified)]);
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
            var names = Resolve(modified);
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
        Assert.NotNull(Resolve(Ignored, observed: original));
        File.Move(alias, alias + ".old");
        File.WriteAllText(alias, "other");
        Assert.NotEqual(0, CreateHardLinkW(alias + ".new", alias, 0));
        Assert.NotNull(Resolve(Ignored));
        Assert.Null(Resolve(Ignored, observed: original));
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

        var names = Resolve(Ignored, write);
        Assert.NotNull(names);
        Assert.Equal(new[] { Ignored, Tracked }, names.Order(StringComparer.Ordinal));
        Assert.NotNull(Resolve(Tracked, write with
        {
            Parent = "Saved/测试", ParentId = alternate.Id
        }));
        Assert.Null(Resolve(Ignored,
            write with { Parent = "source" }));
        Assert.Null(Resolve(Ignored,
            write with { ParentId = alternate.Id }));
        Assert.Null(Resolve(Ignored, write with
        {
            Parent = "Saved", ParentId = DirectoryId("Saved").Id
        }));
        UInt128 high = (UInt128)1 << 96;
        Assert.Null(Resolve(Ignored,
            write with { Child = child.Id ^ high }));
        Assert.Null(Resolve(Ignored,
            write with { ParentId = source.Id ^ high }));

        // Move the same file back under a replacement parent. Current
        // names and link count still match the old journal observation.
        Directory.Move(Path.Combine(root, "Source"), Path.Combine(root, "old"));
        Directory.CreateDirectory(Path.Combine(root, "Source"));
        File.Move(Path.Combine(root, "old", Path.GetFileName(file)), file);
        Assert.Equal(child, FileIdentity.At(file));
        Assert.NotEqual(source, DirectoryId("Source"));
        Assert.NotNull(Resolve(Ignored));
        Assert.Null(Resolve(Ignored, write));
    }

    [Fact]
    public void RejectsMissingOrSingleNamesAndChangesInSpelling()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.Null(Resolve(Tracked));
        Assert.Null(Resolve("missing"));
        Assert.Null(Resolve("Source"));
        Link(Ignored);
        Assert.Null(Resolve(Tracked.ToUpperInvariant()));
        Assert.Null(Resolve(Tracked, spelling: root.ToUpperInvariant()));
        Assert.Null(Resolve("./" + Tracked));
        Assert.Null(Resolve(Tracked + ":stream"));
        Assert.Null(Resolve(Tracked.Replace('/', '\\')));
    }

    [Theory]
    [InlineData("../Repo-2/.gitignore")]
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
        Assert.Null(Resolve(Ignored));
        Assert.Null(Resolve(Tracked));
    }

    [Fact]
    public void LocalLinkRecoveryRequiresTheCompleteSetInsideTheWatch()
    {
        if (!OperatingSystem.IsWindows()) return;
        Link("Source/two");
        Link("Source/three");
        using var observed = FileIdentity.OpenLink(file);
        var child = FileIdentity.Read(observed);
        var parent = FileIdentity.At(Path.GetDirectoryName(file)!)!.Value;
        var write = new JournalFence.FileWrite("Source", child.Id, parent.Id, true);
        string[]? Local() => WorktreeLinks.Resolve(root, write, observed, [], localOnly: true);
        var aliases = Local();
        Assert.NotNull(aliases);
        Assert.Equal(new[] { Tracked, "Source/three", "Source/two" }, aliases.Order(StringComparer.Ordinal));
        Link("../outside");
        Assert.Null(Local());
    }

    [Fact]
    public void AnExternalAliasNeverEntersTheWorktreeInvalidations()
    {
        if (!OperatingSystem.IsWindows()) return;
        Link(Ignored);
        Link("../outside");
        var child = FileIdentity.At(file)!.Value;
        var parent = FileIdentity.At(Path.GetDirectoryName(file)!)!.Value;
        var write = new JournalFence.FileWrite("Source", child.Id, parent.Id,
            child.Id > ulong.MaxValue || parent.Id > ulong.MaxValue);
        using var outside = FileIdentity.OpenLink(Path.Combine(temp.FullName, "outside"));
        string[] expected = [Ignored, Tracked];
        var names = WorktreeLinks.Resolve(root, write, outside, []);
        Assert.NotNull(names);
        Assert.Equal(expected, names.Order(StringComparer.Ordinal));
        Assert.Null(WorktreeLinks.Resolve(root, write, outside, [new("sibling", ChangeKind.Modified)]));
        Assert.Null(WorktreeLinks.Resolve(root, write, outside, [new(Tracked, ChangeKind.Added)]));
        Assert.Null(WorktreeLinks.Resolve(root, write, outside, [new(Ignored, ChangeKind.RenamedFrom)]));

        using var journal = JournalFence.TryOpen(root);
        if (journal == null) return;
        names = journal.ResolveLinks(write, [new(Ignored, ChangeKind.Modified)]);
        Assert.NotNull(names);
        Assert.Equal(expected, names.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void RejectsUnboundedLinkExpansion()
    {
        if (!OperatingSystem.IsWindows()) return;
        for (int i = 0; i < 64; i++) Link($"Saved/link-{i}");
        Assert.Null(Resolve(Tracked));
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CreateHardLinkW(string link, string existing,
        nint security);
}
