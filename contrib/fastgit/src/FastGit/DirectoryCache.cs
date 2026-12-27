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
    // Each independent RAW1 stream starts at a complete path. Its changes
    // belong to its own observation, even when another stream has the same
    // path or was published first by a later reader.
    private readonly List<Listing> listings = [];
    private long clock, history, clearedAt, listingBytes, expandedBytes;
    private int batches;

    internal int Count => views.Count;
    internal long Bytes { get; private set; }
    internal bool Contains(string key) => views.ContainsKey(key);
    internal bool HasListings(Guid ticket)
    {
        foreach (var stream in listings)
            if (stream.Ticket == ticket) return true;
        return false;
    }

    private sealed class View(byte[] records)
    {
        internal readonly byte[] Data = records;
        internal long Used;
        private HashSet<string> dirty = new(StringComparer.Ordinal);
        private int size, levels;

        internal bool Clean => dirty.Count == 0;
        internal int DirtyBytes => size;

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
            WriteChanges(bytes);
            return bytes;
        }

        internal void WriteChanges(Span<byte> bytes)
        {
            int offset = 0;
            foreach (string path in dirty)
            {
                offset += Utf8.GetBytes(path, bytes[offset..]);
                bytes[offset++] = 0;
            }
        }
    }

    // Every batch from a ticket covers exactly the same interval. Keep
    // that ticket's history once and evict the payloads individually.
    private sealed class Listing(Guid ticket, long started)
    {
        internal readonly Guid Ticket = ticket;
        internal readonly long Started = started;
        internal readonly View Window = new([]);
        internal readonly List<(byte[] Data, long Expanded)> Parts = [];
        internal int Bytes, Count;
        internal int WireBytes => Bytes - (Parts.Count - 1) * (Header + sizeof(int));

        internal int Write(Span<byte> bytes, bool inline)
        {
            int dirty = inline ? Window.DirtyBytes : 0;
            WriteUInt32LittleEndian(bytes, ListingFormat);
            WriteInt32LittleEndian(bytes[4..], dirty);
            WriteInt32LittleEndian(bytes[8..], WireBytes - Header);
            WriteInt32LittleEndian(bytes[Header..], Count);
            var cursor = bytes[(Header + sizeof(int))..];
            foreach (var part in Parts)
            {
                // The first path in each batch has a zero prefix.
                var paths = part.Data.AsSpan(Header + sizeof(int));
                paths.CopyTo(cursor);
                cursor = cursor[paths.Length..];
            }
            if (inline) Window.WriteChanges(cursor);
            return WireBytes + dirty;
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
        dirty = [];
        if (listings.Count == 0) return null;
        // Return whole streams only. The middle RAW1 word is the length
        // of the following invalidations in a listing-only reply. Keep
        // it zero for a single stream using the ordinary Extra field.
        int bytes = 0, changes = 0, first = listings.Count;
        while (first > 0)
        {
            var frame = listings[first - 1];
            int size = frame.Window.DirtyBytes;
            if (bytes != 0 && (size > dirtyLimit - changes ||
                frame.WireBytes + size > CacheProtocol.DataLimit - bytes - changes)) break;
            bytes += frame.WireBytes;
            changes += size;
            first--;
        }
        bool multiple = first + 1 < listings.Count;
        if (!multiple)
        {
            var last = listings[first];
            dirty = last.Window.Changes();
            if (last.Parts.Count == 1) return last.Parts[0].Data;
        }
        byte[] result = GC.AllocateUninitializedArray<byte>(bytes + (multiple ? changes : 0));
        var cursor = result.AsSpan();
        for (int i = first; i < listings.Count; i++)
            cursor = cursor[listings[i].Write(cursor, multiple)..];
        return result;
    }

    // Measure front-coded paths without keeping a second set of keys
    // or interpreting Git's directory decisions. Never accept a prefix
    // of a broken batch.
    // Git checks paths, names, types and eligibility again on every loan.
    private static long Measure(ReadOnlySpan<byte> pages)
    {
        Span<byte> previous = stackalloc byte[4096];
        int count = ReadInt32LittleEndian(pages), path = 0;
        pages = pages[4..];
        long expanded = 0;
        for (int i = 0; i < count; i++)
        {
            if (pages.Length < 4) return 0;
            int shared = ReadUInt16LittleEndian(pages);
            pages = pages[2..];
            int suffix = pages.IndexOf((byte)0);
            if (shared > path || suffix < 0 || shared + suffix is < 2 or >= 4096) return 0;
            pages[..suffix].CopyTo(previous[shared..]);
            path = shared + suffix;
            if (previous[path - 1] != '/') return 0;
            expanded += 40 + path + 1; // sizeof(struct directory_page) plus its key
            if (expanded > ByteLimit) return 0;
            pages = pages[(suffix + 1)..];
            while (!pages.IsEmpty && pages[0] != 0)
            {
                if (pages[0] is not (1 or 2 or 3)) return 0; // DT_DIR, DT_REG, DT_LNK
                int name = pages[1..].IndexOf((byte)0);
                if (name is <= 0 or > 780 || pages.Slice(1, name).IndexOfAny((byte)'/', (byte)'\\', (byte)':') >= 0 ||
                    System.Text.Ascii.EqualsIgnoreCase(pages.Slice(1, name), ".gitignore"u8)) return 0;
                pages = pages[(name + 2)..];
            }
            if (pages.IsEmpty) return 0;
            pages = pages[1..];
        }
        return pages.IsEmpty ? expanded : 0;
    }

    internal bool PutListings(ReadOnlySpan<byte> pages, IReadOnlyList<PathChange> concurrent, long started,
        Guid ticket = default)
    {
        if (started <= clearedAt || !ValidListings(pages)) return false;
        long expanded = Measure(pages);
        if (expanded == 0) return false;
        // A complete walk can include the pages it borrowed. Replace only
        // that baseline. A checkpoint contributes solely new enumerations.
        Listing? target = null;
        Listing? replace = null;
        int duplicate = 0;
        foreach (var stream in listings)
        {
            if (stream.Ticket == ticket)
            {
                if (ticket == default)
                {
                    if (started <= stream.Started || stream.Window.Clean &&
                        ReadInt32LittleEndian(pages) < stream.Count) return false;
                    replace = stream;
                    break;
                }
                if (stream.Started != started) return false;
                target = stream;
            }
            if (ticket == default) continue;
            for (int i = 0; i < stream.Parts.Count; i++)
                if (pages.SequenceEqual(stream.Parts[i].Data.AsSpan(Header)))
                {
                    if (stream.Window.Clean || stream.Started >= started) return false;
                    replace = stream;
                    duplicate = i;
                    break;
                }
        }
        if (Bytes - listingBytes + Header + pages.Length > ByteLimit) return false;
        if (target == null)
        {
            target = new(ticket, started);
            if (!target.Window.Invalidate(concurrent, dirtyLimit)) return false;
            int position = listings.Count;
            while (position > 0 && listings[position - 1].Started > started) position--;
            listings.Insert(position, target);
            history += target.Window.History;
        }
        // From its first successful batch on, every later drain updates
        // this stream through Invalidate, even between two publications.
        if (replace != null) RemovePart(replace, duplicate);
        byte[] data = GC.AllocateUninitializedArray<byte>(Header + pages.Length);
        WriteUInt32LittleEndian(data, ListingFormat);
        WriteInt32LittleEndian(data.AsSpan(4), 0);
        WriteInt32LittleEndian(data.AsSpan(8), pages.Length);
        pages.CopyTo(data.AsSpan(Header));
        target.Parts.Add((data, expanded));
        target.Bytes += data.Length;
        target.Count += ReadInt32LittleEndian(pages);
        batches++;
        Bytes += data.Length;
        listingBytes += data.Length;
        expandedBytes += expanded;
        Trim();
        return target.Parts.Count != 0;
    }

    private void RemovePart(Listing stream, int position)
    {
        var frame = stream.Parts[position];
        stream.Parts.RemoveAt(position);
        stream.Bytes -= frame.Data.Length;
        stream.Count -= ReadInt32LittleEndian(frame.Data.AsSpan(Header));
        batches--;
        Bytes -= frame.Data.Length;
        listingBytes -= frame.Data.Length;
        expandedBytes -= frame.Expanded;
        if (stream.Parts.Count != 0) return;
        history -= stream.Window.History;
        listings.Remove(stream);
    }

    // Count transitions during the existing walk, not repeated notifications
    // for a view that already needs refreshing.
    internal int Invalidate(IReadOnlyList<PathChange> paths)
    {
        int dirty = 0;
        for (int i = listings.Count - 1; i >= 0; i--)
        {
            var stream = listings[i];
            long before = stream.Window.History;
            bool valid = stream.Window.Invalidate(paths, dirtyLimit);
            history += stream.Window.History - before;
            if (!valid || history > HistoryLimit)
                while (stream.Parts.Count != 0) RemovePart(stream, stream.Parts.Count - 1);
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
        while (listings.Count > 0 && (listingBytes > CacheProtocol.DataLimit || expandedBytes > ByteLimit ||
            Bytes > ByteLimit || history > HistoryLimit || batches > 512))
            RemovePart(listings[0], 0);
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
        listings.Clear();
        batches = 0;
        Bytes = history = listingBytes = expandedBytes = 0;
        // A tracked ticket can survive a rules or alias invalidation.
        // Its older directory pages cannot cross that boundary.
        clearedAt = System.Diagnostics.Stopwatch.GetTimestamp();
    }
}
