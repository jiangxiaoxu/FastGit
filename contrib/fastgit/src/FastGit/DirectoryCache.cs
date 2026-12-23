using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace FastGit;

// Git owns the layout and interpretation of each directory record.
// Invalidations belong to individual views until Git refreshes that view.
internal sealed class DirectoryCache(int dirtyLimit = CacheProtocol.DirtyLimit)
{
    private const int Capacity = 32;
    private const long ByteLimit = 256L * 1024 * 1024;
    private const long HistoryLimit = 512L * 1024 * 1024;
    private const uint ListingFormat = 0x31574152; // RAW1 in fastgit-dir.c
    private const int Header = 3 * sizeof(int);
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly Dictionary<string, View> views = new(StringComparer.Ordinal);
    private View? listings;
    private long clock, history, listedAt;

    internal int Count => views.Count;
    internal long Bytes { get; private set; }
    internal bool Contains(string key) => views.ContainsKey(key);

    private sealed class View(byte[] records)
    {
        internal readonly byte[] Data = records;
        internal long Used;
        private HashSet<string> dirty = new(StringComparer.Ordinal);
        private int size, levels;

        internal bool Clean => dirty.Count == 0;

        // Estimate UTF-16 names, string headers and the set's slots and buckets.
        internal long History => 2L * size + 24L * dirty.Count + 20L * dirty.Capacity;

        private void Add(string path, int trim)
        {
            var scope = path.AsSpan();
            for (int i = 0; i < trim; i++)
            {
                int slash = scope.LastIndexOf('/');
                if (slash <= 0) break;
                scope = scope[..slash];
            }
            bool added = scope.Length == path.Length ? dirty.Add(path) :
                dirty.GetAlternateLookup<ReadOnlySpan<char>>().Add(scope);
            if (added) size += Utf8.GetByteCount(scope) + 1;
        }

        internal bool Invalidate(IReadOnlyList<PathChange> events, int limit)
        {
            foreach (var item in events)
            {
                if (item.Path is "" or "." or "/") return false;
                Add(item.Path, levels);
                // Git revisits every ancestor and descendant of a dirty
                // name. Widen to non-root parents only if the frame is full.
                // Double the trim depth to bound rebuilds across batches.
                while (size > limit)
                {
                    var previous = dirty;
                    int before = size, trim = Math.Max(1, levels);
                    dirty = new(StringComparer.Ordinal);
                    size = 0;
                    levels += trim;
                    foreach (string path in previous) Add(path, trim);
                    if (size == before) return false;
                }
            }
            return true;
        }

        internal byte[] Changes()
        {
            if (size == 0) return [];
            byte[] bytes = new byte[size];
            int offset = 0;
            foreach (string path in dirty)
                offset += Utf8.GetBytes(path, bytes.AsSpan(offset)) + 1;
            return bytes;
        }
    }

    internal byte[]? Get(string key, out byte[] dirty)
    {
        dirty = [];
        if (!views.TryGetValue(key, out var view)) return null;
        dirty = view.Changes();
        view.Used = ++clock;
        return view.Data;
    }

    internal byte[]? GetClean(string key)
    {
        if (!views.TryGetValue(key, out var view) || !view.Clean) return null;
        view.Used = ++clock;
        return view.Data;
    }

    // Git can append a snapshot of complete directory pages to an exact
    // query record. Only the framing is shared. The names and types, like
    // the exact walk, are decoded and validated by Git before use.
    internal static bool Split(byte[] data, out byte[] records, out ReadOnlySpan<byte> pages)
    {
        records = data;
        pages = [];
        if (data.Length is 0 or > CacheProtocol.DataLimit) return false;
        if (!Framed(data)) return true;
        if (data.Length < Header) return false;
        int exact = ReadInt32LittleEndian(data.AsSpan(4));
        int raw = ReadInt32LittleEndian(data.AsSpan(8));
        if (exact <= 0 || raw < sizeof(int) || exact != data.Length - Header - raw) return false;
        var view = data.AsSpan(Header, exact);
        var payload = data.AsSpan(Header + exact);
        if (Framed(view) || !ValidListings(payload)) return false;
        records = view.ToArray();
        pages = payload;
        return true;

        static bool Framed(ReadOnlySpan<byte> bytes) =>
            bytes.Length >= sizeof(uint) && ReadUInt32LittleEndian(bytes) == ListingFormat;
    }

