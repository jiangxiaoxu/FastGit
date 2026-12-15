using System.Buffers;
using static System.Buffers.Binary.BinaryPrimitives;

namespace FastGit;

internal sealed unsafe partial class JournalFence
{
    private JournalCache? journalCache;
    private bool emptyPreview;
    internal long JournalPagesPrefetched { get; private set; }
    internal long JournalPagesReused { get; private set; }

    // One non-waiting page per idle turn. Freeze the target on the
    // first notification so a busy volume cannot keep the service awake.
    internal bool WarmJournal()
    {
        if (_cursor is not { } start || scanProbe || RetryLater ||
            journalCache is { CanWarm: false }) return false;
        try
        {
            var cache = journalCache ??= new(start, () => Query(_volume), TimeProvider.System);
            if (!cache.TryWarm(Read))
            {
                // The notification can arrive before its journal record.
                // Only a new notification may trigger one further query.
                if (!emptyPreview && cache.EmptyRange)
                {
                    emptyPreview = true;
                    journalCache = null;
                    cache.Dispose();
                }
                return false;
            }
            JournalPagesPrefetched++;
            return cache.CanWarm;
        }
        catch (OutOfMemoryException) { return false; }

        int Read(ulong journal, long position, Span<byte> buffer) =>
            ReadPage(_volume, journal, position, buffer, out int size) ? size : 0;
    }

    // Only one drain owns the prefix, even on an early return or a gap.
    private JournalCache? TakeJournalCache()
    {
        var cache = journalCache;
        journalCache = null;
        emptyPreview = false;
        return cache;
    }

    private bool ReadDrainPage(JournalCache? preview, Watermark start,
        Watermark end, long position, Span<byte> buffer, out int size)
    {
        if (preview == null || !preview.TryRead(start, end, position, buffer, out size))
            return ReadPage(_volume, start.Journal, position, buffer, out size);
        JournalPagesReused++;
        return true;
    }

    // No parent resolution or observer calls here. Replay through the
    // ordinary parser, including its page budget and deletion histories.
    internal sealed class JournalCache(Watermark start, Func<Watermark?> query,
        TimeProvider clock) : IDisposable
    {
        internal delegate int Reader(ulong journal, long position, Span<byte> buffer);
        private readonly (byte[] Data, int Length, long Position)[] pages =
            new (byte[], int, long)[BasePages];
        private readonly long started = clock.GetTimestamp();
        private readonly long through = query() is { } mark && mark.Covers(start)
            ? mark.Next : -1;
        private long next = start.Next;
        private int count, current;
        private bool stopped;

        internal bool EmptyRange => through == start.Next;

        internal bool CanWarm => !stopped && count < pages.Length && next < through &&
            clock.GetElapsedTime(started) < TimeSpan.FromMilliseconds(2);

        internal bool TryWarm(Reader read)
        {
            if (!CanWarm) return false;
            stopped = true;
            byte[] bytes = ArrayPool<byte>.Shared.Rent(PageSize);
            try
            {
                int size = read(start.Journal, next, bytes.AsSpan(0, PageSize));
                if (size is <= 8 or > PageSize ||
                    !Prepare(bytes.AsSpan(0, size), next, out long end)) return false;
                pages[count++] = (bytes, size, next);
                next = end;
                stopped = false;
                return true;
            }
            finally
            {
                if (stopped) ArrayPool<byte>.Shared.Return(bytes, clearArray: true);
            }
        }

        private static bool Prepare(Span<byte> page, long minimum, out long end)
        {
            end = ReadInt64LittleEndian(page);
            for (var data = page[8..]; !data.IsEmpty;)
            {
                int size = RecordSize(data, minimum, end, out long usn, out bool extended);
                int reason = extended ? 56 : 40;
                if (size == 0 || ReadUInt16LittleEndian(data[6..]) != 0 ||
                    ReadUInt16LittleEndian(data[(reason + 16)..]) != 0) return false;
                // Keep only IDs, USN, reason, source and attributes.
                data.Slice(reason - 8, 8).Clear();
                data.Slice(reason + 8, 4).Clear();
                data[(reason + 16)..size].Clear();
                minimum = usn + 1;
                data = data[size..];
            }
            return true;
        }

        internal bool TryRead(Watermark before, Watermark end, long position,
            Span<byte> buffer, out int size)
        {
            stopped = true;
            size = 0;
            if (current >= count) return false;
            var page = pages[current];
            long after = ReadInt64LittleEndian(page.Data);
            // A new suffix may fit in the old final page. Fetch it live
            // so a short preview cannot inflate the foreground page count.
            if (before != start || !end.Covers(start) || end.Next < through ||
                position != page.Position || after > end.Next ||
                after >= through && after != end.Next || page.Length > buffer.Length)
            {
                Dispose();
                return false;
            }
            page.Data.AsSpan(0, page.Length).CopyTo(buffer);
            size = page.Length;
            ReleasePage();
            return true;
        }

        private void ReleasePage()
        {
            ArrayPool<byte>.Shared.Return(pages[current].Data, clearArray: true);
            pages[current++] = default;
        }

        public void Dispose()
        {
            stopped = true;
            while (current < count) ReleasePage();
        }
    }
}
