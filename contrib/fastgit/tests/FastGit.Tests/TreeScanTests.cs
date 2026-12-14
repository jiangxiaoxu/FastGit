using static System.Buffers.Binary.BinaryPrimitives;
using static FastGit.IndexFixture;

namespace FastGit;

public sealed class TreeScanTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("fastgit-tree-");
    private string Full(string path) => Path.Combine(root.FullName, path);
    public void Dispose() => root.Delete(recursive: true);

    private void Write(string path, string text = "sample")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Full(path))!);
        File.WriteAllText(Full(path), text);
        File.SetLastWriteTimeUtc(Full(path), DateTime.UnixEpoch.AddSeconds(1_700_000_000));
    }

    private byte[] Tracked(string path, uint mode = 0x81a4, string text = "sample")
    {
        Write(path, text);
        var info = new FileInfo(Full(path));
        var current = StatScan.Current(default, info.Length, info.CreationTimeUtc.ToFileTimeUtc(), info.LastWriteTimeUtc.ToFileTimeUtc());
        var entry = Entry(path, mode: mode);
        Words(current.CTimeSeconds, current.CTimeNanoseconds, current.MTimeSeconds, current.MTimeNanoseconds,
            0, 0, mode, 0, 0, current.Size).CopyTo(entry, 0);
        return entry;
    }

    private TreeScan Scan(GitIndex index, bool trust = true, long indexSeconds = 1_800_000_000) =>
        TreeScan.Read(root.FullName, index, trust, indexSeconds);

    [Fact]
    public void VisitsOnlyTrackedAncestorsAndReturnsTheTopOfEachUntrackedTree()
    {
        if (!OperatingSystem.IsWindows()) return;
        var index = GitIndex.Parse(Create(2, [
            Tracked("a-b"), Tracked("a/file"), Tracked("a/nested/deeper/item"), Tracked("two/item", mode: 0x81ed)
        ]));
        Write(".git/config");
        Write(".gitignore", "*.txt\n");
        Write("a/ignored.txt");
        Write("a/nested/.git/config");
        Write("a/new/sub/file");
        Write("fresh/sub/file");
        Write("two/zzz");
        File.SetAttributes(Full("two/zzz"), FileAttributes.Hidden);

        var scan = Scan(index);
        Assert.Equal(5, scan.Directories);
        Assert.Empty(scan.Candidates);
        Assert.Equal(new[] { ".gitignore", "a/ignored.txt", "a/nested/.git", "a/new", "fresh", "two/zzz" }, scan.Others);
    }

    [Fact]
    public void EmptyIndexStillScansRootAndSkipsWorktreeGitFile()
    {
        if (!OperatingSystem.IsWindows()) return;
        Write(".git", "gitdir: elsewhere\n");
        Write("root-file");
        Directory.CreateDirectory(Full("unused"));
        var scan = Scan(GitIndex.Parse(Create(2, [])));
        Assert.Equal(1, scan.Directories);
        Assert.Equal(new[] { "root-file", "unused" }, scan.Others);
        Assert.Empty(scan.Candidates);
    }

    [Fact]
    public void IncludesMissingSubtreesSmudgedFilesAndSpecialModesInIndexOrder()
    {
        if (!OperatingSystem.IsWindows()) return;
        byte[] smudge = Tracked("smudge");
        WriteUInt32BigEndian(smudge.AsSpan(36), 0);
        var index = GitIndex.Parse(Create(2, [
            Tracked("changed"), Tracked("deleted"), Tracked("empty", text: ""), Tracked("gone/dir/file"),
            Tracked("link", mode: 0xa000), smudge, Tracked("unchanged")
        ]));
        File.AppendAllText(Full("changed"), "longer");
        File.Delete(Full("deleted"));
        Directory.Delete(Full("gone"), recursive: true);
        var scan = Scan(index);
        Assert.Empty(scan.Others);
        Assert.Equal(new[] { "changed", "deleted", "empty", "gone/dir/file", "link", "smudge" },
            scan.Candidates.Select(e => e.Path));
    }

    [Fact]
    public void RechecksEmptyBlobAtRacyBoundary()
    {
        if (!OperatingSystem.IsWindows()) return;
        var file = Tracked("file", mode: 0x81ed, text: "");
        Convert.FromHexString("e69de29bb2d1d6434b8b29ae775ad8c2e48c5391")
            .CopyTo(file, 40);
        var index = GitIndex.Parse(Create(2, [file]));
        long modified = index.Entries[0].MTimeSeconds;
        Assert.Empty(Scan(index, indexSeconds: modified + 1).Candidates);
        Assert.Single(Scan(index, indexSeconds: modified).Candidates);
    }

    [Fact]
    public void DistinguishesCreationTimeAndRacyModificationTime()
    {
        if (!OperatingSystem.IsWindows()) return;
        byte[] bytes = Tracked("file");
        bytes[7] ^= 1;
        var index = GitIndex.Parse(Create(2, [bytes]));
        Assert.Empty(Scan(index, trust: false).Candidates);
        Assert.Single(Scan(index, trust: true).Candidates);
        Assert.Single(Scan(index, trust: false, indexSeconds: 1_700_000_000).Candidates);
    }

    [Fact]
    public void RejectsCaseAliasesAndDirectoryFileConflicts()
    {
        if (!OperatingSystem.IsWindows()) return;
        Write("File");
        Assert.Throws<NotSupportedException>(() => Scan(GitIndex.Parse(Create(2, [Entry("file")]))));
        Assert.Throws<NotSupportedException>(() => Scan(GitIndex.Parse(Create(2, [Entry("A/a"), Entry("a/b")]))));
        Assert.Throws<NotSupportedException>(() => Scan(GitIndex.Parse(Create(2, [Entry("File/item")]))));
        Directory.CreateDirectory(Full("folder"));
        Assert.Throws<NotSupportedException>(() => Scan(GitIndex.Parse(Create(2, [Entry("folder")]))));
    }

    [Fact]
    public void UsesLongUnicodePathsAndDoesNotDescendIntoUnknownDirectories()
    {
        if (!OperatingSystem.IsWindows()) return;
        string parent = $"{new string('a', 140)}/{new string('b', 140)}/文本";
        var index = GitIndex.Parse(Create(2, [Tracked(parent + "/file")]));
        Write(parent + "/新增/子目录/文件");
        var scan = Scan(index);
        Assert.Equal(4, scan.Directories);
        Assert.Empty(scan.Candidates);
        Assert.Equal(parent + "/新增", Assert.Single(scan.Others));
    }

    [Fact]
    public void RejectsUnsupportedEntriesAndTooManyTrackedChanges()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.Throws<NotSupportedException>(() => Scan(GitIndex.Parse(Create(2, [Entry("sub", mode: 0xe000)]))));
        Assert.Throws<NotSupportedException>(() => Scan(GitIndex.Parse(Create(3, [Entry("skip", extra: 0x4000)]))));
        var missing = Enumerable.Range(0, 257).Select(i => Entry($"file-{i:D3}")).ToArray();
        Assert.Throws<NotSupportedException>(() => Scan(GitIndex.Parse(Create(2, missing))));
    }
}
