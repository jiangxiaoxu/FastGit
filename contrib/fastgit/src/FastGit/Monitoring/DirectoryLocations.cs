namespace FastGit;

// Only exterior parents can skip a lookup. Previously resolved worktree
// names can identify a deleted directory within one continuous observation.
internal sealed class DirectoryLocations
{
    internal const int Limit = 8192;
    private HashSet<(UInt128 Id, bool Extended)> recent = [];
    private HashSet<(UInt128 Id, bool Extended)> older = [];
    private readonly Dictionary<(UInt128, bool), string> local = [];
    private Dictionary<(UInt128, bool), string>? removed;

    internal int OutsideCount => recent.Count + older.Count;

    internal void RememberLocal(JournalFence.ParentId id, string path)
    {
        if (id.Value == 0 || !RepositoryLayout.OrdinaryPath(path)) return;
        // Eviction only widens the scope of a later deletion.
        if (local.Count == Limit) local.Clear();
        local[id.Key] = path;
    }

    internal string? RemovedName(JournalFence.ParentId id) =>
        removed?.GetValueOrDefault((id.FirstChild, id.Extended));

    internal void EndBatch() => removed?.Clear();

    internal void Clear()
    {
        recent.Clear();
        older.Clear();
        local.Clear();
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
            if (local.Remove(key, out var path) && reason == 0x80000200)
                (removed ??= [])[key] = path;
        }
    }
}
