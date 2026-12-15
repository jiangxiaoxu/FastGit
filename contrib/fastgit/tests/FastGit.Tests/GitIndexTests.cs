using System.Security.Cryptography;
using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;
using static FastGit.IndexFixture;

namespace FastGit;

public sealed class GitIndexTests
{
    [Theory]
    [InlineData(2, 20, 64)]
    [InlineData(2, 32, 80)]
    [InlineData(3, 20, 72)]
    [InlineData(3, 32, 80)]
    [InlineData(4, 20, 67)]
    [InlineData(4, 32, 79)]
    public void ReadsFieldsAndPhysicalOffsets(int version, int hashLength, int firstSize)
    {
        byte[] first = Entry("a", version, hashLength, assumeValid: true, extra: version == 2 ? 0 : 0x4000);
        byte[] second = Entry("bb", version, hashLength, mode: 0x81ed, extra: version == 2 ? 0 : 0x2000,
            compressed: version == 4 ? [1, 98, 98] : null);
        byte[] data = Create(version, [first, second], hashLength);

        var index = GitIndex.Parse(data, hashLength);
        Assert.True(index.Data.Overlaps(data));
        Assert.Equal(data.Length, index.Data.Length);
        Assert.Equal(version, index.Version);
        Assert.Equal(hashLength, index.HashLength);
        Assert.True(index.ChecksumPresent);
        Assert.Empty(index.Extensions);
        Assert.Collection(index.Entries,
            e => Assert.Equal(new IndexEntry("a", 12, 0x81a4, 0, true, version != 2, false,
                0x87654321, 123456789, 0xfedcba98), e),
            e => Assert.Equal(new IndexEntry("bb", 12 + firstSize, 0x81ed, 0, false, false, version != 2,
                0x87654321, 123456789, 0xfedcba98), e));
        Assert.Equal(Enumerable.Range(1, hashLength).Select(i => (byte)i), index.ObjectId(index.Entries[1]).ToArray());
    }

    [Fact]
    public void ReadsWithoutChangingTheSourceFile()
    {
        string file = Path.GetTempFileName();
        try
        {
            var data = Create(2, [Entry("sample")], skipHash: true);
            File.WriteAllBytes(file, data);
            Assert.True(GitIndex.WithinEntryLimit(file, 1));
            Assert.False(GitIndex.WithinEntryLimit(file, 0));
            var index = GitIndex.Read(file);
            Assert.False(index.ChecksumPresent);
            Assert.Equal("sample", Assert.Single(index.Entries).Path);
            Assert.Equal(data, File.ReadAllBytes(file));
        }
        finally
        {
            File.Delete(file);
        }
        Assert.Throws<FileNotFoundException>(() => GitIndex.Read(file));
    }

    [Fact]
    public void ScopedStatusAdmitsUnflaggedStageZeroSymlinks()
    {
        static bool CanScope(byte[] entry) =>
            GitIndex.Parse(Create(3, [Entry("file", 3), entry])).CanScopeStatus;

        Assert.True(CanScope(Entry("link", 3, mode: 0xa000)));
        Assert.False(CanScope(Entry("link", 3, mode: 0xa000, stage: 2)));
        Assert.False(CanScope(Entry("link", 3, mode: 0xa000, assumeValid: true)));
        Assert.False(CanScope(Entry("link", 3, mode: 0xa000, extra: 0x4000)));
        Assert.False(CanScope(Entry("link", 3, mode: 0xa000, extra: 0x2000)));
        Assert.False(CanScope(Entry("sub", 3, mode: 0xe000)));
        Assert.True(CanScope(Entry("ordinary", 3, stage: 2)));
    }

