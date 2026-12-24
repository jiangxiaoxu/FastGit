using System.IO.MemoryMappedFiles;

namespace FastGit;

// A one-shot transfer from Git to the service. Either side can arrive
// first for the trigger. Later readers may only open an existing, armed
// mapping. The observation ticket always stays in the service.
internal sealed unsafe class TrackedHandoff : IDisposable
{
    private const int RecordSize = 20, BytesPerEntry = 128;
    private const int Armed = 1, Complete = 2, Consumed = 3, Writing = 4;

    private struct Header
    {
        internal int State, Length, Listings;
    }

    private readonly MemoryMappedFile map;
    private readonly MemoryMappedViewAccessor view;
    private readonly EventWaitHandle? staged;
    private readonly Header* header;
    private readonly int capacity, recordLimit;
    private readonly bool supplement;
    internal Guid Id { get; }
    internal nint Gate => (nint)header;
    internal EventWaitHandle? Staged => staged;
    internal bool Ready => Volatile.Read(ref header->State) == Complete;
    internal bool IsSupplement => supplement;

    private TrackedHandoff(Guid id, int entries, int capacity, MemoryMappedFile map,
        MemoryMappedViewAccessor view, EventWaitHandle? staged, bool supplement)
    {
        Id = id;
        this.capacity = capacity;
        recordLimit = (int)Math.Min(capacity, (long)entries * RecordSize);
        this.map = map;
        this.view = view;
        this.staged = staged;
        this.supplement = supplement;
        byte* address = null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref address);
        header = (Header*)address;
    }

    // Only a tracked-only helper leaves the owner responsible for
    // optional directory pages. A direct key without case folding or
    // with Win32 spelling cannot come from an eligible local FSCache.
    internal static bool CanShareListings(CacheRequest request) =>
        request.Key[8] == 0 && request.Key[10] == 0 && request.Key[4] == 1 && request.Key[11] == 0;

    internal static bool CanSupplement(CacheRequest request) =>
        request.Kind == CacheKind.Tracked && request.Handoff != default && request.Command is 1 or 3 or 4 or 5;

    internal static TrackedHandoff? Open(CacheRequest request, ForegroundSamples.Tag job) =>
        Open(request.Handoff, job, request.Version.Entries, CanShareListings(request));

    internal static TrackedHandoff? Open(Guid id, ForegroundSamples.Tag job, int entries, bool listings = false)
    {
        if (id == default || job.Id <= 0 || job.Owner <= 0 || entries <= 0) return null;
        int capacity = (int)Math.Min(CacheProtocol.DataLimit, (long)entries * (listings ? BytesPerEntry : RecordSize));
        string name = $@"Local\FastGit.preload-v2.{id:N}.{job.Id:X16}.{job.Owner:X8}";
        // Directory pages stay behind the owner-exit barrier.
        return Open(id, entries, capacity, name, listings ? null : name + ".staged");
    }

    // All contributors wake the same service wait. Each has a private
    // frame bound to the pipe client, worktree, rebuild and request nonce.
    // Never create the frame on the client, even on a late pipe reply.
    internal static TrackedHandoff? Supplement(string endpoint, Guid id, long job, int pid,
        int missing, bool client)
    {
        if (id == default || job <= 0 || pid <= 0 || missing <= 0) return null;
        int capacity = (int)Math.Min(CacheProtocol.DataLimit, (long)missing * RecordSize);
        string signal = $@"Local\{endpoint}.supplement.{job:X16}";
        var transfer = Open(id, missing, capacity, $"{signal}.{pid:X8}.{id:N}", signal,
            supplement: true, client: client);
        if (client && transfer != null && Volatile.Read(ref transfer.header->State) != Armed)
        {
            transfer.Dispose();
            return null;
        }
        return transfer;
    }

    private static TrackedHandoff? Open(Guid id, int entries, int capacity, string name, string? signal,
        bool supplement = false, bool client = false)
    {
        MemoryMappedFile? map = null;
        MemoryMappedViewAccessor? view = null;
        EventWaitHandle? staged = null;
        try
        {
            int size = sizeof(Header) + capacity;
            const MemoryMappedFileAccess access = MemoryMappedFileAccess.ReadWrite;
            map = client ? MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.ReadWrite) :
                supplement ? MemoryMappedFile.CreateNew(name, size, access) :
                MemoryMappedFile.CreateOrOpen(name, size, access);
            view = map.CreateViewAccessor(0, size, access);
            if (signal != null)
            {
                try { staged = new(false, EventResetMode.ManualReset, signal); }
                catch (Exception) when (!supplement) { } // Owner exit still delivers the frame.
            }
            return new(id, entries, capacity, map, view, staged, supplement);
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

    internal void Revoke() => Interlocked.Exchange(ref header->State, Consumed);

    private bool Valid(int bytes) => (uint)bytes <= recordLimit && bytes % RecordSize == 0;

    // Native workers have joined. Publish a complete frame in one store,
    // without waiting on a pipe, journal drain or reverse-map construction.
    internal bool Stage(ReadOnlySpan<byte> records, ReadOnlySpan<byte> pages = default)
    {
        if (!Valid(records.Length) || Volatile.Read(ref header->State) != Armed ||
            supplement && !pages.IsEmpty) return false;
        // Match the native encoder's budget after compacting clean stats.
        // Never give up a valid tracked publication to fit optional pages.
        if (pages.Length > capacity - records.Length || !DirectoryCache.ValidListings(pages)) pages = [];
        // A contributor can release its slot even if no check matched.
        if (!supplement && records.IsEmpty && pages.IsEmpty) return false;
        if (Interlocked.CompareExchange(ref header->State, Writing, Armed) != Armed) return false;
        var payload = new Span<byte>(header + 1, capacity);
        records.CopyTo(payload);
        pages.CopyTo(payload[records.Length..]);
        header->Length = records.Length;
        header->Listings = pages.Length;
        if (Interlocked.CompareExchange(ref header->State, Complete, Writing) != Writing) return false;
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
        if (!Valid(length) || supplement && bytes != 0) return null;
        var payload = new ReadOnlySpan<byte>(header + 1, capacity);
        if ((uint)bytes <= capacity - length) pages = payload.Slice(length, bytes);
        return !supplement && length == 0 && pages.IsEmpty ? null : payload[..length].ToArray();
    }

    public void Dispose()
    {
        staged?.Dispose();
        view.SafeMemoryMappedViewHandle.ReleasePointer();
        view.Dispose();
        map.Dispose();
    }
}
