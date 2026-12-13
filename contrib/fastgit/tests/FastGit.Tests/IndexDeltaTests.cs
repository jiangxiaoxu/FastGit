using static System.Buffers.Binary.BinaryPrimitives;
using static FastGit.IndexFixture;

namespace FastGit;

public sealed class IndexDeltaTests : IDisposable
{
    private readonly string _path = Path.GetTempFileName();

    public void Dispose() => File.Delete(_path);

    private GitIndex ReadDelta(GitIndex old, byte[] data,
        params string[] expected)
    {
        File.WriteAllBytes(_path, data);
        var current = old.ReadChanged(_path, out var changed);
        Assert.NotNull(changed);
        Assert.Equal(expected.Order(StringComparer.Ordinal),
            changed.Order(StringComparer.Ordinal));

        var parsed = GitIndex.Parse(data, old.HashLength);
        Assert.Equal(parsed.Version, current.Version);
        Assert.Equal(parsed.HashLength, current.HashLength);
        Assert.Equal(parsed.ChecksumPresent, current.ChecksumPresent);
        Assert.Equal(parsed.Entries, current.Entries);
        Assert.Equal(parsed.Extensions, current.Extensions);
        Assert.Equal(data, current.Data);
        return current;
    }

    [Theory]
    [InlineData(2, 20, true)]
    [InlineData(2, 20, false)]
    [InlineData(3, 32, true)]
    [InlineData(3, 32, false)]
    public void ReusesPathsAndKeepsTheOldSnapshotIntact(int version,
        int hashLength, bool skipHash)
    {
        var entries = Enumerable.Range(0, 2049)
            .Select(i => Entry($"dir/file-{i:D4}", version, hashLength))
            .ToArray();
        var before = Create(version, entries, hashLength, skipHash: skipHash);
        var old = GitIndex.Parse(before, hashLength);

        byte[] middle = entries[1024];
        WriteUInt32BigEndian(middle.AsSpan(8), 42);
        WriteUInt32BigEndian(middle.AsSpan(12), 37);
        WriteUInt32BigEndian(middle.AsSpan(24), 0x81ed);
        WriteUInt32BigEndian(middle.AsSpan(36), 19);
        middle[40 + hashLength - 1] ^= 1;
        var after = Create(version, entries, hashLength, skipHash: skipHash);
        var current = ReadDelta(old, after, "dir/file-1024");
        Assert.NotSame(old.Entries, current.Entries);
        Assert.Equal(0x81a4u, old.Entries[1024].Mode);
        Assert.Equal((byte)hashLength, old.ObjectId(old.Entries[1024])[^1]);
        for (int i = 0; i < entries.Length; i++)
            Assert.Same(old.Entries[i].Path, current.Entries[i].Path);
    }

    [Fact]
    public void ReportsAllUncachedFieldsAndConsecutiveChangedEntries()
    {
        int[] offsets = [0, 4, 16, 20, 28, 32, 40, 59];
        var names = offsets.Select(i => $"file-{i:D2}").ToArray();
        var entries = names.Select(n => Entry(n)).ToArray();
        var old = GitIndex.Parse(Create(2, entries, skipHash: true));
        for (int i = 0; i < entries.Length; i++)
            entries[i][offsets[i]] ^= 1;

        var after = Create(2, entries, skipHash: true);
        var current = ReadDelta(old, after, names);
        Assert.Same(old.Entries, current.Entries);
        Assert.Equal(21, current.ObjectId(current.Entries[^1])[^1]);
        Assert.Same(current.Entries, ReadDelta(current, after).Entries);
    }

    [Fact]
    public void ReadsNewFileWithTheSameLengthAndTimestamp()
    {
        File.WriteAllBytes(_path, Create(2, [Entry("a")], skipHash: true));
        var old = GitIndex.Read(_path);
        var id = FileIdentity.At(_path);
        string replacement = Path.GetTempFileName();
        try
        {
            var entry = Entry("a");
            entry[40] ^= 1;
            var data = Create(2, [entry], skipHash: true);
            File.WriteAllBytes(replacement, data);
            File.SetLastWriteTimeUtc(replacement,
                File.GetLastWriteTimeUtc(_path));
            File.Move(replacement, _path, overwrite: true);
            Assert.NotEqual(id, FileIdentity.At(_path));
            var current = old.ReadChanged(_path, out var changed);
            Assert.Equal("a", Assert.Single(changed!));
            Assert.Equal(data, current.Data);
        }
        finally
        {
            File.Delete(replacement);
        }
    }

