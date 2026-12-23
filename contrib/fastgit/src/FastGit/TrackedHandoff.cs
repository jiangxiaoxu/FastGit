using System.IO.MemoryMappedFiles;

namespace FastGit;

// A one-shot transfer from the triggering Git to the service. Either can
// arrive first. The initial zero page never authorizes a stat. Only the
// service arms it, after installing the watch and the actual fill ticket.
internal sealed unsafe class TrackedHandoff : IDisposable
{
    private const int RecordSize = 20, BytesPerEntry = 128;
    private const int Armed = 1, Complete = 2, Consumed = 3;

    private struct Header
    {
        internal int State, Length, Listings;
    }

    private readonly MemoryMappedFile map;
    private readonly MemoryMappedViewAccessor view;
    private readonly EventWaitHandle? staged;
    private readonly Header* header;
    private readonly int capacity, recordLimit;
    internal Guid Id { get; }
    internal nint Gate => (nint)header;
    internal WaitHandle? Staged => staged;

    private TrackedHandoff(Guid id, int entries, int capacity, MemoryMappedFile map,
        MemoryMappedViewAccessor view, EventWaitHandle? staged)
    {
        Id = id;
        this.capacity = capacity;
        recordLimit = (int)Math.Min(capacity, (long)entries * RecordSize);
        this.map = map;
        this.view = view;
        this.staged = staged;
        byte* address = null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref address);
        header = (Header*)address;
    }

    // Only a tracked-only helper leaves the owner responsible for
    // optional directory pages. A direct key without case folding or
    // with Win32 spelling cannot come from an eligible local FSCache.
    internal static bool CanShareListings(CacheRequest request) =>
        request.Key[8] == 0 && request.Key[10] == 0 && request.Key[4] == 1 && request.Key[11] == 0;

    internal static TrackedHandoff? Open(CacheRequest request, ForegroundSamples.Tag job) =>
        Open(request.Handoff, job, request.Version.Entries, CanShareListings(request));

    internal static TrackedHandoff? Open(Guid id, ForegroundSamples.Tag job, int entries, bool listings = false)
    {
        if (id == default || job.Id <= 0 || job.Owner <= 0 || entries <= 0) return null;
        int capacity = (int)Math.Min(CacheProtocol.DataLimit, (long)entries * (listings ? BytesPerEntry : RecordSize));
        string name = $@"Local\FastGit.preload-v2.{id:N}.{job.Id:X16}.{job.Owner:X8}";
        MemoryMappedFile? map = null;
        MemoryMappedViewAccessor? view = null;
        EventWaitHandle? staged = null;
        try
        {
            int size = sizeof(Header) + capacity;
            const MemoryMappedFileAccess access = MemoryMappedFileAccess.ReadWrite;
            map = MemoryMappedFile.CreateOrOpen(name, size, access);
            view = map.CreateViewAccessor(0, size, access);
            // Directory pages remain behind the original owner-exit
            // barrier. Only a stats-only frame can wake an early reader.
            if (!listings)
            {
                try { staged = new(false, EventResetMode.ManualReset, name + ".staged"); }
                catch (Exception) { } // Owner exit still delivers the frame.
            }
            return new(id, entries, capacity, map, view, staged);
        }
        catch (Exception)
        {
            staged?.Dispose();
            view?.Dispose();
            map?.Dispose();
            return null;
        }
    }

    internal bool Arm() => Interlocked.CompareExchange(ref header->State, Armed, 0) == 0;

    private bool Valid(int bytes) => (uint)bytes <= recordLimit && bytes % RecordSize == 0;

    // Native workers have joined. Publish a complete frame in one store,
    // without waiting on a pipe, journal drain or reverse-map construction.
    internal bool Stage(ReadOnlySpan<byte> records, ReadOnlySpan<byte> pages = default)
    {
        if (!Valid(records.Length) || Volatile.Read(ref header->State) != Armed) return false;
        // Match the native encoder's budget after compacting clean stats.
        // Never give up a valid tracked publication to fit optional pages.
        if (pages.Length > capacity - records.Length || !DirectoryCache.ValidListings(pages)) pages = [];
        if (records.IsEmpty && pages.IsEmpty) return false;
        var payload = new Span<byte>(header + 1, capacity);
        records.CopyTo(payload);
        pages.CopyTo(payload[records.Length..]);
        header->Length = records.Length;
        header->Listings = pages.Length;
        Volatile.Write(ref header->State, Complete);
        staged?.Set();
        return true;
    }

    // Either the notification or owner exit can arrive first. Claim a
    // complete frame once and validate positions on a private copy.
    // DirectoryCache copies any optional pages before the mapping closes.
    internal byte[]? Read(out ReadOnlySpan<byte> pages)
    {
        pages = [];
        if (Interlocked.CompareExchange(ref header->State, Consumed, Complete) != Complete) return null;
        int length = header->Length, bytes = header->Listings;
        if (!Valid(length)) return null;
        var payload = new ReadOnlySpan<byte>(header + 1, capacity);
        if ((uint)bytes <= capacity - length) pages = payload.Slice(length, bytes);
        return length == 0 && pages.IsEmpty ? null : payload[..length].ToArray();
    }

    public void Dispose()
    {
        staged?.Dispose();
        view.SafeMemoryMappedViewHandle.ReleasePointer();
        view.Dispose();
        map.Dispose();
    }
}
