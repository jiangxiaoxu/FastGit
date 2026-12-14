using System.Security.Cryptography;
using static FastGit.IndexFixture;
using static System.Buffers.Binary.BinaryPrimitives;

namespace FastGit;

public sealed class IndexWriterTests : IDisposable
{
    private DirectoryInfo? scratch;

    private string Save(GitIndex index)
    {
        scratch = Directory.CreateTempSubdirectory("fastgit-writer-");
        string path = Path.Combine(scratch.FullName, "index");
        File.WriteAllBytes(path, index.Data);
        return path;
    }

    public void Dispose() => scratch?.Delete(recursive: true);

    private static GitIndex Baseline(byte[]? extensions = null) =>
        GitIndex.Parse(Create(2, [Entry("a")], extensions: extensions, skipHash: true));

    private static StatUpdate Refresh(IndexEntry entry) =>
        new(entry, 1_600_000_000, 200, 1_700_000_000, 300, 0x80000000);

    [Theory]
    [InlineData(2, 20, false)]
    [InlineData(2, 32, true)]
    [InlineData(3, 20, true)]
    [InlineData(4, 32, false)]
    public void OnlyStatAndChecksumChange(int version, int hashLength, bool skipHash)
    {
        var bytes = Entry("a", version, hashLength, mode: 0x81ed);
        bytes.AsSpan(16, 8).Fill(42);
        bytes.AsSpan(28, 8).Fill(43);
        var original = Create(version, [bytes], hashLength, skipHash: skipHash);
        var index = GitIndex.Parse(original.ToArray(), hashLength);
        var update = Refresh(index.Entries[0]);

        byte[] result = IndexWriter.Serialize(index, [update]);
        var parsed = GitIndex.Parse(result, hashLength);
        Assert.Equal(original.AsSpan(), index.Data);
        Assert.Equal(!skipHash, parsed.ChecksumPresent);
        Assert.Equal(index.Entries[0] with
        {
            MTimeSeconds = update.MTimeSeconds,
            MTimeNanoseconds = update.MTimeNanoseconds,
            Size = update.Size
        }, Assert.Single(parsed.Entries));

        int start = update.Entry.Offset;
        Assert.Equal(update.CTimeSeconds, ReadUInt32BigEndian(result.AsSpan(start)));
        Assert.Equal(update.CTimeNanoseconds, ReadUInt32BigEndian(result.AsSpan(start + 4)));
        Assert.Equal(new byte[8], result[(start + 16)..(start + 24)]);
        Assert.Equal(new byte[8], result[(start + 28)..(start + 36)]);
        Assert.Equal(original[(start + 40)..^hashLength], result[(start + 40)..^hashLength]);
    }

    [Fact]
    public void OtherEntriesKeepConflictsAndExtendedFlags()
    {
        var index = GitIndex.Parse(Create(3,
        [
            Entry("a"), Entry("b", stage: 1), Entry("b", stage: 3),
            Entry("c", version: 3, extra: 0x4000), Entry("d", version: 3, extra: 0x2000),
            Entry("e", assumeValid: true)
        ]));
        var result = IndexWriter.Serialize(index, [Refresh(index.Entries[0])]);
        Assert.Equal(index.Data[index.Entries[1].Offset..^20], result[index.Entries[1].Offset..^20]);
        foreach (var entry in index.Entries[1..^1])
            Assert.Throws<NotSupportedException>(() => IndexWriter.Serialize(index, [Refresh(entry)]));
    }

    [Fact]
    public void RejectsOffsetsThatWouldOverwriteTheObjectId()
    {
        var index = Baseline();
        var entry = index.Entries[0];
        var forged = entry with { Offset = entry.Offset + 40 };
        Assert.Throws<InvalidDataException>(() => IndexWriter.Serialize(index, [Refresh(forged)]));
    }

