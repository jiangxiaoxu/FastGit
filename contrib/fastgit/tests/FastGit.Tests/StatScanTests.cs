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
        bool assumeValid = false, int extra = 0)
    {
        string path = FilePath(name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[size]);
        File.SetLastWriteTimeUtc(path, DateTime.UnixEpoch.AddSeconds(1_700_000_000).AddTicks(2_345_678));
        var info = new FileInfo(path);
        var entry = Entry(name, version: 3, stage: stage, mode: mode, assumeValid: assumeValid, extra: extra);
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
