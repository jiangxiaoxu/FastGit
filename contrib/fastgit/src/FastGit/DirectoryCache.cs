using System.Text;

namespace FastGit;

// Git owns the layout and interpretation of each directory record.
// Invalidations belong to individual views until Git refreshes that view.
internal sealed class DirectoryCache
{
    private const int Capacity = 32;
    private const long ByteLimit = 256L * 1024 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly Dictionary<string, View> views = new(StringComparer.Ordinal);
    private long clock;

    internal int Count => views.Count;
    internal long Bytes { get; private set; }

    private sealed class View(byte[] records)
    {
        internal readonly byte[] Data = records;
        internal long Used;
        private readonly HashSet<string> dirty = new(StringComparer.Ordinal);
        private int size;

        internal bool Invalidate(IReadOnlyList<PathChange> events)
        {
            foreach (var item in events)
            {
                if (item.Path is "" or "." or "/") return false;
                if (!dirty.Add(item.Path)) continue;
                size += Utf8.GetByteCount(item.Path) + 1;
                if (dirty.Count > Repository.PendingPathLimit || size > CacheProtocol.DirtyLimit)
                    return false;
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

    internal void Invalidate(IReadOnlyList<PathChange> paths)
    {
        foreach (var (key, view) in views)
            if (!view.Invalidate(paths)) Remove(key);
    }

    internal bool Put(string key, byte[] data, IReadOnlyList<PathChange> concurrent)
    {
        if (data.Length is 0 or > CacheProtocol.DataLimit) return false;
        var view = new View(data) { Used = ++clock };
        if (!view.Invalidate(concurrent)) return false;
        Remove(key);
        while (views.Count == Capacity || Bytes + data.Length > ByteLimit)
            Remove(views.MinBy(pair => pair.Value.Used).Key);
        views.Add(key, view);
        Bytes += data.Length;
        return true;
    }

    private void Remove(string key)
    {
        if (views.Remove(key, out var view)) Bytes -= view.Data.Length;
    }

    internal void Clear()
    {
        views.Clear();
        Bytes = 0;
    }
}