    [Theory]
    [InlineData(20, true)]
    [InlineData(32, false)]
    public void ResetsCachesAndRebuildsExtensionHeaderDigest(int hashLength, bool skipHash)
    {
        var entry = Entry("a", hashLength: hashLength);
        var ieot = Extension("IEOT", Words(1, 12, 1));
        var tree = Extension("TREE", "\0-1 0\n"u8.ToArray());
        var reuc = Extension("REUC", [.. "b\0"u8, .. "100644\0"u8, .. "0\0"u8, .. "0\0"u8, .. entry.AsSpan(40, hashLength)]);
        var bitmap = Words(0, 1, 0, 0, 0);
        byte[] identity = [0x80, 0x00, .. new byte[128]]; // OFS_DELTA 编码的长度 128.
        var untracked = Extension("UNTR",
        [
            .. identity, .. Enumerable.Repeat((byte)1, 72), 0, 0, 0, 5,
            .. Enumerable.Repeat((byte)2, 2 * hashLength), .. ".gitignore\0"u8,
            1, 0, 0, 0, .. bitmap, .. bitmap, .. bitmap, 0
        ]);
        var fsmonitor = Extension("FSMN", [.. Words(2), .. "token\0"u8, .. Words((uint)bitmap.Length), .. bitmap]);
        byte[] headers = [.. ieot[..8], .. tree[..8], .. reuc[..8], .. untracked[..8], .. fsmonitor[..8]];
        var eoie = new byte[4 + hashLength];
        WriteInt32BigEndian(eoie, 12 + entry.Length);
        (hashLength == 20 ? SHA1.HashData(headers) : SHA256.HashData(headers)).CopyTo(eoie, 4);
        byte[] extensions = [.. ieot, .. tree, .. reuc, .. untracked, .. fsmonitor, .. Extension("EOIE", eoie)];
        var index = GitIndex.Parse(Create(2, [entry], hashLength, extensions, skipHash), hashLength);

        var untouched = IndexWriter.Serialize(index, []);
        Assert.False(index.Data.Overlaps(untouched));
        Assert.Equal(index.Data, untouched);
        var result = IndexWriter.Serialize(index, [Refresh(index.Entries[0])]);
        var parsed = GitIndex.Parse(result, hashLength);
        Assert.Equal(!skipHash, parsed.ChecksumPresent);
        Assert.Equal(new[] { "IEOT", "TREE", "REUC", "UNTR", "EOIE" }, parsed.Extensions.Select(e => e.Signature));
        int start = index.Extensions[0].Offset;
        int untrOffset = parsed.Extensions[3].Offset;
        Assert.Equal(index.Data[start..untrOffset], result[start..untrOffset]);
        byte[] expected = [.. identity, .. new byte[72], 0, 0, 0, 5, .. new byte[2 * hashLength], .. ".gitignore\0\0"u8];
        Assert.Equal(expected, result[(untrOffset + 8)..parsed.Extensions[4].Offset]);
    }

    [Fact]
    public void RejectsTruncatedUntrackedCache()
    {
        var index = Baseline(Extension("UNTR", [0x80, 0x00, 0]));
        Assert.Throws<InvalidDataException>(() => IndexWriter.Serialize(index, [Refresh(index.Entries[0])]));
    }