    [Fact]
    public void ChecksTheEntryLimitFromTheHeaderOnly()
    {
        string file = Path.GetTempFileName();
        try
        {
            Assert.False(GitIndex.WithinEntryLimit(file, 4096));
            byte[] header = "DIRC\0\0\0\x04\0\0\x10\0"u8.ToArray();
            File.WriteAllBytes(file, header);
            Assert.True(GitIndex.WithinEntryLimit(file, 4096));
            header[11]++;
            File.WriteAllBytes(file, header);
            Assert.False(GitIndex.WithinEntryLimit(file, 4096));
            header[0] = 0;
            File.WriteAllBytes(file, header);
            Assert.False(GitIndex.WithinEntryLimit(file, 4097));
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void SortsByOriginalBytesThenStage()
    {
        // UTF-16 序与 UTF-8 字节序在这两个码位相反.
        var index = GitIndex.Parse(Create(2, [
            Entry("\ue000", stage: 1),
            Entry("\ue000", stage: 2, mode: 0xa000),
            Entry("\ue000", stage: 3, mode: 0xe000),
            Entry("\U00010000")
        ]));
        Assert.Equal(new[] { 1, 2, 3, 0 }, index.Entries.Select(e => e.Stage));
        Assert.Equal(0xa000u, index.Entries[1].Mode);
        Assert.Equal(0xe000u, index.Entries[2].Mode);
    }

    [Fact]
    public void V4ReconstructsUtf8BeforeDecodingAndHandlesMultiByteStripCounts()
    {
        string longPath = new('a', 130);
        var index = GitIndex.Parse(Create(4, [
            Entry(longPath, 4),
            Entry("d/é", 4, compressed: [0x80, 0x02, 100, 47, 0xc3, 0xa9]),
            Entry("d/ê", 4, stage: 1, compressed: [1, 0xaa]),
            Entry("d/ê", 4, stage: 3, compressed: [0])
        ]));
        Assert.Equal(new[] { longPath, "d/é", "d/ê", "d/ê" }, index.Entries.Select(e => e.Path));
    }

    [Fact]
    public void ReadsGitForWindowsThreadedV4Sha256Index()
    {
        // Git 2.56.1.windows.2, SHA-256 仓库, index.version=4, index.threads=2.
        // 用 update-index --cacheinfo 添加 4 个空 blob. 直接使用原始记录, 独立于 IndexFixture.
        const string entry =
            "000000000000000000000000000000000000000000000000000081A4000000000000000000000000" +
            "473A0F4C3BE8A93681A267E3B1E9A7DCDA1185436FE141F7749120A3037218130006";
        byte[] data = Convert.FromHexString(
            "444952430000000400000004" +
            entry + "006469722F616100" +
            entry + "016200" +
            entry + "066469722F616300" +
            entry + "016400" +
            "49454F5400000014000000010000000C00000002000000AB00000002" +
            "454F4945000000240000014A" +
            "2C725382CC337BACA24A10877FC437C69A4AF35BE068277CF46554393DAE248A" +
            "97BDABE403E5B436999607D6AE2656E0A72CC5CC8CFFA7649902C790F280DC89");

        var index = GitIndex.Parse(data, 32);
        Assert.Equal(new[] { "dir/aa", "dir/ab", "dir/ac", "dir/ad" }, index.Entries.Select(e => e.Path));
        Assert.Equal(new[] { 12, 94, 171, 253 }, index.Entries.Select(e => e.Offset));
        Assert.Equal(new[] { "IEOT", "EOIE" }, index.Extensions.Select(e => e.Signature));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void LengthFieldSaturatesAt4095(int version)
    {
        string path = string.Concat(Enumerable.Repeat("folder/", 600)) + "file";
        var index = GitIndex.Parse(Create(version, [Entry(path, version)]));
        Assert.Equal(path, Assert.Single(index.Entries).Path);
    }

    [Theory]
    [InlineData(20, true)]
    [InlineData(32, false)]
    public void PreservesExtensionBoundariesAndChecksTheSeparateHeaderDigest(int hashLength, bool skipHash)
    {
        byte[] first = Entry("a", hashLength: hashLength);
        byte[] second = Entry("b", hashLength: hashLength);
        int secondOffset = 12 + first.Length;
        int start = secondOffset + second.Length;
        var extensions = new[]
        {
            Extension("IEOT", Words(1, 12, 1, (uint)secondOffset, 1)),
            Extension("TREE", "\0-1 0\n"u8.ToArray()),
            Extension("UNTR", [11, 22, 33]),
            Extension("FSMN", [44, 55]),
            Extension("Xabc", [])
        };
        byte[] headers = extensions.SelectMany(e => e.Take(8)).ToArray();
        byte[] digest = hashLength == 20 ? SHA1.HashData(headers) : SHA256.HashData(headers);
        byte[] eoie = Extension("EOIE", [.. Words((uint)start), .. digest]);
        byte[] all = [.. extensions.SelectMany(e => e), .. eoie];
        byte[] data = Create(2, [first, second], hashLength, all, skipHash);

        var index = GitIndex.Parse(data, hashLength);
        Assert.Equal(!skipHash, index.ChecksumPresent);
        Assert.Equal(new[] { "IEOT", "TREE", "UNTR", "FSMN", "Xabc", "EOIE" }, index.Extensions.Select(e => e.Signature));
        Assert.Equal(new IndexExtension("IEOT", start, 20), index.Extensions[0]);
        Assert.Equal(new IndexExtension("EOIE", start + all.Length - eoie.Length, 4 + hashLength), index.Extensions[^1]);
        Assert.Equal(all.AsSpan(), index.Data.Slice(start, all.Length));

        // 即使 index.skipHash 为真, EOIE 的独立哈希也不能跳过.
        all[^1] ^= 1;
        Assert.Throws<InvalidDataException>(() =>
            GitIndex.Parse(Create(2, [first, second], hashLength, all, skipHash: true), hashLength));
    }

    [Theory]
    [InlineData(20)]
    [InlineData(32)]
    public void RejectsBadChecksumsAndTruncation(int hashLength)
    {
        byte[] data = Create(2, [Entry("sample", hashLength: hashLength)], hashLength);
        for (int n = 0; n < data.Length; n++)
            Assert.Throws<InvalidDataException>(() => GitIndex.Parse(data[..n], hashLength));
        data[12] ^= 1;
        Assert.Throws<InvalidDataException>(() => GitIndex.Parse(data, hashLength));
    }

    [Fact]
    public void RejectsBadHeadersBeforeAllocatingEntries()
    {
        byte[] data = Create(2, [], skipHash: true);
        Assert.Empty(GitIndex.Parse(data).Entries);
        data[0] = 0;
        Assert.Throws<InvalidDataException>(() => GitIndex.Parse(data));
        data[0] = (byte)'D';
        WriteUInt32BigEndian(data.AsSpan(8), uint.MaxValue);
        Assert.Throws<InvalidDataException>(() => GitIndex.Parse(data));
        Assert.Throws<NotSupportedException>(() => GitIndex.Parse(Create(5, [])));
        Assert.Throws<NotSupportedException>(() => GitIndex.Parse(data, 16));
    }

    [Fact]
    public void RejectsMalformedFieldsAndAlignmentEvenWithValidChecksum()
    {
        byte[] entry = Entry("ab");
        entry[^1] = 42;
        Assert.Throws<InvalidDataException>(() => GitIndex.Parse(Create(2, [entry])));
        entry = Entry("ab");
        entry[61] = 1;
        Assert.Throws<InvalidDataException>(() => GitIndex.Parse(Create(2, [entry])));
        entry = Entry("ab");
        entry[62] = 0;
        Assert.Throws<InvalidDataException>(() => GitIndex.Parse(Create(2, [entry])));
        Assert.Throws<InvalidDataException>(() => GitIndex.Parse(Create(2, [Entry("ab")[..^1]])));
        Assert.Throws<InvalidDataException>(() => GitIndex.Parse(Create(2, [Entry("a", mode: 0)])));
        Assert.Throws<InvalidDataException>(() => GitIndex.Parse(Create(2, [Entry("a", extra: 0x2000)])));
        Assert.Throws<NotSupportedException>(() => GitIndex.Parse(Create(3, [Entry("a", extra: 1)])));
    }

    [Fact]
    public void RejectsMalformedCompressionAndTruncatedVariableIntegers()
    {
        Assert.Throws<InvalidDataException>(() => GitIndex.Parse(Create(4, [Entry("a", 4, compressed: [1, 97])])));
        Assert.Throws<InvalidDataException>(() => GitIndex.Parse(Create(4, [Entry("a", 4)[..^1]])));
        Assert.Throws<InvalidDataException>(() => GitIndex.Parse(Create(4,
            [Entry("a", 4), Entry("b", 4, compressed: [0, 98])])));
        int pos = 0;
        Assert.Throws<InvalidDataException>(() => GitIndex.ReadVariableInt([0x80], ref pos, int.MaxValue));
        pos = 0;
        Assert.Throws<InvalidDataException>(() =>
            GitIndex.ReadVariableInt([0xff, 0xff, 0xff, 0xff, 0xff, 0], ref pos, int.MaxValue));
    }

    [Theory]
    [InlineData("b", 0, "a", 0)]
    [InlineData("a", 0, "a", 1)]
    [InlineData("a", 1, "a", 1)]
    [InlineData("a", 2, "a", 1)]
    public void RejectsUnorderedOrDuplicateEntries(string a, int stageA, string b, int stageB)
    {
        Assert.Throws<InvalidDataException>(() =>
            GitIndex.Parse(Create(2, [Entry(a, stage: stageA), Entry(b, stage: stageB)])));
    }

    [Theory]
    [InlineData("")]
    [InlineData("/a")]
    [InlineData("a/")]
    [InlineData("a//b")]
    [InlineData("a/./b")]
    [InlineData("../outside")]
    [InlineData("a/.GiT/index")]
    public void RejectsInvalidPathComponents(string name)
    {
        Assert.Throws<InvalidDataException>(() => GitIndex.Parse(Create(2, [Entry(name)])));
    }

    [Theory]
    [InlineData(@"..\outside")]
    [InlineData("file:stream")]
    [InlineData("a/git~1/index")]
    [InlineData("a/.git./index")]
    [InlineData("con.dat")]
    [InlineData("dir/LPT1 .txt")]
    [InlineData("a/dir /file")]
    public void DefersAmbiguousWindowsNamesToGit(string name)
    {
        Assert.Throws<NotSupportedException>(() => GitIndex.Parse(Create(2, [Entry(name)])));
    }

    [Fact]
    public void DefersSplitSparseNonUtf8AndUnknownRequiredExtensions()
    {
        byte[] nonUtf8 = Entry("a");
        nonUtf8[62] = 0xff;
        Assert.Throws<NotSupportedException>(() => GitIndex.Parse(Create(2, [nonUtf8])));
        Assert.Throws<NotSupportedException>(() => GitIndex.Parse(Create(2, [Entry(""), Entry("")],
            extensions: Extension("link", new byte[20]))));
        Assert.Throws<NotSupportedException>(() => GitIndex.Parse(Create(3, [Entry("dir/", mode: 0x4000, extra: 0x4000)])));
        Assert.Throws<NotSupportedException>(() => GitIndex.Parse(Create(2, [], extensions: Extension("sdir", []))));
        Assert.Throws<NotSupportedException>(() => GitIndex.Parse(Create(2, [], extensions: Extension("new!", []))));
    }

    [Fact]
    public void RejectsTruncatedDuplicateAndMisdirectedExtensions()
    {
        var tree = Extension("TREE", "\0-1 0\n"u8.ToArray());
        byte[] eoie = Extension("EOIE", [.. Words(12), .. SHA1.HashData(tree[..8])]);
        Assert.Throws<InvalidDataException>(() => GitIndex.Parse(Create(2, [], extensions: tree[..7])));
        Assert.Throws<InvalidDataException>(() => GitIndex.Parse(Create(2, [], extensions: tree[..^1])));
        Assert.Throws<InvalidDataException>(() => GitIndex.Parse(Create(2, [], extensions: [.. tree, .. tree])));
        Assert.Throws<InvalidDataException>(() => GitIndex.Parse(Create(2, [], extensions: [.. tree, .. eoie, .. tree])));
        Assert.Throws<InvalidDataException>(() => GitIndex.Parse(Create(2, [Entry("a")], extensions: [.. tree, .. eoie])));
        Assert.Throws<InvalidDataException>(() => GitIndex.Parse(Create(2, [Entry("a")],
            extensions: Extension("IEOT", Words(1, 13, 1)))));
        Assert.Throws<InvalidDataException>(() => GitIndex.Parse(Create(2, [Entry("a")],
            extensions: Extension("IEOT", Words(1, 12, uint.MaxValue)))));
        byte[] first = Entry("aa", 4);
        byte[] second = Entry("ab", 4, compressed: [1, 98]);
        Assert.Throws<InvalidDataException>(() => GitIndex.Parse(Create(4, [first, second],
            extensions: Extension("IEOT", Words(1, 12, 1, (uint)(12 + first.Length), 1)))));
    }
}

internal static class IndexFixture
{
    public static byte[] Create(int version, byte[][] entries, int hashLength = 20, byte[]? extensions = null,
        bool skipHash = false)
    {
        byte[] body = [.. "DIRC"u8, .. Words((uint)version, (uint)entries.Length),
            .. entries.SelectMany(e => e), .. (extensions ?? [])];
        byte[] checksum = skipHash ? new byte[hashLength] :
            hashLength == 20 ? SHA1.HashData(body) : SHA256.HashData(body);
        return [.. body, .. checksum];
    }

    public static byte[] Entry(string path, int version = 2, int hashLength = 20, int stage = 0,
        uint mode = 0x81a4, bool assumeValid = false, int extra = 0, byte[]? compressed = null)
    {
        byte[] stat = Words(1, 2, 0x87654321, 123456789, 5, 6, mode, 8, 9, 0xfedcba98);
        byte[] name = Encoding.UTF8.GetBytes(path);
        byte[] flags = new byte[extra != 0 ? 4 : 2];
        WriteUInt16BigEndian(flags, (ushort)(Math.Min(name.Length, 4095) | (stage << 12) |
            (extra != 0 ? 0x4000 : 0) | (assumeValid ? 0x8000 : 0)));
        if (extra != 0)
            WriteUInt16BigEndian(flags.AsSpan(2), (ushort)extra);
        byte[] encoded = compressed ?? (version == 4 ? [0, .. name] : name);
        byte[] entry = [.. stat, .. Enumerable.Range(1, hashLength).Select(i => (byte)i), .. flags, .. encoded, 0];
        if (version < 4)
            Array.Resize(ref entry, ((entry.Length + 7) / 8) * 8);
        return entry;
    }

    public static byte[] Extension(string signature, byte[] payload) =>
        [.. Encoding.ASCII.GetBytes(signature), .. Words((uint)payload.Length), .. payload];

    public static byte[] Words(params uint[] values)
    {
        byte[] result = new byte[4 * values.Length];
        for (int i = 0; i < values.Length; ++i)
            WriteUInt32BigEndian(result.AsSpan(i * 4), values[i]);
        return result;
    }
}