    [Fact]
    public void DetectsRenamesEvenWhenStatAlsoChangedAtTheSameOffset()
    {
        var old = GitIndex.Parse(Create(2, [Entry("File"), Entry("z")]));
        var renamed = Entry("file");
        renamed[0] ^= 1;
        ReadDelta(old, Create(2, [renamed, Entry("z")]), "File", "file");
    }

    [Fact]
    public void MergesByGitOrderAndReportsEveryChangedStageOnce()
    {
        var old = GitIndex.Parse(Create(3, [
            Entry("a"), Entry("b", stage: 1), Entry("b", stage: 2),
            Entry("c", extra: 0x4000), Entry("d"), Entry("\U00010000")
        ]));
        var current = ReadDelta(old, Create(3, [
            Entry("b", stage: 2), Entry("b", stage: 3),
            Entry("c", extra: 0x2000), Entry("d", assumeValid: true),
            Entry("\ue000"), Entry("\U00010000"), Entry("\U00010001")
        ]), "a", "b", "c", "d", "\ue000", "\U00010001");
        ReadDelta(current, old.Data,
            "a", "b", "c", "d", "\ue000", "\U00010001");
    }

    [Fact]
    public void IgnoresOffsetsAndCompressionButTracksV4ObjectChanges()
    {
        var old = GitIndex.Parse(Create(2, [Entry("aa"), Entry("ab")]));
        var a = Entry("aa", 4);
        var b = Entry("ab", 4, compressed: [1, 98]);
        var compressed = ReadDelta(old, Create(4, [a, b]));
        b[40] ^= 1;
        var current = ReadDelta(compressed, Create(4, [a, b]), "ab");
        Assert.Same(compressed.Entries, current.Entries);
        var full = Entry("ab", 4, compressed: [2, 97, 98]);
        full[40] ^= 1;
        ReadDelta(current, Create(4, [a, full]));
    }

    [Fact]
    public void RevalidatesExtensionsWhenOnlyMetadataChanges()
    {
        var entry = Entry("a");
        var old = GitIndex.Parse(Create(2, [entry]));
        var current = ReadDelta(old, Create(2, [entry],
            extensions: Extension("Xabc", [1, 2]), skipHash: true));
        Assert.Same(old.Entries, current.Entries);
        ReadDelta(current, old.Data);

        File.WriteAllBytes(_path, Create(2, [entry],
            extensions: Extension("link", []), skipHash: true));
        Assert.Throws<NotSupportedException>(() =>
            current.ReadChanged(_path, out _));
        File.WriteAllBytes(_path, Create(2, [entry],
            extensions: Extension("IEOT", Words(1, 13, 1))));
        Assert.Throws<InvalidDataException>(() =>
            current.ReadChanged(_path, out _));
    }

    [Fact]
    public void RejectsCorruptChecksumModePaddingAndFlags()
    {
        var old = GitIndex.Parse(Create(2, [Entry("name")]));
        byte[] corrupt = (byte[])old.Data.Clone();
        corrupt[12] ^= 1;
        File.WriteAllBytes(_path, corrupt);
        Assert.Throws<InvalidDataException>(() =>
            old.ReadChanged(_path, out _));

        var badPadding = Entry("name");
        badPadding[0] ^= 1;
        badPadding[^1] ^= 1;
        foreach (var entry in new[] { Entry("name", mode: 0), badPadding,
                     Entry("name", extra: 0x4000) })
        {
            File.WriteAllBytes(_path, Create(2, [entry], skipHash: true));
            Assert.Throws<InvalidDataException>(() =>
                old.ReadChanged(_path, out _));
        }
        File.WriteAllBytes(_path, Create(2, [Entry("name", mode: 0x4000)]));
        Assert.Throws<NotSupportedException>(() =>
            old.ReadChanged(_path, out _));
    }

    [Fact]
    public void FallsBackOnlyAboveTheDistinctPathLimit()
    {
        var names = Enumerable.Range(0, 513).Select(i => $"{i:D3}").ToArray();
        var entries = names.Select(n => Entry(n)).ToArray();
        var old = GitIndex.Parse(Create(2, entries));
        foreach (var entry in entries[..512]) entry[0] ^= 1;
        ReadDelta(old, Create(2, entries), names[..512]);
        entries[^1][0] ^= 1;
        var after = Create(2, entries);
        File.WriteAllBytes(_path, after);
        var empty = GitIndex.Parse(Create(2, []));
        foreach (var source in new[] { old, empty })
        {
            var current = source.ReadChanged(_path, out var changed);
            Assert.Null(changed);
            Assert.Equal(after, current.Data);
        }
    }
}
