using static System.Buffers.Binary.BinaryPrimitives;
using static FastGit.IndexFixture;

namespace FastGit;

public sealed class StatScanTests : IDisposable
{
    private readonly DirectoryInfo scratch = Directory.CreateTempSubdirectory("fastgit-stat-");
    private string FilePath(string name) => Path.Combine(scratch.FullName, name);
    public void Dispose() => scratch.Delete(recursive: true);

    // 用 FileInfo 独立构造基线, 避免扫描器和测试共用 FILETIME 的换算代码.
    private byte[] Add(string name, int size = 4, uint mode = 0x81a4, int stage = 0,
        bool assumeValid = false, int extra = 0, int hashLength = 20)
    {
        string path = FilePath(name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[size]);
        File.SetLastWriteTimeUtc(path, DateTime.UnixEpoch.AddSeconds(1_700_000_000).AddTicks(2_345_678));
        var info = new FileInfo(path);
        var entry = Entry(name, version: 3, hashLength: hashLength,
            stage: stage, mode: mode, assumeValid: assumeValid, extra: extra);
        var stat = entry.AsSpan(0, 40);
        stat.Clear();
        WriteUInt32BigEndian(stat, (uint)new DateTimeOffset(info.CreationTimeUtc).ToUnixTimeSeconds());
        WriteUInt32BigEndian(stat[4..], (uint)(info.CreationTimeUtc.Ticks % TimeSpan.TicksPerSecond * 100));
        WriteUInt32BigEndian(stat[8..], (uint)new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeSeconds());
        WriteUInt32BigEndian(stat[12..], (uint)(info.LastWriteTimeUtc.Ticks % TimeSpan.TicksPerSecond * 100));
        WriteUInt32BigEndian(stat[24..], mode);
        WriteUInt32BigEndian(stat[36..], (uint)info.Length);
        return entry;
    }

    [Theory]
    [InlineData("e69de29bb2d1d6434b8b29ae775ad8c2e48c5391")]
    [InlineData("473a0f4c3be8a93681a267e3b1e9a7dc" +
                "da1185436fe141f7749120a303721813")]
    public void EmptyBlobsDoNotUseCandidateSlots(string emptyBlob)
    {
        if (!OperatingSystem.IsWindows()) return;
        var oid = Convert.FromHexString(emptyBlob);
        byte[] Empty(string name, uint mode = 0x81a4)
        {
            var entry = Add(name, 0, mode, hashLength: oid.Length);
            oid.CopyTo(entry, 40);
            return entry;
        }

        var clean = Enumerable.Range(0, 283)
            .Select(i => Empty($"empty-{i:D3}")).ToArray();
        var ctime = Empty("ctime");
        ctime[7] ^= 1;
        var smudged = Empty("smudged");
        smudged[40 + oid.Length - 1] ^= 1;
        var index = GitIndex.Parse(Create(3, [
            ctime, Empty("deleted"), .. clean, Empty("link", 0xa000),
            Empty("mtime"), Empty("size"), smudged
        ], oid.Length), oid.Length);
        File.Delete(FilePath("deleted"));
        DateTime time = File.GetLastWriteTimeUtc(FilePath("size"));
        File.SetLastWriteTimeUtc(FilePath("mtime"), time.AddSeconds(1));
        File.WriteAllText(FilePath("size"), "x");
        File.SetLastWriteTimeUtc(FilePath("size"), time);

        string[] expected =
            ["ctime", "deleted", "link", "mtime", "size", "smudged"];
        foreach (bool trust in new[] { true, false })
        {
            var paths = trust ? expected : expected[1..];
            var stat = StatScan.Candidates(scratch.FullName, index, trust);
            var tree = TreeScan.Read(scratch.FullName, index, trust,
                indexSeconds: 1_800_000_000);
            Assert.Equal(paths, stat.Select(e => e.Path));
            Assert.Equal(paths, tree.Candidates.Select(e => e.Path));
        }
    }

    [Fact]
    public void SelectsMissingChangedAndSmudgedFilesWithoutReadingTheirContents()
    {
        if (!OperatingSystem.IsWindows()) return;
        byte[] smudge = Add("smudge");
        WriteUInt32BigEndian(smudge.AsSpan(36), 0);
        var index = GitIndex.Parse(Create(3, [
            Add("a/unchanged"), Add("b", mode: 0x81ed), Add("deleted"), Add("dir"),
            Add("empty", size: 0), Add("modified"), Add("size"), smudge
        ]));
        byte[] original = index.Data.ToArray();
        File.Delete(FilePath("deleted"));
        File.Delete(FilePath("dir"));
        Directory.CreateDirectory(FilePath("dir"));
        File.SetLastWriteTimeUtc(FilePath("modified"), File.GetLastWriteTimeUtc(FilePath("modified")).AddSeconds(5));
        DateTime time = File.GetLastWriteTimeUtc(FilePath("size"));
        File.AppendAllText(FilePath("size"), "x");
        File.SetLastWriteTimeUtc(FilePath("size"), time);

        var candidates = StatScan.Candidates(scratch.FullName, index, true);
        Assert.Equal(new[] { "deleted", "dir", "empty", "modified", "size", "smudge" }, candidates.Select(e => e.Path));
        Assert.Equal(original.AsSpan(), index.Data);
    }

