namespace FastGit;

// Only cache an answer to the parent location lookup. The reader still
// delivers every file ID, link change and rename before using this set.
// The lifetime of the set is a single continuous journal observation.
internal sealed class OutsideDirectories
{
    internal const int Limit = 8192;
    private HashSet<(UInt128 Id, bool Extended)> recent = [];
    private HashSet<(UInt128 Id, bool Extended)> older = [];

    internal int Count => recent.Count + older.Count;

    internal void Clear()
    {
        recent.Clear();
        older.Clear();
    }

    internal void Remember(JournalFence.ParentId parent)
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

    internal bool Contains(JournalFence.ParentId parent)
    {
        if (parent.DeletedSubtree) return false;
        var key = (parent.Value, parent.Extended);
        if (recent.Contains(key)) return true;
        if (!older.Contains(key)) return false;
        Remember(parent);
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
        }
    }
}
