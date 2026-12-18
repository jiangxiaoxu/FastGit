using System.Text;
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

    [Theory]
    [InlineData(20)]
    [InlineData(32)]
    public void ReportsEveryRawStatAndObjectIdByteWithoutCloningEntries(int hashLength)
    {
        // The mode at bytes 24-27 is decoded and checked separately.
        int[] offsets = Enumerable.Range(0, 40 + hashLength).Where(i => i is < 24 or >= 28).ToArray();
        var names = offsets.Select(i => $"file-{i:D2}").ToArray();
        var entries = names.Select(n => Entry(n, hashLength: hashLength)).ToArray();
        var old = GitIndex.Parse(Create(2, entries, hashLength, skipHash: true), hashLength);
        for (int i = 0; i < entries.Length; i++)
            entries[i][offsets[i]] ^= 1;

        var after = Create(2, entries, hashLength, skipHash: true);
        var current = ReadDelta(old, after, names);
        Assert.Same(old.Entries, current.Entries);
        Assert.Equal((byte)(hashLength ^ 1), current.ObjectId(current.Entries[^1])[^1]);
        Assert.Same(current.Entries, ReadDelta(current, after).Entries);
    }

    [Theory]
    [InlineData(20, false)]
    [InlineData(32, false)]
    [InlineData(32, true)]
    public void RotatesBothBuffersAcrossModeStatAndExtensionWrites(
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

        WriteUInt32BigEndian(file.AsSpan(24), 0x81ed);
        byte[] secondImage = Image(large + 10);
        File.WriteAllBytes(_path, secondImage);
        var second = first.ReadChanged(_path, out var edits);
        Assert.Equal("a", Assert.Single(edits!));
        var secondBytes = second.Data;
        var secondEntries = second.Entries;
        Assert.NotSame(firstEntries, secondEntries);

        // Only the extension grows. Keep the independent entry array
        // available for the next write.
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
        Assert.Equal(GitIndex.Parse(shortest, hashLength).Entries, fourth.Entries);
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
        WriteUInt32BigEndian(file.AsSpan(24), 0x81ed);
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
    public void ReadsOnlyTheBorrowedHandleAndLeavesItOpen()
    {
        var a = Entry("a");
        File.WriteAllBytes(_path, Create(2, [a], skipHash: true));
        string moved = _path + ".old";
        try
        {
            using var file = File.Open(_path, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete);
            File.Move(_path, moved);
            File.WriteAllBytes(_path, Create(2, [Entry("b")], skipHash: true));
            file.Position = 12;
            var current = GitIndex.Read(file, 20, null, null, out var changed);
            Assert.Null(changed);
            Assert.Equal("a", Assert.Single(current.Entries).Path);
            Assert.Equal("b", Assert.Single(GitIndex.Read(_path).Entries).Path);

            a[40] ^= 1;
            var previous = GitIndex.Parse(Create(2, [a]));
            var again = GitIndex.Read(file, 20, previous, null, out changed);
            Assert.Equal("a", Assert.Single(changed!));
            Assert.Equal(current.Data, again.Data);
            Assert.Equal(file.Length, file.Position);
            Assert.Throws<InvalidDataException>(() =>
                GitIndex.Read(file, 32, previous, null, out _));
        }
        finally { File.Delete(moved); }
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
    public void KeepsLargeDeltasForInPlaceEditsInsertionsAndRemovals()
    {
        var names = Enumerable.Range(0, 8193).Select(i => $"dir/{i:D5}").ToArray();
        var entries = names.Select(n => Entry(n)).ToArray();
        var old = GitIndex.Parse(Create(2, entries));
        foreach (var entry in entries) entry[0] ^= 1;
        var after = Create(2, entries);
        var current = ReadDelta(old, after, names);
        Assert.Same(old.Entries, current.Entries);
        var empty = ReadDelta(current, Create(2, []), names);
        ReadDelta(empty, after, names);
    }

    [Theory]
    [InlineData(20)]
    [InlineData(32)]
    public void DirectoryChangesDistinguishStatUpdatesFromRuleAndGitlinkObjectChanges(int hashLength)
    {
        byte[][] entries = [
            Entry(".gitmodules", hashLength: hashLength),
            Entry("dir/.GITATTRIBUTES", hashLength: hashLength),
            Entry("dir/.gitignore", hashLength: hashLength),
            Entry("link", hashLength: hashLength, mode: 0xe000),
            Entry("plain", hashLength: hashLength)
        ];
        byte[] Image() => Create(2, entries, hashLength, skipHash: true);
        var old = GitIndex.Parse(Image(), hashLength);
        foreach (var entry in entries) entry[8] ^= 1;
        File.WriteAllBytes(_path, Image());
        var stat = old.ReadChanged(_path, out var changed);
        Assert.Equal(entries.Length, changed.Count);
        Assert.Empty(old.DirectoryChanges(stat, changed)!);

        foreach (var entry in entries) entry[40 + hashLength - 1] ^= 1;
        File.WriteAllBytes(_path, Image());
        var updated = stat.ReadChanged(_path, out changed);
        Assert.Same(stat.Entries, updated.Entries);
        Assert.Equal(new[] { ".gitmodules", "dir/.GITATTRIBUTES", "dir/.gitignore", "link" },
            stat.DirectoryChanges(updated, changed)!.Select(e => e.Path).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void DirectoryChangesPreserveRenameSpellingAndGroupAllConflictStages()
    {
        var old = GitIndex.Parse(Create(2, [
            Entry("B"), Entry("conflict", stage: 1), Entry("conflict", stage: 3),
            Entry("gone", stage: 1), Entry("gone", stage: 2), Entry("\U00010000")
        ]));
        var next = GitIndex.Parse(Create(2, [
            Entry("b"), Entry("conflict", stage: 2), Entry("conflict", stage: 3),
            Entry("\ue000", stage: 1), Entry("\ue000", stage: 3), Entry("\U00010000")
        ]));
        var dirty = old.DirectoryChanges(next, ["\ue000", "gone", "conflict", "b", "B"]);
        Assert.Equal(new[]
        {
            new PathChange("B", ChangeKind.Removed), new PathChange("b", ChangeKind.Added),
            new PathChange("conflict", ChangeKind.Modified), new PathChange("gone", ChangeKind.Removed),
            new PathChange("\ue000", ChangeKind.Added)
        }, dirty!.OrderBy(e => e.Path, StringComparer.Ordinal));
    }

    [Fact]
    public void DirectoryChangesRejectUnrelatedOrIncompleteDeltas()
    {
        var old = GitIndex.Parse(Create(2, [Entry("a")]));
        Assert.Null(old.DirectoryChanges(old, ["missing"]));
        Assert.Null(old.DirectoryChanges(GitIndex.Parse(Create(2, [])), []));
        Assert.Null(old.DirectoryChanges(GitIndex.Parse(Create(2, [], 32), 32), ["a"]));
    }

    [Fact]
    public void KeepsAllStructuralChangesPastTheFormerPathLimitAndSkipsStatRefreshes()
    {
        const int limit = 128 * 1024;
        static byte[] Image(bool updated)
        {
            // Repeat one fixed-width entry to keep the boundary test cheap.
            int count = updated ? limit + 1 : limit;
            byte[] entry = Entry("a00000000");
            int name = entry.AsSpan().IndexOf("a00000000"u8);
            byte[] data = Create(2, [], skipHash: true);
            Array.Resize(ref data, data.Length + count * entry.Length);
            WriteUInt32BigEndian(data.AsSpan(8), (uint)count);
            for (int i = 0; i < count; i++)
            {
                var row = data.AsSpan(12 + i * entry.Length, entry.Length);
                entry.CopyTo(row);
                if (!i.TryFormat(row.Slice(name + 1, 8), out _, "D8"))
                    throw new InvalidOperationException();
                if (!updated) continue;
                row[8] ^= 1;
                if (i >= limit - 1) row[name] = (byte)'b';
            }
            return data;
        }

        var old = GitIndex.Parse(Image(false));
        File.WriteAllBytes(_path, Image(true));
        var next = old.ReadChanged(_path, out var changed);
        Assert.Equal(limit + 2, changed.Count);
        string removed = $"a{limit - 1:D8}";
        Assert.Equal(new[]
        {
            new PathChange(removed, ChangeKind.Removed),
            new PathChange($"b{limit - 1:D8}", ChangeKind.Added),
            new PathChange($"b{limit:D8}", ChangeKind.Added)
        }, old.DirectoryChanges(next, changed)!.OrderBy(e => e.Path, StringComparer.Ordinal));

        var empty = GitIndex.Parse(Create(2, []));
        var all = old.Entries.Select(e => e.Path).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(limit, empty.DirectoryChanges(old, all)!.Count);
        changed.Remove(removed);
        var added = empty.DirectoryChanges(next, changed);
        Assert.NotNull(added);
        Assert.Equal(limit + 1, added.Count);
        Assert.DoesNotContain(added, item => item.Kind != ChangeKind.Added);

        var cache = new DirectoryCache();
        Assert.True(cache.Put("all", [1], []));
        cache.Invalidate(added);
        Assert.Equal(new byte[] { 1 }, cache.Get("all", out var dirty));
        var paths = Encoding.UTF8.GetString(dirty).Split('\0');
        Assert.Equal(added.Count + 1, paths.Length);
        Assert.Empty(paths[^1]);
        Assert.True(changed.SetEquals(paths.SkipLast(1)));

        changed.Remove(next.Entries[^1].Path);
        Assert.Null(empty.DirectoryChanges(next, changed));
    }
}
