using static System.Buffers.Binary.BinaryPrimitives;
using static FastGit.IndexFixture;

namespace FastGit;

public sealed class StatScanTests : IDisposable
{
    private readonly DirectoryInfo scratch = Directory.CreateTempSubdirectory("fastgit-stat-");
    private string FilePath(string name) => Path.Combine(scratch.FullName, name);
    public void Dispose() => scratch.Delete(recursive: true);

    [Theory]
    [InlineData(0, 512)]
    [InlineData(4097, 512)]
    [InlineData(51200, 512)]
    [InlineData(51201, 513)]
    [InlineData(51300, 513)]
    [InlineData(517244, 5173)]
    [InlineData(int.MaxValue, 21474837)]
    public void CandidateLimitUsesOnePercentOrTheMinimum(int entries, int expected) =>
        Assert.Equal(expected, StatScan.CandidateLimit(entries));

    [Theory]
    [InlineData(4097, 4096)]
    [InlineData(81920, 4096)]
    [InlineData(81921, 4097)]
    [InlineData(517244, 25863)]
    [InlineData(int.MaxValue, 107374183)]
    public void MetadataLimitUsesFivePercentOrTheMinimum(int entries, int expected) =>
        Assert.Equal(expected, StatScan.MetadataLimit(entries));

    [Fact]
    public void OnlyConfirmedSizeChangesUseTheExtraSlots()
    {
        var small = new StatScan.CandidateBudget(4097);
        for (int i = 0; i < 512; i++) Assert.Equal(i, small.Reserve(StatMatch.Recheck));
        Assert.Equal(512, small.Reserve(StatMatch.SizeChanged));
        Assert.False(small.Exceeded);
        Assert.Equal(-1, small.Reserve(StatMatch.Missing));
        Assert.True(small.Exceeded);
        var large = new StatScan.CandidateBudget(517244);
        for (int i = 0; i < large.Capacity; i++)
            Assert.Equal(i, large.Reserve(i < 5173 ? StatMatch.Recheck : StatMatch.SizeChanged));
        Assert.False(large.Exceeded);
        Assert.Equal(-1, large.Reserve(StatMatch.SizeChanged));
        Assert.True(large.Exceeded);
    }

    [Fact]
    public void MetadataBudgetRequiresNonzeroGitSizeAndAccountsForWraparound()
    {
        var entry = default(IndexEntry) with { Size = 4 };
        Assert.True(StatScan.SizeChanged(entry, 5));
        Assert.False(StatScan.SizeChanged(entry, (1L << 32) + 4));
        Assert.False(StatScan.SizeChanged(entry with { Size = 0x80000000 }, 1L << 32));
        Assert.False(StatScan.SizeChanged(entry with { Size = 0 }, 1));
    }

    [Fact]
    public void ConversionBatchesBoundBothFilterInputAndPathCount()
    {
        const long limit = 64L * 1024 * 1024;
        Assert.True(WorktreeFiles.FitsConversionBatch(511, limit - 1, 1));
        Assert.False(WorktreeFiles.FitsConversionBatch(512, 512, 1));
        Assert.False(WorktreeFiles.FitsConversionBatch(1, limit - 1, 2));
        Assert.True(WorktreeFiles.FitsConversionBatch(0, 0, long.MaxValue));
        Assert.False(WorktreeFiles.FitsConversionBatch(1, long.MaxValue, 0));
    }

    [Fact]
    public void ADirtyPlanDoesNotAlwaysNeedAnIndexWrite()
    {
        var index = GitIndex.Parse(Create(2, [Entry("dirty"), Entry("touched")]));
        var plan = new RefreshPlan(true);
        plan.Set(index.Entries[0], new(default, true, null));
        Assert.False(plan.HasUpdates);
        var update = new StatUpdate(index.Entries[1], 1, 0, 2, 0, 4);
        plan.Set(index.Entries[1], new(default, false, update));
        Assert.True(plan.HasUpdates);
        plan.Published([update]);
        Assert.False(plan.HasUpdates);
        Assert.Equal("dirty", Assert.Single(plan.Dirty).Key);
    }

    [Theory]
    [InlineData("ReFS", 32, 4, true)]
    [InlineData("ReFS", 2, 2, true)]
    [InlineData("NTFS", 32, 16, false)]
    [InlineData("NTFS", 1, 1, false)]
    [InlineData(null, 8, 8, false)]
    public void BoundsMetadataReadsAndSkipsOnlyExtraLargeReFsPasses(
        string? format, int processors, int limit, bool skipLarge)
    {
        Assert.Equal(limit, StatScan.WorkerLimit(format, processors));
        Assert.False(StatScan.SkipOptionalPass(format, 4096));
        Assert.Equal(skipLarge, StatScan.SkipOptionalPass(format, 4097));
    }

    [Fact]
    public void InterruptedStatScanDoesNotPublishCandidates()
    {
        if (!OperatingSystem.IsWindows()) return;
        var index = GitIndex.Parse(Create(2, [Entry("file")]));
        var stop = new CancellationToken(true);
        var error = Assert.Throws<OperationCanceledException>(() =>
            StatScan.Candidates(scratch.FullName, index, true, stop: stop));
        Assert.Equal(stop, error.CancellationToken);
    }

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
    public void TrackedOnlyScanCollectsIdsForCleanAndModifiedNames()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = scratch.FullName;
        var directory = FileIdentity.At(root)!.Value;
        Assert.False(StatScan.SupportsFileIds(root, directory with { Volume = ~directory.Volume }));
        if (!StatScan.SupportsFileIds(root, directory)) return;
        var index = GitIndex.Parse(Create(3, [
            Add("a"), Add("b/edited"), Add("gone"), Add("z")
        ]));
        File.AppendAllText(FilePath("b/edited"), "more");
        File.Delete(FilePath("gone"));
        var ids = new UInt128[index.Entries.Length];
        var candidates = StatScan.Candidates(root, index, true, ids);
        Assert.Equal(new[] { "b/edited", "gone" }, candidates.Select(e => e.Path));
        Assert.Equal(index.Entries.Select(e => FileIdentity.At(FilePath(e.Path))?.Id ?? 0), ids);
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

        // Reuse the files above. Two missing names and 511 different
        // sizes fit, but 513 potential content checks still do not.
        foreach (var data in entries) WriteUInt32BigEndian(data.AsSpan(36), 5);
        var sizes = GitIndex.Parse(Create(2, entries));
        Assert.Equal(sizes.Entries, StatScan.Candidates(scratch.FullName, sizes, true));
        Assert.Equal(sizes.Entries, TreeScan.Read(scratch.FullName, sizes, true, 1_800_000_000).Candidates);
        foreach (var data in entries)
        {
            WriteUInt32BigEndian(data.AsSpan(36), 4);
            data[8] ^= 1;
        }
        var touches = GitIndex.Parse(Create(2, entries));
        Assert.Throws<NotSupportedException>(() => StatScan.Candidates(scratch.FullName, touches, true));
        Assert.Throws<NotSupportedException>(() => TreeScan.Read(scratch.FullName, touches, true, 1_800_000_000));

        byte[][] missing = Enumerable.Range(0, 513).Select(i => Entry($"missing-{i:D3}")).ToArray();
        var limit = GitIndex.Parse(Create(2, missing[..512]));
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
