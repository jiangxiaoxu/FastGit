using System.IO.MemoryMappedFiles;

namespace FastGit;

// One gate per reader. Only the service can start observation. A progress
// hint invites a fresh probe, never a hit. After the native workers join,
// Git can deliver one final frame without waiting on the service.
internal sealed unsafe class TrackedHandoff : IDisposable
{
    private const int RecordSize = 20, BytesPerEntry = 128;
    private const int Armed = 1, Complete = 2, Consumed = 3, Writing = 4;

    private struct Header
    {
        // The first three words are borrowed by native preload workers.
        internal int State, Progress, Peers;
        internal int Length, Listings;
    }

    // A file has a random service-chosen name. Keep the binding normally
    // provided by the Local section name ahead of the native gate.
    private readonly record struct Binding(Guid Id, long Job, int Owner, int Pid, int Entries);

    private readonly MemoryMappedFile? local;
    private readonly SessionMap? session;
    private readonly MemoryMappedViewAccessor view;
    private readonly EventWaitHandle? staged;
    private readonly Header* header;
    private readonly int capacity, recordLimit;
    private readonly bool supplement;
    internal Guid Id { get; }
    internal nint Gate => (nint)header;
    internal EventWaitHandle? Staged => staged;
    internal bool Ready => Volatile.Read(ref header->State) == Complete;
    internal bool Observing => Volatile.Read(ref header->State) == Armed;
    internal bool Waiting => Volatile.Read(ref header->State) == 0;
    internal bool IsSupplement => supplement;

    private TrackedHandoff(Guid id, int entries, int capacity, MemoryMappedFile? local, SessionMap? session,
        MemoryMappedViewAccessor view, EventWaitHandle? staged, bool supplement)
    {
        Id = id;
        this.capacity = capacity;
        recordLimit = (int)Math.Min(capacity, (long)entries * RecordSize);
        this.local = local;
        this.session = session;
        this.view = view;
        this.staged = staged;
        this.supplement = supplement;
        byte* address = null;
        view.SafeMemoryMappedViewHandle.AcquirePointer(ref address);
        header = (Header*)(address + (session == null ? 0 : sizeof(Binding)));
    }

    // Only a tracked-only helper leaves the owner responsible for
    // optional directory pages. A direct key without case folding or
    // with Win32 spelling cannot come from an eligible local FSCache.
    internal static bool CanShareListings(CacheRequest request) =>
        request.Key[8] == 0 && request.Key[10] == 0 && request.Key[4] == 1 && request.Key[11] == 0;

    internal static bool CanSupplement(CacheRequest request) =>
        request.Kind == CacheKind.Tracked && request.Handoff != default && request.Command is 1 or 3 or 4 or 5;

    private static int Capacity(int entries, bool listings) =>
        (int)Math.Min(CacheProtocol.DataLimit, (long)entries * (listings ? BytesPerEntry : RecordSize));

    private static string OwnerName(Guid id, ForegroundSamples.Tag job) =>
        $"FastGit.preload-v3.{id:N}.{job.Id:X16}.{job.Owner:X8}";

    private static string SupplementSignal(string endpoint, long job) =>
        $"{endpoint}.supplement-v2.{job:X16}";

    internal static TrackedHandoff? Open(CacheRequest request, ForegroundSamples.Tag job) =>
        Open(request.Handoff, job, request.Version.Entries, CanShareListings(request));

    internal static TrackedHandoff? Open(Guid id, ForegroundSamples.Tag job, int entries, bool listings = false)
    {
        if (id == default || job.Id <= 0 || job.Owner <= 0 || entries <= 0) return null;
        string name = OwnerName(id, job);
        // Directory pages stay behind the owner-exit barrier.
        return Local(id, entries, Capacity(entries, listings), name, listings ? null : name + ".staged");
    }

    // All contributors wake the same service wait. Each has a private
    // frame bound to the pipe client, worktree, rebuild and request nonce.
    // Size it by index, since a late join does not know how many entries
    // are still missing. An immediate preview may only use an armed frame.
    internal static TrackedHandoff? Supplement(string endpoint, Guid id, long job, int pid,
        int entries, bool client)
    {
        if (id == default || job <= 0 || pid <= 0 || entries <= 0) return null;
        string signal = SupplementSignal(endpoint, job);
        var transfer = Local(id, entries, Capacity(entries, false), $"{signal}.{pid:X8}.{id:N}", signal,
            supplement: true, client: client);
        if (client && transfer != null && !transfer.Observing)
        {
            transfer.Dispose();
            return null;
        }
        return transfer;
    }

    // An idle-pipe miss may race the server opening the same mapping.
    // Keep one address throughout, including a late successful Arm.
    internal static TrackedHandoff? PrepareSupplement(string endpoint, CacheRequest request, long job, int pid) =>
        Pending(Supplement(endpoint, request.Handoff, job, pid, request.Version.Entries, client: false));

    private static TrackedHandoff? Pending(TrackedHandoff? frame)
    {
        if (frame == null || frame.Waiting || frame.Observing) return frame;
        frame.Dispose();
        return null;
    }

    internal static TrackedHandoff? Offer(string endpoint, CacheRequest request, ForegroundSamples.Tag job,
        int pid, out SessionTransfer transfer, string? localAppData = null) =>
        Session(endpoint, request, job, pid, null, out transfer, localAppData);

