using System.IO.MemoryMappedFiles;

namespace FastGit;

// Worktrees run in separate processes. Advertise physical IDs in one
// session-local, page-file-backed page per journal. Overwrites, stale
// publishers and racing readers can only cost an opportunity to sample:
// a hint is never a file observation or evidence about an unlink.
internal sealed unsafe class IndexHints : IDisposable
{
    private struct Hint
    {
        internal long Sequence;
        internal UInt128 Directory, File;
    }

    private readonly MemoryMappedFile map;
    private readonly MemoryMappedViewAccessor view;
    // First reserve a slot, then advance the notification counter once
    // its IDs are visible. Concurrent publishers need not finish in order.
    private readonly long* counters;
    private readonly Hint* hints;
    private readonly int capacity = (Environment.SystemPageSize - 16) / sizeof(Hint);
    private readonly long[] sampled;
    private long published, generation;
    private bool pending;

    private IndexHints(MemoryMappedFile map, MemoryMappedViewAccessor view)
    {
        this.map = map;
        this.view = view;
        sampled = new long[capacity];
        byte* address = null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref address);
        counters = (long*)address;
        hints = (Hint*)(address + 16);
    }

    internal static IndexHints? Open(ulong volume, ulong journal)
    {
        MemoryMappedFile? map = null;
        MemoryMappedViewAccessor? view = null;
        try
        {
            string name = $@"Local\FastGit.index-hints.v1.{volume:X16}.{journal:X16}";
            map = MemoryMappedFile.CreateOrOpen(name, Environment.SystemPageSize);
            view = map.CreateViewAccessor(0, Environment.SystemPageSize);
            return new(map, view);
        }
        catch (Exception)
        {
            view?.Dispose();
            map?.Dispose();
            return null;
        }
    }

    internal void Publish(UInt128 directory, UInt128 file)
    {
        Withdraw();
        long number = Interlocked.Increment(ref counters[0]);
        if (number <= 0) return;
        ref var hint = ref hints[number % capacity];
        hint.Directory = directory;
        hint.File = file;
        Volatile.Write(ref hint.Sequence, number);
        published = number;
        Interlocked.Increment(ref counters[1]);
    }

    private void Withdraw()
    {
        if (published > 0)
            Interlocked.CompareExchange(ref hints[published % capacity].Sequence, 0, published);
    }

    internal bool Changed => pending || Volatile.Read(ref counters[1]) != generation;

    internal void Sample(bool refresh, Func<UInt128, UInt128, bool> visit)
    {
        if (refresh) Array.Clear(sampled);
        pending = false;
        generation = Volatile.Read(ref counters[1]);
        long latest = Volatile.Read(ref counters[0]);
        if (latest <= 0) return;
        // A changed page is cheap to revisit. Skip sampled slots even
        // after a budget stop and never wait for an abandoned reservation.
        long first = Math.Max(0, latest - capacity);
        for (long i = latest; i > first; i--)
        {
            int slot = (int)(i % capacity);
            ref var hint = ref hints[slot];
            if (sampled[slot] == i || Volatile.Read(ref hint.Sequence) != i) continue;
            UInt128 directory = hint.Directory, file = hint.File;
            if (directory != 0 && file != 0 && directory != file &&
                Volatile.Read(ref hint.Sequence) == i && !visit(directory, file))
            {
                pending = true;
                break;
            }
            sampled[slot] = i;
        }
    }

    public void Dispose()
    {
        Withdraw();
        view.SafeMemoryMappedViewHandle.ReleasePointer();
        view.Dispose();
        map.Dispose();
    }
}
