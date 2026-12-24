using System.Runtime.CompilerServices;
using Microsoft.Win32.SafeHandles;
using static System.Buffers.Binary.BinaryPrimitives;
using static FastGit.JournalFence;

namespace FastGit;

public sealed partial class JournalFenceTests
{
    // The parser only needs an owner for its captures. No volume lookup:
    // these traces use V3 records and Archive for parentless closes.
    [UnsafeAccessor(UnsafeAccessorKind.Constructor)]
    private static extern JournalFence ReplayFence(SafeFileHandle volume, string root,
        Watermark cursor, RepositoryLayout? layout);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "capture")]
    private static extern ref ImportedDirectories? ReplayCapture(JournalFence reader);
    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "deferred")]
    private static extern ref DeferredDeletes? ReplayClosing(JournalFence reader);

    private static byte[] ReplayPage(long start, ReadOnlySpan<Row> rows)
    {
        var references = new (ushort, UInt128)[rows.Length];
        for (int i = 0; i < rows.Length; i++) references[i] = (3, Id(rows[i].Parent));
        var page = Page(start, start + rows.Length, references);
        for (int i = 0; i < rows.Length; i++)
        {
            var record = page.AsSpan(8 + i * 80);
            WriteUInt128LittleEndian(record[8..], Id(rows[i].Child));
            WriteUInt32LittleEndian(record[56..], rows[i].Reason);
            WriteUInt32LittleEndian(record[60..], rows[i].Source);
            WriteUInt32LittleEndian(record[68..], (uint)rows[i].Attributes);
        }
        return page;
    }

    private static ParentId[] ReadReplay(ReadOnlySpan<Row> rows, long cursor, int width,
        ref ReadBudget budget, Action<UInt128> observe, ImportedDirectories? capture,
        out DeferredDeletes? closing, Action<byte[], long, JournalFence>? afterPage = null)
    {
        using var reader = ReplayFence(new(IntPtr.Zero, false), @"E:\tree", new(1, cursor, cursor), null);
        ReplayCapture(reader) = capture;
        var parents = new ParentBatch(stackalloc ParentId[16]);
        try
        {
            while (!rows.IsEmpty)
            {
                long before = cursor;
                int length = Math.Min(rows.Length, width);
                var page = ReplayPage(before, rows[..length]);
                if (!parents.Append(page, ref cursor, ref budget, out var error, reader, observe))
                    Assert.Fail($"Page starting at {before}: {error}");
                Assert.Equal(before + length, cursor);
                afterPage?.Invoke(page, before, reader);
                rows = rows[length..];
            }
            closing = ReplayClosing(reader);
            return parents.Items.ToArray();
        }
        finally { parents.Dispose(); }
    }

    private static byte[] SeedReplay(params uint[] ids)
    {
        byte[] records = new byte[20 * ids.Length];
        for (int i = 0; i < ids.Length; i++)
        {
            WriteInt32LittleEndian(records.AsSpan(i * 20), i);
            WriteUInt128LittleEndian(records.AsSpan(i * 20 + 4), Id(ids[i]));
        }
        return records;
    }

    // Both an in-flight worker's preview and its eventual publication
    // must honor ID and path invalidations since the original Begin.
    private sealed class ReplayCache
    {
        private readonly TrackedCache cache;
        private readonly CacheFills fills = new();
        private readonly Guid ticket;
        private readonly byte[] records;

        internal ReplayCache(GitIndex index, byte[] records)
        {
            cache = new(index);
            this.records = records;
            Assert.True(cache.Apply(records, []));
            ticket = fills.Begin(1, CacheKind.Tracked, "stat", false);
        }

        internal byte Bits => cache.Bitmap()[0];

        internal void Observe(UInt128 id)
        {
            cache.Invalidate(id);
            fills.Observe(id);
        }

        internal ReplayResult Finish(string decision, List<PathChange> watch, byte byId)
        {
            if (decision != "scoped")
            {
                cache.Invalidate([new("", ChangeKind.Removed)]);
                fills.Clear();
                Assert.Null(fills.Take(1, ticket, out _, out _));
                return new(decision, byId, Bits, Bits);
            }
            cache.Invalidate(watch);
            fills.Observe(watch);
            byte live = Bits;
            Publish(true);
            Assert.Equal(live, Bits);
            Publish(false);
            return new(decision, byId, live, Bits);
        }

        private void Publish(bool progress)
        {
            Assert.NotNull(fills.TakePublication(1, ticket, progress, cache, out var changes));
            Assert.True(cache.Apply(records, changes.Files, changes.Paths,
                progress: progress, rebuilding: true, blocked: changes.Blocked));
        }
    }
}