    internal static TrackedHandoff? Accept(string endpoint, CacheRequest request, ForegroundSamples.Tag job,
        int pid, SessionTransfer transfer, string? localAppData = null) =>
        Pending(Session(endpoint, request, job, pid, transfer, out _, localAppData));

    private static TrackedHandoff? Session(string endpoint, CacheRequest request, ForegroundSamples.Tag job,
        int pid, SessionTransfer? offered, out SessionTransfer transfer, string? localAppData)
    {
        transfer = default;
        int entries = request.Version.Entries;
        bool supplement = job.Owner != pid;
        if (job.Id <= 0 || job.Owner < 0 || pid <= 0 || entries <= 0 ||
            request.Kind != CacheKind.Tracked || request.Handoff == default ||
            request.Key.Length != CacheProtocol.KeySize || supplement && !CanSupplement(request)) return null;
        bool listings = !supplement && CanShareListings(request);
        int capacity = Capacity(entries, listings);
        SessionMap? map;
        if (offered is { } source)
        {
            if (source.Nonce == default || source.Identity == default) return null;
            map = SessionMap.Open(request.Root, source.Nonce, capacity, source.Identity, localAppData);
        }
        else
        {
            var nonce = Guid.NewGuid();
            map = SessionMap.Create(request.Root, nonce, capacity, out var identity, localAppData);
            if (map != null) transfer = new(nonce, identity);
        }
        if (map == null) return null;
        string? signal = supplement ? SupplementSignal(endpoint, job.Id) :
            listings ? null : OwnerName(request.Handoff, job) + ".staged";
        var binding = new Binding(request.Handoff, job.Id, job.Owner, pid, entries);
        var frame = Attach(request.Handoff, entries, capacity, null, map, signal, supplement, binding, offered != null);
        if (frame == null) transfer = default;
        return frame;
    }

    private static TrackedHandoff? Local(Guid id, int entries, int capacity, string name, string? signal,
        bool supplement = false, bool client = false)
    {
        MemoryMappedFile map;
        try
        {
            name = @"Local\" + name;
            map = client ? MemoryMappedFile.OpenExisting(name, MemoryMappedFileRights.ReadWrite) :
                MemoryMappedFile.CreateOrOpen(name, sizeof(Header) + capacity, MemoryMappedFileAccess.ReadWrite);
        }
        catch (Exception) { return null; }
        return Attach(id, entries, capacity, map, null, signal, supplement);
    }

    private static TrackedHandoff? Attach(Guid id, int entries, int capacity, MemoryMappedFile? local,
        SessionMap? session, string? signal, bool supplement, Binding binding = default, bool client = false)
    {
        MemoryMappedViewAccessor? view = null;
        EventWaitHandle? staged = null;
        try
        {
            view = session?.View ?? local!.CreateViewAccessor(0, sizeof(Header) + capacity, MemoryMappedFileAccess.ReadWrite);
            if (session != null)
            {
                if (client)
                {
                    view.Read(0, out Binding actual);
                    if (actual != binding) throw new InvalidDataException();
                }
                else view.Write(0, ref binding);
            }
            if (signal != null)
            {
                try { staged = new(false, EventResetMode.ManualReset, signal, Service.UserScope); }
                catch (Exception) when (!supplement) { } // Owner exit still delivers the frame.
            }
            return new(id, entries, capacity, local, session, view, staged, supplement);
        }
        catch (Exception)
        {
            staged?.Dispose();
            if (session != null) session.Dispose();
            else
            {
                view?.Dispose();
                local?.Dispose();
            }
            return null;
        }
    }

    internal bool Arm() => Interlocked.CompareExchange(ref header->State, Armed, 0) == 0;

    internal void Notify() => Interlocked.Increment(ref header->Progress);

    internal void SetPeers(bool present) => Volatile.Write(ref header->Peers, present ? 1 : 0);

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
        // Only the locked control page is shared across sessions. A
        // short or failed file write must never expose a partial frame.
        if (session != null)
        {
            if (!session.Write(records, pages))
            {
                Revoke();
                return false;
            }
        }
        else
        {
            var payload = new Span<byte>(header + 1, capacity);
            records.CopyTo(payload);
            pages.CopyTo(payload[records.Length..]);
        }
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
        if (session != null)
        {
            if ((uint)bytes > capacity - length || !supplement && length == 0 && bytes == 0) return null;
            var records = GC.AllocateUninitializedArray<byte>(length);
            var listings = GC.AllocateUninitializedArray<byte>(bytes);
            if (!session.Read(records, listings)) return null;
            pages = listings;
            return records;
        }
        var payload = new ReadOnlySpan<byte>(header + 1, capacity);
        if ((uint)bytes <= capacity - length) pages = payload.Slice(length, bytes);
        return !supplement && length == 0 && pages.IsEmpty ? null : payload[..length].ToArray();
    }

    public void Dispose()
    {
        staged?.Dispose();
        view.SafeMemoryMappedViewHandle.ReleasePointer();
        if (session != null) session.Dispose();
        else
        {
            view.Dispose();
            local!.Dispose();
        }
    }
}
