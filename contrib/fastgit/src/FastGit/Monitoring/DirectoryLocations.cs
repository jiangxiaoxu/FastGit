namespace FastGit;

// Only exterior parents can skip a lookup. Previously resolved worktree
// names can identify a deleted directory within one continuous observation.
internal sealed class DirectoryLocations
{
    internal const int Limit = 8192;
    private const int LocalGenerationBytes = 8 * 1024 * 1024;
    private HashSet<(UInt128 Id, bool Extended)> recent = [];
    private HashSet<(UInt128 Id, bool Extended)> older = [];
    private List<(UInt128, bool)>? pendingOutside;
    private Dictionary<(UInt128, bool), string> local = [], previousLocal = [];
    private int localBytes;
    internal readonly record struct Removal(string Path, UInt128 Parent, long Usn, bool Replayed = false);
    private Dictionary<(UInt128, bool), Removal>? removed;
    private (JournalFence.Watermark Cursor, Dictionary<(UInt128, bool), Removal> Names)? replay;
    internal readonly record struct Departure(UInt128 Child, UInt128 Parent, long Usn, string Name);
    internal Departure? RootMove { get; private set; }
    private (JournalFence.Watermark Cursor, Departure Move)? replayMove;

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

    // A replayed name must pass the full physical boundary proof. Never
    // let it qualify a count-only deletion or an unrelated import.
    internal string? RemovedName(JournalFence.ParentId id) =>
        removed?.GetValueOrDefault((id.FirstChild, id.Extended)) is { Replayed: false } name
            ? name.Path : null;

    // Transfer this batch's old names to the proof that runs after the
    // watch drain. They must never be reused in a later journal interval.
    internal IReadOnlyDictionary<(UInt128, bool), Removal>? TakeRemovedNames()
    {
        var names = removed;
        removed = null;
        return names;
    }

    // A hint to spend a lookup, never evidence of a current location.
    internal bool WasLocal(JournalFence.ParentId id) =>
        local.ContainsKey(id.Key) || previousLocal.ContainsKey(id.Key);

    // Snapshot the old spelling before the first rename clears every
    // cached path. A root move must also match the watch and physical IDs.
    private string? PreviousRootName(JournalFence.ParentId id) =>
        (local.GetValueOrDefault(id.Key) ?? previousLocal.GetValueOrDefault(id.Key))
            is { } name && !name.Contains('/') ? name : null;

    internal void BeginBatch(JournalFence.Watermark cursor)
    {
        if (replay is { } prior && prior.Cursor != cursor) replay = null;
        if (replayMove is { } origin && origin.Cursor != cursor) replayMove = null;
    }

    // Apply invalidations immediately. Stage both promotions and new
    // exterior IDs so resolution sees the same hits as PlanParents and
    // a deferred probe cannot evict committed evidence before replay.
    internal void EndBatch(DrainOutcome outcome = DrainOutcome.Complete,
        JournalFence.Watermark? cursor = null)
    {
        replay = null;
        replayMove = null;
        var origin = RootMove;
        RootMove = null;
        if (outcome == DrainOutcome.Lost) Clear();
        else if (outcome == DrainOutcome.Deferred)
        {
            // Discard every provisional lookup. Only a removal or move
            // that consumed an earlier name can be confirmed on replay.
            var names = removed;
            removed = null;
            ClearLocal();
            if (cursor is { } start && names is { Count: > 0 }) replay = (start, names);
            if (cursor is { } mark && origin is { } move) replayMove = (mark, move);
        }
        else if (pendingOutside != null)
            foreach (var key in pendingOutside) AddOutside(key);
        pendingOutside?.Clear();
        removed?.Clear();
    }

    internal void Clear()
    {
        recent.Clear();
        older.Clear();
        pendingOutside?.Clear();
        ClearLocal();
    }

    private void ClearLocal()
    {
        replay = null;
        replayMove = null;
        RootMove = null;
        local.Clear();
        previousLocal.Clear();
        localBytes = 0;
        removed?.Clear();
    }

    internal void RememberOutside(JournalFence.ParentId parent)
    {
        if (parent.Value == 0 || parent.DeletedSubtree) return;
        if ((pendingOutside ??= []).Count < Limit)
            pendingOutside.Add(parent.Key);
    }

    private void AddOutside((UInt128, bool) key)
    {
        if (recent.Count == Limit / 2)
        {
            older.Clear();
            (older, recent) = (recent, older);
        }
        older.Remove(key);
        recent.Add(key);
    }

    internal bool IsOutside(JournalFence.ParentId parent, bool promote = true)
    {
        if (parent.DeletedSubtree) return false;
        var key = (parent.Value, parent.Extended);
        if (recent.Contains(key)) return true;
        if (!older.Contains(key)) return false;
        if (promote) RememberOutside(parent);
        return true;
    }

    // A move can bring a whole subtree into the worktree. Invalidate
    // before resolving *any* parent, including earlier writes in this
    // batch. An individual ID must also be forgotten on reuse.
    internal void Observe(JournalFence.ParentId child, uint reason,
        UInt128 parent = default, long usn = -1)
    {
        const uint create = 0x100, delete = 0x200, security = 0x800,
            rename = 0x3000, link = 0x10000, reparse = 0x100000;
        if ((reason & (rename | reparse | link | security)) != 0)
        {
            Departure? origin = null;
            if (reason == 0x1000 && child.Extended && parent != 0 && usn >= 0)
            {
                if (replayMove is { } prior && usn >= prior.Cursor.Next &&
                    prior.Move.Child == child.Value && prior.Move.Parent == parent && prior.Move.Usn == usn)
                    origin = prior.Move;
                else if (PreviousRootName(child) is { } name)
                    origin = new(child.Value, parent, usn, name);
            }
            else if (reason is 0x2000 or 0x80002000 && child.Extended && RootMove?.Child == child.Value)
                origin = RootMove;
            Clear();
            RootMove = origin;
        }
        else if ((reason & (create | delete)) != 0)
        {
            if (RootMove?.Child == child.Value) RootMove = null;
            if (replayMove?.Move.Child == child.Value) replayMove = null;
            pendingOutside?.Clear();
            var key = (child.Value, child.Extended);
            recent.Remove(key);
            older.Remove(key);
            removed?.Remove(key);
            string? path = ForgetLocal(key);
            if (replay is { } prior && prior.Names.Remove(key, out var old) &&
                reason == 0x80000200 && parent != 0 && parent == old.Parent &&
                usn >= prior.Cursor.Next && usn == old.Usn)
                (removed ??= [])[key] = old with { Replayed = true };
            else if (path != null && reason == 0x80000200)
                (removed ??= [])[key] = new(path, parent, usn);
        }
    }
}
