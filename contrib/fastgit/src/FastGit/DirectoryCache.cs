using System.Text;

namespace FastGit;

// Git owns the layout and interpretation of each directory record.
// Invalidations belong to individual views until Git refreshes that view.
internal sealed class DirectoryCache(int dirtyLimit = CacheProtocol.DirtyLimit)
{
    private const int Capacity = 32;
    private const long ByteLimit = 256L * 1024 * 1024;
    private const long HistoryLimit = 512L * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly Dictionary<string, View> views = new(StringComparer.Ordinal);
    private long clock, history;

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

    // Count transitions during the existing walk, not repeated notifications
    // for a view that already needs refreshing.
    internal int Invalidate(IReadOnlyList<PathChange> paths)
    {
        int dirty = 0;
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
        Bytes = history = 0;
    }
}
