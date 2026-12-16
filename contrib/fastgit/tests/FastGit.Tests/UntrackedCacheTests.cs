using System.Text;
using static FastGit.IndexFixture;

namespace FastGit;

public sealed class UntrackedCacheTests
{
    private const uint IndexSecond = 1_700_000_000;
    private const uint Earlier = IndexSecond - 1;
    private static readonly DateTime Baseline =
        DateTimeOffset.FromUnixTimeSeconds(IndexSecond).UtcDateTime.AddMilliseconds(750);
    private static readonly byte[] Ident = "Location X, system Windows\0"u8.ToArray();
    private static readonly byte[] EmptyBitmap = Words(0, 1, 0, 0, 0);

    private static byte[] Stat(uint mtime) => Words(Earlier, 0, mtime, 1, 0, 0, 0, 0, 1);

    private static byte[] Cache(int hashLength = 20, uint info = Earlier, uint excludes = Earlier,
        uint child = Earlier, uint flags = 0, byte[]? checkOnly = null, byte[]? valid = null,
        byte rootChildren = 64)
    {
        // DFS: root 和 63 个叶子有效, 第 64 个子目录无效, 其子目录仍有效.
        var leaves = Enumerable.Range(0, 63).SelectMany(i => Encoding.UTF8.GetBytes($"\0\0d{i:D2}\0"));
        // EWAH: 一个全 1 的 run 加一个 literal. OID 位图则跳过前 64 个目录.
        valid ??= Words(66, 2, 2, 3, 0, 2, 0);
        var oids = Words(66, 2, 2, 2, 0, 3, 0);
        return
        [
            (byte)Ident.Length, .. Ident, .. Stat(info), .. Stat(excludes), .. Words(flags),
            .. Enumerable.Repeat((byte)1, 2 * hashLength), .. ".gitignore\0"u8,
            66, 0, rootChildren, 0, .. leaves, 0, 1, .. "parent\0"u8,
            1, 0, .. "child\0untracked.txt\0"u8,
            .. valid, .. (checkOnly ?? EmptyBitmap), .. oids,
            .. Enumerable.Range(0, 64).SelectMany(_ => Stat(Earlier)), .. Stat(child),
            .. Enumerable.Repeat((byte)2, 2 * hashLength), 0
        ];
    }

    private static byte[] Empty(uint flags = 0) =>
        [(byte)Ident.Length, .. Ident, .. new byte[72], .. Words(flags), .. new byte[40], .. ".gitignore\0\0"u8];

    private static GitIndex Index(byte[] cache, int hashLength = 20, bool skipHash = false, byte[]? extra = null) =>
        GitIndex.Parse(Create(2, [Entry("a", hashLength: hashLength)], hashLength,
            [.. Extension("UNTR", cache), .. (extra ?? [])], skipHash), hashLength);

    private static StatUpdate Update(GitIndex index) => new(index.Entries[0], Earlier, 0, Earlier, 0, 123);

    private static byte[] Refresh(byte[] cache, int hashLength = 20, bool skipHash = false,
        bool enabled = true, byte[]? extra = null)
    {
        var index = Index(cache, hashLength, skipHash, extra);
        var data = IndexWriter.Serialize(index, [Update(index)], enabled ? Baseline : null);
        var parsed = GitIndex.Parse(data, hashLength);
        Assert.Equal(!skipHash, parsed.ChecksumPresent);
        Assert.Equal(123u, Assert.Single(parsed.Entries).Size);
        var extension = Assert.Single(parsed.Extensions);
        Assert.Equal("UNTR", extension.Signature);
        return data[(extension.Offset + 8)..^hashLength];
    }

    [Theory]
    [InlineData(20, false)]
    [InlineData(20, true)]
    [InlineData(32, false)]
    [InlineData(32, true)]
    public void PreservesSafeCacheByteForByte(int hashLength, bool skipHash)
    {
        var cache = Cache(hashLength);
        Assert.Equal(cache, Refresh(cache, hashLength, skipHash));
    }

    [Fact]
    public void SameSecondOrLaterResetsTheWholeCache()
    {
        Assert.Equal(Empty(), Refresh(Cache(child: IndexSecond)));
        Assert.Equal(Empty(), Refresh(Cache(child: IndexSecond + 1)));
        Assert.Equal(Empty(), Refresh(Cache(info: IndexSecond)));
        Assert.Equal(Empty(), Refresh(Cache(excludes: IndexSecond)));
    }

    [Fact]
    public void RequiresBaselineAllModeAndNoFsmonitor()
    {
        Assert.Equal(Empty(), Refresh(Cache(), enabled: false));
        Assert.Equal(Empty(6), Refresh(Cache(flags: 6))); // DIR_SHOW_OTHER_DIRECTORIES | DIR_HIDE_EMPTY_DIRECTORIES
        Assert.Equal(Empty(), Refresh(Cache(checkOnly: Words(1, 2, 2, 0, 0, 1, 0))));
        var fsmonitor = Extension("FSMN",
            [.. Words(2), .. "token\0"u8, .. Words((uint)EmptyBitmap.Length), .. EmptyBitmap]);
        Assert.Equal(Empty(), Refresh(Cache(), extra: fsmonitor));
    }

    [Fact]
    public void MalformedTreeOrBitmapFallsBackToEmptyCache()
    {
        Assert.Equal(Empty(), Refresh(Cache(rootChildren: 63)));
        Assert.Equal(Empty(), Refresh(Cache(valid: Words(66, 2, 4, 3, 0, 2, 0)))); // 缺少第二个 literal.
        Assert.Equal(Empty(), Refresh(Cache(valid: Words(66, 2, 2, 3, 0, 4, 0)))); // 超出目录范围.
        Assert.Equal(Empty(), Refresh(Cache(valid: Words(65, 2, 2, 3, 0, 1, 0)))); // 无效目录含未跟踪名.
        Assert.Equal(Empty(), Refresh([.. Cache()[..^2], 0])); // OID 截断.
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectsIdenticalBytesWithChangedIndexTime(bool afterFlush)
    {
        var scratch = Directory.CreateTempSubdirectory("fastgit-untr-");
        try
        {
            var index = Index(Cache(), skipHash: true);
            string path = Path.Combine(scratch.FullName, "index");
            File.WriteAllBytes(path, index.Data);
            File.SetLastWriteTimeUtc(path, Baseline);
            void Retimestamp() => File.SetLastWriteTimeUtc(path, Baseline.AddMilliseconds(-500));
            if (!afterFlush)
                Retimestamp();
            int validations = 0;
            var result = IndexWriter.Commit(path, index, out var published, [Update(index)], () =>
            {
                if (++validations == 2 && afterFlush)
                    Retimestamp();
                return true;
            }, Baseline);
            Assert.Equal(WriteResult.Changed, result);
            Assert.Equal(afterFlush ? 2 : 0, validations);
            Assert.Null(published);
            Assert.Equal(index.Data, File.ReadAllBytes(path));
            Assert.False(File.Exists(path + ".lock"));
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }
}
