namespace FastGit;

// Only exterior parents can skip a lookup. Previously resolved worktree
// names can identify a deleted directory within one continuous observation.
internal sealed class DirectoryLocations
{
    internal const int Limit = 8192;
    private const int LocalGenerationBytes = 8 * 1024 * 1024;
    private HashSet<(UInt128 Id, bool Extended)> recent = [];
    private HashSet<(UInt128 Id, bool Extended)> older = [];
    private Dictionary<(UInt128, bool), string> local = [], previousLocal = [];
    private int localBytes;
    private Dictionary<(UInt128, bool), string>? removed;

    internal int OutsideCount => recent.Count + older.Count;

    // UTF-16 name plus an estimate for the string header, ID and map slot.
    private static int LocalSize(string path) => 80 + path.Length * sizeof(char);

    internal void RememberLocal(JournalFence.ParentId id, string path)
    {
        if (id.Value == 0 || !RepositoryLayout.OrdinaryPath(path)) return;
        // Losing a top-level name can invalidate every directory view on
        // deletion. Refresh a known ID and age out only the oldest names.
        ForgetLocal(id.Key);
        int size = LocalSize(path);
        if (localBytes > LocalGenerationBytes - size)
        {
            previousLocal.Clear();
            (previousLocal, local) = (local, previousLocal);
            localBytes = 0;
        }
        local.Add(id.Key, path);
        localBytes += size;
    }

    private string? ForgetLocal((UInt128, bool) key)
    {
        if (local.Remove(key, out var path)) localBytes -= LocalSize(path);
        else previousLocal.Remove(key, out path);
        return path;
    }

    internal string? RemovedName(JournalFence.ParentId id) =>
        removed?.GetValueOrDefault((id.FirstChild, id.Extended));

    // A hint to spend a lookup, never evidence of a current location.
    internal bool WasLocal(JournalFence.ParentId id) =>
        local.ContainsKey(id.Key) || previousLocal.ContainsKey(id.Key);

    internal void EndBatch() => removed?.Clear();

    internal void Clear()
    {
        recent.Clear();
        older.Clear();
        local.Clear();
        previousLocal.Clear();
        localBytes = 0;
        EndBatch();
    }

    internal void RememberOutside(JournalFence.ParentId parent)
    {
        if (parent.Value == 0 || parent.DeletedSubtree) return;
        var key = (parent.Value, parent.Extended);
        if (recent.Count == Limit / 2)
        {
            older.Clear();
            (older, recent) = (recent, older);
        }
        older.Remove(key);
        recent.Add(key);
    }

    internal bool IsOutside(JournalFence.ParentId parent)
    {
        if (parent.DeletedSubtree) return false;
        var key = (parent.Value, parent.Extended);
        if (recent.Contains(key)) return true;
        if (!older.Contains(key)) return false;
        RememberOutside(parent);
        return true;
    }

    // A move can bring a whole subtree into the worktree. Invalidate
    // before resolving *any* parent, including earlier writes in this
    // batch. An individual ID must also be forgotten on reuse.
    internal void Observe(JournalFence.ParentId child, uint reason)
    {
        const uint create = 0x100, delete = 0x200, security = 0x800,
            rename = 0x3000, link = 0x10000, reparse = 0x100000;
        if ((reason & (rename | reparse | link | security)) != 0)
            Clear();
        else if ((reason & (create | delete)) != 0)
        {
            var key = (child.Value, child.Extended);
            recent.Remove(key);
            older.Remove(key);
            removed?.Remove(key);
            if (ForgetLocal(key) is { } path && reason == 0x80000200)
                (removed ??= [])[key] = path;
        }
    }
}