    internal static bool ValidListings(ReadOnlySpan<byte> pages)
    {
        if (pages.Length <= sizeof(int) || pages.Length > CacheProtocol.DataLimit - Header) return false;
        int count = ReadInt32LittleEndian(pages);
        return count > 0 && count <= pages.Length - sizeof(int);
    }

    internal byte[]? GetListings(out byte[] dirty)
    {
        dirty = listings?.Changes() ?? [];
        return listings?.Data;
    }

    // One independent snapshot for the worktree. Replacing a query never
    // consumes these invalidations. A late publisher on another query key
    // cannot displace a snapshot observed from a newer ticket.
    internal void PutListings(ReadOnlySpan<byte> pages, IReadOnlyList<PathChange> concurrent, long started)
    {
        if (!ValidListings(pages) || started <= listedAt ||
            Bytes - (listings?.Data.Length ?? 0) + Header + pages.Length > ByteLimit) return;
        // A fresh walk can still skip most leaves through Git's UNTR.
        if (listings is { Clean: true } &&
            ReadInt32LittleEndian(pages) < ReadInt32LittleEndian(listings.Data.AsSpan(Header))) return;
        byte[] data = GC.AllocateUninitializedArray<byte>(Header + pages.Length);
        WriteUInt32LittleEndian(data, ListingFormat);
        WriteInt32LittleEndian(data.AsSpan(4), 0);
        WriteInt32LittleEndian(data.AsSpan(8), pages.Length);
        pages.CopyTo(data.AsSpan(Header));
        var next = new View(data);
        if (!next.Invalidate(concurrent, dirtyLimit)) return;
        RemoveListings();
        listings = next;
        listedAt = started;
        Bytes += data.Length;
        history += next.History;
        Trim();
    }

    private void RemoveListings()
    {
        if (listings == null) return;
        Bytes -= listings.Data.Length;
        history -= listings.History;
        listings = null;
    }

    // Count transitions during the existing walk, not repeated notifications
    // for a view that already needs refreshing.
    internal int Invalidate(IReadOnlyList<PathChange> paths)
    {
        int dirty = 0;
        if (listings != null)
        {
            long before = listings.History;
            bool valid = listings.Invalidate(paths, dirtyLimit);
            history += listings.History - before;
            if (!valid || history > HistoryLimit) RemoveListings();
        }
        foreach (var (key, view) in views)
        {
            long before = view.History;
            bool clean = view.Clean;
            bool valid = view.Invalidate(paths, dirtyLimit);
            history += view.History - before;
            if (!valid) Remove(key);
            else
            {
                if (clean && !view.Clean) dirty++;
                Trim();
            }
        }
        return dirty;
    }

    internal bool Put(string key, byte[] data, IReadOnlyList<PathChange> concurrent)
    {
        if (data.Length is 0 or > CacheProtocol.DataLimit) return false;
        var view = new View(data) { Used = ++clock };
        if (!view.Invalidate(concurrent, dirtyLimit)) return false;
        Remove(key);
        views.Add(key, view);
        Bytes += data.Length;
        history += view.History;
        Trim();
        return true;
    }

    private void Trim()
    {
        // Optional pages share the budget but must not evict exact views.
        if (Bytes > ByteLimit || history > HistoryLimit) RemoveListings();
        while (views.Count > Capacity || Bytes > ByteLimit || history > HistoryLimit)
            Remove(views.MinBy(pair => pair.Value.Used).Key);
    }

    private void Remove(string key)
    {
        if (!views.Remove(key, out var view)) return;
        Bytes -= view.Data.Length;
        history -= view.History;
    }

    internal void Clear()
    {
        views.Clear();
        listings = null;
        Bytes = history = 0;
        // A tracked ticket can survive a rules or alias invalidation.
        // Its older directory pages cannot cross that boundary.
        listedAt = System.Diagnostics.Stopwatch.GetTimestamp();
    }
}
