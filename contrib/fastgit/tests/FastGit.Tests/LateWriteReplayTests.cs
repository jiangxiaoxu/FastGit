using static System.Buffers.Binary.BinaryPrimitives;
using static FastGit.IndexFixture;
using static FastGit.JournalFence;

namespace FastGit;

public sealed partial class JournalFenceTests
{
    // Synthetic V3 events, no watch names for "a". The bare CLOSE must
    // revoke the old ID even if a reader supplied it under a different
    // name. The data write is revoked by the page reader itself.
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ReplayLateWritesAcrossPendingFill(bool split, bool missingIdentity)
    {
        (UInt128 Id, uint Reason, string? Name)[] events =
        [
            (3, 0x80000000, "a/x"),
            (4, 0x80000002, missingIdentity ? null : "a/y")
        ];
        var index = GitIndex.Parse(Create(2, [Entry("a/x"), Entry("a/y"), Entry("keep"), Entry("old")]));
        var cache = new TrackedCache(index);
        UInt128[] ids = [30, 4, 5, 3];
        byte[] data = new byte[20 * ids.Length];
        for (int i = 0; i < ids.Length; i++)
        {
            WriteInt32LittleEndian(data.AsSpan(i * 20), i);
            WriteUInt128LittleEndian(data.AsSpan(i * 20 + 4), ids[i]);
        }
        Assert.True(cache.Apply(data, []));
        var fills = new CacheFills();
        var ticket = fills.Begin(1, CacheKind.Tracked, "stat", false);
        var batch = new ImportedDirectories();
        long cursor = 100;
        var observed = new List<UInt128>();
        void Observe(UInt128 id)
        {
            observed.Add(id);
            cache.Invalidate(id);
            fills.Observe(id);
        }

        foreach (var rows in events.Chunk(split ? 1 : 2))
        {
            var page = Page(cursor, cursor + rows.Length,
                rows.Select(_ => ((ushort)3, (UInt128)1)).ToArray());
            for (int i = 0; i < rows.Length; i++)
            {
                var record = page.AsSpan(8 + i * 80);
                WriteUInt128LittleEndian(record[8..], rows[i].Id);
                WriteUInt32LittleEndian(record[56..], rows[i].Reason);
                WriteUInt32LittleEndian(record[68..], (uint)FileAttributes.Archive);
            }

            var clock = new TestClock();
            var budget = new ReadBudget(clock);
            budget.Extend();
            clock.Milliseconds = 100;
            var parents = new ParentId[1];
            int count = 0;
            long start = cursor;
            Assert.False(JournalFence.ParsePage(page, ref cursor, parents, ref count,
                ref budget, out var error, observeFile: Observe));
            Assert.Equal(PageError.TimeLimit, error);
            Assert.Equal(start, cursor);
            Assert.Equal(0, count);

            budget = new ReadBudget(clock, largeRead: true);
            Assert.True(JournalFence.ParsePage(page, ref cursor, parents, ref count,
                ref budget, out _, observeFile: Observe));
            Assert.Equal(start + rows.Length, cursor);
            Assert.Equal(1, count);
            // No live volume. Feed the same input to the capture and
            // substitute only the parent and child identity lookups.
            batch.Begin();
            batch.Locate(parents[0], "a");
            foreach (var row in rows)
                batch.Record(parents[0], row.Id, row.Reason, FileAttributes.Archive);
            var result = batch.CheckWrites(["a"], (file, _) =>
                rows.Single(row => row.Id == file.Child).Name, budget);
            if (missingIdentity)
            {
                Assert.Null(result);
                Assert.Equal((UInt128)4, Assert.Single(observed));
                Assert.Equal((byte)0b1101, cache.Bitmap()[0]);
                return;
            }
            List<PathChange> paths = [];
            Assert.NotNull(result).Apply(paths, Observe);
            cache.Invalidate(paths);
            fills.Observe(paths);
        }

        Assert.Equal(102, cursor);
        Assert.Equal(new UInt128[] { 3, 4 }, observed.Order());
        Assert.Equal((byte)0b0100, cache.Bitmap()[0]);
        Assert.NotNull(fills.Take(1, ticket, out var changed, out var delta));
        Assert.Equal(new UInt128[] { 3, 4 }, changed.Order());
        Assert.Equal(new PathChange[] { new("a/x", ChangeKind.Modified), new("a/y", ChangeKind.Modified) }, delta);
        Assert.True(cache.Apply(data, changed, delta));
        Assert.Equal((byte)0b0100, cache.Bitmap()[0]);
    }
}