    [Fact]
    public void ComparesEveryStatFieldAndHonorsTrustCTime()
    {
        if (!OperatingSystem.IsWindows()) return;
        byte[] original = Add("sample");
        foreach (int offset in new[] { 0, 4, 8, 12, 16, 20, 28, 32, 36 })
        {
            byte[] bytes = original.ToArray();
            bytes[offset + 3] ^= 1;
            var index = GitIndex.Parse(Create(2, [bytes]));
            Assert.Single(StatScan.Candidates(scratch.FullName, index, true));
            var relaxed = StatScan.Candidates(scratch.FullName, index, false);
            if (offset < 8) Assert.Empty(relaxed);
            else Assert.Single(relaxed);
        }
    }

    [Fact]
    public void SelectsAllSpecialEntriesEvenWhenFileMetadataMatches()
    {
        if (!OperatingSystem.IsWindows()) return;
        var index = GitIndex.Parse(Create(3, [
            Add("assume", assumeValid: true), Add("conflict", stage: 2), Add("gitlink", mode: 0xe000),
            Add("intent", extra: 0x2000), Add("skip", extra: 0x4000), Add("symlink", mode: 0xa000)
        ]));
        Assert.Equal(index.Entries, StatScan.Candidates(scratch.FullName, index, false));
    }

    [Fact]
    public void SupportsLongUnicodePathsAndReusesTheBufferForShorterNames()
    {
        if (!OperatingSystem.IsWindows()) return;
        string name = $"a/{new string('b', 140)}/{new string('c', 140)}/文件.txt";
        var index = GitIndex.Parse(Create(2, [Add(name), Add("z")]));
        Assert.Empty(StatScan.Candidates(scratch.FullName.Replace('\\', '/') + "/", index, true));
        File.Delete(FilePath(name));
        Assert.Equal(name, Assert.Single(StatScan.Candidates(scratch.FullName, index, true)).Path);
    }

    [Fact]
    public void PreservesIndexOrderAcrossBlocksAndRejectsOversizedResults()
    {
        if (!OperatingSystem.IsWindows()) return;
        var entries = Enumerable.Range(0, 513).Select(i => Add($"file-{i:D3}")).ToArray();
        var index = GitIndex.Parse(Create(2, entries));
        File.Delete(FilePath("file-512"));
        File.Delete(FilePath("file-001"));
        var candidates = StatScan.Candidates(scratch.FullName, index, true);
        Assert.Equal(new[] { "file-001", "file-512" }, candidates.Select(e => e.Path));

        byte[][] missing = Enumerable.Range(0, 257).Select(i => Entry($"missing-{i:D3}")).ToArray();
        var limit = GitIndex.Parse(Create(2, missing[..256]));
        Assert.Equal(limit.Entries, StatScan.Candidates(scratch.FullName, limit, true));
        var bulk = GitIndex.Parse(Create(2, missing));
        Assert.Throws<NotSupportedException>(() => StatScan.Candidates(scratch.FullName, bulk, true));
    }

    [Fact]
    public void ConvertsFileTimeWithSubsecondPrecisionAndUsesGitSizeEncoding()
    {
        long created = DateTime.UnixEpoch.AddTicks(-1).ToFileTimeUtc();
        long modified = DateTime.UnixEpoch.AddSeconds(42).AddTicks(1).ToFileTimeUtc();
        var stat = StatScan.Current(default, 1L << 32, created, modified);
        Assert.Equal(uint.MaxValue, stat.CTimeSeconds);
        Assert.Equal(999_999_900u, stat.CTimeNanoseconds);
        Assert.Equal(42u, stat.MTimeSeconds);
        Assert.Equal(100u, stat.MTimeNanoseconds);
        Assert.Equal(0x80000000u, stat.Size);
        Assert.Equal(0u, StatScan.Current(default, 0, created, modified).Size);
        Assert.Equal(3u, StatScan.Current(default, (2L << 32) + 3, created, modified).Size);
    }
}