    [Fact]
    public void PublishesOnlyAfterValidationAndExcludesAnotherWriter()
    {
        var index = Baseline();
        var path = Save(index);
        StatUpdate[] updates = [Refresh(index.Entries[0])];
        int validations = 0;
        var result = IndexWriter.Commit(path, index, out var published, updates, () =>
        {
            validations++;
            Assert.Equal(index.Data, File.ReadAllBytes(path));
            Assert.Equal(WriteResult.Busy, IndexWriter.Commit(path, index, out _, updates, () => true));
            return true;
        });
        Assert.Equal(2, validations);
        Assert.Equal(WriteResult.Written, result);
        Assert.NotNull(published);
        Assert.NotNull(published.Previous);
        Assert.NotNull(published.Identity);
        Assert.NotEqual(published.Previous, published.Identity);
        Assert.Equal(FileIdentity.At(path), published.Identity);
        Assert.Equal(published.Data, File.ReadAllBytes(path));
        Assert.Equal(IndexWriter.Serialize(index, updates).AsSpan(),
            GitIndex.Read(path).Data);
        Assert.False(File.Exists(path + ".lock"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PublicationRequiresTheSameFileAndAllBytes(bool replace)
    {
        var index = Baseline();
        var path = Save(index);
        var previous = FileIdentity.At(path);
        Assert.Equal(WriteResult.Written, IndexWriter.Commit(path, index,
            out var published, [Refresh(index.Entries[0])], () => true));
        Assert.NotNull(published);
        Assert.Equal(previous, published.Previous);
        Assert.True(IndexWriter.Matches(path, published.Data,
            out var identity));
        Assert.Equal(published.Identity, identity);

        var stamp = File.GetLastWriteTimeUtc(path);
        if (replace)
        {
            File.WriteAllBytes(path + ".lock", published.Data);
            File.Move(path + ".lock", path, overwrite: true);
        }
        else
        {
            var changed = published.Data.ToArray();
            changed[^21] ^= 0xff;
            File.WriteAllBytes(path, changed);
        }
        File.SetLastWriteTimeUtc(path, stamp);
        Assert.Equal(replace, IndexWriter.Matches(path, published.Data,
            out identity));
        if (replace) Assert.NotEqual(published.Identity, identity);
        else Assert.Equal(published.Identity, FileIdentity.At(path));
    }

    [Fact]
    public void RecoveryCannotOpenTheWriterLockBeforeOrAfterFlush()
    {
        var index = Baseline();
        var path = Save(index);
        int probes = 0;
        var result = IndexWriter.Commit(path, index, out _, [Refresh(index.Entries[0])], () =>
        {
            // 与 IndexLock 的只读探测使用相同的访问和共享模式.
            var error = Assert.Throws<IOException>(() =>
            {
                using var probe = File.OpenHandle(path + ".lock", FileMode.Open, FileAccess.Read,
                    FileShare.Read | FileShare.Delete);
            });
            Assert.Equal(32, error.HResult & 0xffff); // ERROR_SHARING_VIOLATION
            return ++probes == 1;
        });
        Assert.Equal(2, probes);
        Assert.Equal(WriteResult.Changed, result);
        Assert.False(File.Exists(path + ".lock"));
        Assert.Equal(index.Data, File.ReadAllBytes(path));
    }

    [Fact]
    public void DoesNotTouchAnExistingLock()
    {
        var index = Baseline();
        var path = Save(index);
        File.WriteAllText(path + ".lock", "someone else's index");
        var result = IndexWriter.Commit(path, index, out _, [Refresh(index.Entries[0])], () => true);
        Assert.Equal(WriteResult.Busy, result);
        Assert.Equal("someone else's index", File.ReadAllText(path + ".lock"));
        Assert.Equal(index.Data, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void FailedValidationRollsBack(int rejectAt)
    {
        var index = Baseline();
        var path = Save(index);
        int validations = 0;
        var result = IndexWriter.Commit(path, index, out var published,
            [Refresh(index.Entries[0])], () => ++validations < rejectAt);
        Assert.Equal(WriteResult.Changed, result);
        Assert.Null(published);
        Assert.Equal(rejectAt, validations);
        Assert.Equal(index.Data, File.ReadAllBytes(path));
        Assert.False(File.Exists(path + ".lock"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DetectsExternalReplacementEvenWithSameSizeMtimeAndZeroChecksum(bool late)
    {
        var index = Baseline();
        var path = Save(index);
        var timestamp = File.GetLastWriteTimeUtc(path);
        var replacement = index.Data.ToArray();
        replacement[index.Entries[0].Offset + 40] ^= 0xff;
        void Replace()
        {
            File.WriteAllBytes(path, replacement);
            File.SetLastWriteTimeUtc(path, timestamp);
        }
        if (!late)
            Replace();
        int validations = 0;
        var result = IndexWriter.Commit(path, index, out _, [Refresh(index.Entries[0])], () =>
        {
            if (++validations == 2)
                Replace();
            return true;
        });
        Assert.Equal(WriteResult.Changed, result);
        Assert.Equal(late ? 2 : 0, validations);
        Assert.Equal(replacement, File.ReadAllBytes(path));
        Assert.False(File.Exists(path + ".lock"));
    }

    [Fact]
    public void DoesNotResurrectADeletedIndex()
    {
        var index = Baseline();
        var path = Save(index);
        File.Delete(path);
        Assert.Equal(WriteResult.Changed, IndexWriter.Commit(path, index, out _, [Refresh(index.Entries[0])], () => true));
        Assert.False(File.Exists(path));
        Assert.False(File.Exists(path + ".lock"));
    }

    [Fact]
    public void RefusesUnknownExtensionAndReleasesLock()
    {
        var index = Baseline(Extension("TEST", [1, 2, 3]));
        var path = Save(index);
        Assert.Throws<NotSupportedException>(() => IndexWriter.Commit(path, index, out _, [Refresh(index.Entries[0])], () => true));
        Assert.Equal(index.Data, File.ReadAllBytes(path));
        Assert.False(File.Exists(path + ".lock"));
    }

    [Fact]
    public void PropagatesFailureAfterFlushWithoutPublishing()
    {
        var index = Baseline();
        var path = Save(index);
        int validations = 0;
        Assert.Throws<IOException>(() => IndexWriter.Commit(path, index, out _, [Refresh(index.Entries[0])],
            () => ++validations == 1 ? true : throw new IOException("validation failed")));
        Assert.Equal(index.Data, File.ReadAllBytes(path));
        Assert.False(File.Exists(path + ".lock"));
    }

    [Fact]
    public void BlockedRenameLeavesTheOldIndexIntact()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var index = Baseline();
        var path = Save(index);
        using var reader = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        int validations = 0;
        var failure = Record.Exception(() => IndexWriter.Commit(path, index, out _, [Refresh(index.Entries[0])], () =>
        {
            validations++;
            return true;
        }));
        Assert.Equal(2, validations);
        Assert.True(failure is IOException or UnauthorizedAccessException);
        Assert.Equal(index.Data, File.ReadAllBytes(path));
        Assert.False(File.Exists(path + ".lock"));
    }
}
