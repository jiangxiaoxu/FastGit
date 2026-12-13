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
        Assert.Equal(data.AsSpan(), current.Data);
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

    [Theory]
    [InlineData(20, false)]
    [InlineData(32, false)]
    [InlineData(32, true)]
    public void RotatesBothBuffersAcrossStatAndExtensionWrites(
        int hashLength, bool skipHash)
    {
        var file = Entry("a", hashLength: hashLength);
        byte[] Image(int size) => Create(2, [file], hashLength,
            Extension("TREE", new byte[size]), skipHash);

        const int large = 1024 * 1024;
        File.WriteAllBytes(_path, Image(large));
        var first = GitIndex.Read(_path, hashLength);
        var firstBytes = first.Data;
        var firstEntries = first.Entries;

        file[8] ^= 1;
        byte[] secondImage = Image(large + 10);
        File.WriteAllBytes(_path, secondImage);
        var second = first.ReadChanged(_path, out var edits);
        Assert.Equal("a", Assert.Single(edits!));
        var secondBytes = second.Data;
        var secondEntries = second.Entries;
        Assert.NotSame(firstEntries, secondEntries);

        // Only the extension grows. Keep the independent entry array
        // available for the next write that changes a cached stat.
        byte[] thirdImage = Image(large + 100);
        File.WriteAllBytes(_path, thirdImage);
        var third = second.ReadChanged(_path, out edits, first);
        Assert.Empty(edits!);
        Assert.True(firstBytes.Overlaps(third.Data));
        Assert.Same(firstEntries, third.Entries);
        Assert.Equal(secondEntries, third.Entries);
        Assert.Equal(secondImage.AsSpan(), second.Data);
        Assert.Equal(thirdImage.AsSpan(), third.Data);
        var thirdEntry = Assert.Single(third.Entries);

        file[36] ^= 1;
        byte[] shortest = Create(2, [file], hashLength, skipHash: skipHash);
        File.WriteAllBytes(_path, shortest);
        var fourth = third.ReadChanged(_path, out edits, second);
        Assert.Equal("a", Assert.Single(edits!));
        Assert.True(secondBytes.Overlaps(fourth.Data));
        Assert.Same(secondEntries, fourth.Entries);
        Assert.Equal(thirdEntry, Assert.Single(third.Entries));
        Assert.Equal(thirdImage.AsSpan(), third.Data);
        Assert.Equal(shortest.AsSpan(), fourth.Data);
        Assert.Empty(fourth.Extensions);
        Assert.Equal(!skipHash, fourth.ChecksumPresent);
        Assert.True(IndexWriter.Matches(_path, fourth.Data));
        Assert.Equal(shortest, IndexWriter.Serialize(fourth, []));

        var update = new StatUpdate(fourth.Entries[0], 1, 2, 3, 4, 5);
        var refreshed = IndexWriter.Serialize(fourth, [update]);
        Assert.Equal(shortest.Length, refreshed.Length);
        var parsed = GitIndex.Parse(refreshed, hashLength);
        Assert.True(StatScan.Matches(parsed,
            update with { Entry = parsed.Entries[0] }, trustCTime: true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SharedEntriesStayImmutableOnBothParsingPaths(bool rename)
    {
        var file = Entry("a");
        var first = GitIndex.Parse(Create(2, [file]));
        var bytes = first.Data;
        file[40] ^= 1;
        var baseline = Create(2, [file]);
        var current = ReadDelta(first, baseline, "a");
        Assert.Same(first.Entries, current.Entries);
        var original = current.Entries[0];

        if (rename) file = Entry("b");
        file[8] ^= 1;
        var changed = Create(2, [file]);
        File.WriteAllBytes(_path, changed);
        var next = current.ReadChanged(_path, out var edits, first);
        Assert.NotNull(edits);
        Assert.Contains("a", edits);
        if (rename) Assert.Contains("b", edits);
        else Assert.DoesNotContain("b", edits);
        Assert.NotSame(current.Entries, next.Entries);
        Assert.True(bytes.Overlaps(next.Data));
        Assert.Equal(changed.AsSpan(), next.Data);
        Assert.Equal(GitIndex.Parse(changed).Entries, next.Entries);
        Assert.Equal(baseline.AsSpan(), current.Data);
        Assert.Equal(original, Assert.Single(current.Entries));
    }

    [Fact]
    public void NeverReusesBytesSharedWithTheCurrentSnapshot()
    {
        var baseline = Create(2, [Entry("a")]);
        var current = GitIndex.Parse(baseline);
        var spare = GitIndex.Parse(baseline);
        var nextData = Create(2, [Entry("b")]);
        File.WriteAllBytes(_path, nextData);
        var next = current.ReadChanged(_path, out _, spare);
        Assert.False(current.Data.Overlaps(next.Data));
        Assert.Equal(Create(2, [Entry("a")]).AsSpan(), current.Data);
        Assert.Equal(nextData.AsSpan(), next.Data);
    }

    [Fact]
    public void GrowsPastSpareCapacityAndRebuildsTheEntryArray()
    {
        var current = GitIndex.Parse(Create(2, [Entry("a")]));
        var spare = GitIndex.Parse(Create(2, [Entry("z")]));
        var bytes = spare.Data;
        var entries = spare.Entries;
        var image = Create(2, [Entry("a"), Entry("b")]);
        File.WriteAllBytes(_path, image);
        var next = current.ReadChanged(_path, out var edits, spare);
        Assert.Equal("b", Assert.Single(edits!));
        Assert.False(bytes.Overlaps(next.Data));
        Assert.NotSame(entries, next.Entries);
        Assert.Equal(image.AsSpan(), next.Data);
        Assert.Equal(GitIndex.Parse(image).Entries, next.Entries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RejectsBadShortReadsDespiteSpareCapacity(bool truncate)
    {
        byte[] data = Create(2, [Entry("a")]);
        var current = GitIndex.Parse(data);
        var spare = GitIndex.Parse(Create(2, [Entry("a")],
            extensions: Extension("TREE", new byte[128])));
        byte[] bad = truncate ? data[..16] : data.ToArray();
        if (!truncate) bad[^1] ^= 1;
        File.WriteAllBytes(_path, bad);
        Assert.Throws<InvalidDataException>(() =>
            current.ReadChanged(_path, out _, spare));
        Assert.Equal(data.AsSpan(), current.Data);
        Assert.Equal("a", Assert.Single(current.Entries).Path);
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
            Assert.Equal(data.AsSpan(), current.Data);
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
        ReadDelta(current, old.Data.ToArray(),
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
        ReadDelta(current, old.Data.ToArray());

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
        byte[] corrupt = old.Data.ToArray();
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
            Assert.Equal(after.AsSpan(), current.Data);
        }
    }
}
