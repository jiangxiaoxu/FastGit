using System.Diagnostics;

namespace FastGit;

// Begin and Publish are separate connections. Record events even when a
// different client drained them before we learned the new file IDs.
internal sealed class CacheFills(long historyBudget = 512L * 1024 * 1024,
    long previewBudget = 256L * 1024 * 1024)
{
    internal sealed record Ticket(int Pid, CacheKind Kind, string Key, bool Hit, long Start,
        bool Preload, int ColdInFlight, bool Win32Names, CacheFills Owner, byte[]? Borrowed)
    {
        internal bool Frame { get; init; }

        // Null means no probes. A producer with no initial hits starts
        // with an empty mask. Never mutate a reply still on the pipe.
        public byte[]? Borrowed { get; private set; } = Borrowed;
        private bool ownsMask;

        // The union only vetoes positives from borrowed or changed slots.
        // Every read still gets a fresh copy of the *live* bitmap.
        internal byte[]? Lend(byte[] current)
        {
            if (Borrowed == null) return null;
            if (!ownsMask)
            {
                if (Borrowed.Length == 0 && current.Length > Owner.Available()) return null;
                Borrowed = Borrowed.Length == 0 ? new byte[current.Length] : (byte[])Borrowed.Clone();
                ownsMask = true;
            }
            for (int i = 0; i < current.Length; i++) Borrowed[i] |= current[i];
            return current;
        }
    }

    // Each reader holds the first batch it needs. Once a reader goes away,
    // its private prefix can be collected without copying the remaining log.
    private sealed class Batch(long offset)
    {
        internal readonly long Offset = offset;
        internal readonly List<UInt128> Files = [];
        internal readonly List<PathChange> Paths = [];
        internal Batch? Next;
    }

    // Consumed synchronously on the service thread. A preview borrows its
    // ticket's mutable ID set and mask, never the live clean bitmap.
    internal readonly record struct Publication(HashSet<UInt128> Files, List<PathChange> Paths,
        byte[]? Blocked = null)
    {
        internal bool HasPaths => Blocked != null || Paths.Count != 0;
    }

    // Threads finish out of order. Each batch and the final report need
    // every change since this reader's own Begin, even on a rejected batch.
    private sealed class Preview(Batch first)
    {
        internal long Size;
        private Batch current = first;
        private int files, paths;
        private readonly HashSet<UInt128> changed = [];
        private byte[]? blocked;

        internal Publication Read(TrackedCache cache)
        {
            while (true)
            {
                for (; files < current.Files.Count; files++) changed.Add(current.Files[files]);
                if (paths < current.Paths.Count)
                {
                    blocked = cache.BlockChanges(blocked, current.Paths, paths);
                    paths = current.Paths.Count;
                }
                // Observe can keep appending to either list until another
                // reader starts. Only a sealed batch can be skipped wholesale.
                if (current.Next == null) return new(changed, [], blocked);
                current = current.Next;
                files = paths = 0;
            }
        }
    }

    internal const int Capacity = 128;
    internal const int LifetimeMs = 180_000;
    private readonly Dictionary<Guid, (Ticket Ticket, Batch From, Preview? Preview)> pending = [];
    private Batch? tail;
    private long oldest, end;

    // Only the service thread grows a reader's state. Count the live
    // tickets at admission so removal by any route immediately frees space.
    private long Available()
    {
        long remaining = previewBudget;
        foreach (var item in pending.Values)
            remaining -= (item.Ticket.Borrowed?.Length ?? 0) + (item.Preview?.Size ?? 0);
        return remaining;
    }

    // A Begin reply may already carry positives. Losing that mask would
    // let a reader return them as its own. Prefer dropping reconstructible
    // previews, then retire old hits just as we do at ticket capacity.
    private bool AdmitMask(int size)
    {
        if (size > previewBudget) return false;
        long needed = size - Available();
        if (needed <= 0) return true;
        foreach (var (token, item) in pending)
        {
            if (item.Preview == null) continue;
            pending[token] = (item.Ticket, item.From, null);
            needed -= item.Preview.Size;
            if (needed <= 0) return true;
        }
        foreach (var (token, item) in pending.OrderBy(pair => pair.Value.Ticket.Start))
        {
            if (item.Ticket is not { Hit: true, Borrowed.Length: > 0 }) continue;
            pending.Remove(token);
            needed -= item.Ticket.Borrowed.Length;
            if (needed <= 0) return true;
        }
        return false;
    }

    internal Guid Begin(int pid, CacheKind kind, string key, bool hit, bool preload = false,
        long? started = null, bool win32Names = false, byte[]? refresh = null, bool frame = false)
    {
        long now = started ?? Stopwatch.GetTimestamp();
        int cold = 0;
        // Complete hits never need to return their ticket. A stream of
        // them should not evict a cold fill still walking a large tree.
        foreach (var (token, item) in pending)
            if (Stopwatch.GetElapsedTime(item.Ticket.Start, now).TotalMilliseconds > LifetimeMs)
                pending.Remove(token);
            else if (!item.Ticket.Hit && item.Ticket.Kind == kind && item.Ticket.Key == key) cold++;
        if (pending.Count == Capacity)
        {
            var victim = pending.MinBy(pair => (!pair.Value.Ticket.Hit, pair.Value.Ticket.Start));
            pending.Remove(victim.Key);
        }
        var id = Guid.NewGuid();
        bool admitted = refresh is not { Length: > 0 } || AdmitMask(refresh.Length);
        if (pending.Count == 0) Clear();
        if (!admitted) return id; // No room for the veto mask. Treat this ticket as already retired.
        if (tail == null) tail = new(end);
        else if (tail.Offset != end) tail = tail.Next = new(end);
        pending.Add(id, (new Ticket(pid, kind, key, hit, now, preload, cold, win32Names,
            this, refresh) { Frame = frame }, tail, null));
        return id;
    }

    internal bool Cancel(int pid, Guid token)
    {
        if (!pending.TryGetValue(token, out var item) || item.Ticket.Pid != pid) return false;
        pending.Remove(token);
        if (pending.Count == 0) Clear();
        return true;
    }

    internal Ticket? Pending(int pid, Guid token)
    {
        if (!pending.TryGetValue(token, out var item) || item.Ticket.Pid != pid) return null;
        if (Stopwatch.GetElapsedTime(item.Ticket.Start).TotalMilliseconds <= LifetimeMs)
            return item.Ticket;
        Cancel(pid, token);
        return null;
    }

    internal bool Owns(int pid, Guid token) => Pending(pid, token) != null;

    // Raw listings are filtered by all names observed since enumeration
    // started. A tracked preview's position mask is insufficient here.
    internal List<PathChange>? ListingChanges(int pid, Guid token)
    {
        if (Pending(pid, token) is not { Kind: CacheKind.Listings }) return null;
        return PathsSince(pending[token].From);
    }

    private static List<PathChange> PathsSince(Batch first)
    {
        List<PathChange> paths = [];
        for (var batch = first; batch != null; batch = batch.Next)
            paths.AddRange(batch.Paths);
        return paths;
    }

    // Allow for list growth (32 bytes per slot) and Collect's pre-sized
    // hash set (48) or path list and string overhead (16 + 32). Only the
    // readers taking checkpoints retain a cumulative ID set and bitmap.
    internal void Observe(UInt128 id) => Reserve(80)?.Files.Add(id);

    internal void Observe(List<PathChange> changes)
    {
        if (tail == null || changes.Count == 0) return;
        // No reader can start midway through a drain. Charge and copy it once.
        long size = 80L * changes.Count;
        foreach (var change in changes)
            size += (long)change.Path.Length * sizeof(char);
        Reserve(size)?.Paths.AddRange(changes);
    }

    private Batch? Reserve(long size)
    {
        if (tail == null) return null;
        if (tail.Offset == end) size += 256; // Batch, lists and initial arrays.
        // The oldest offset can lag expired or completed readers. Recheck
        // it only under pressure and reject whole fills, never partial logs.
        long minimum = end + size - historyBudget;
        if (minimum > oldest)
        {
            oldest = end;
            foreach (var (token, item) in pending)
            {
                if (item.From.Offset < minimum) pending.Remove(token);
                else oldest = Math.Min(oldest, item.From.Offset);
            }
            if (pending.Count == 0)
            {
                Clear();
                return null;
            }
        }
        end += size;
        return tail;
    }

    internal Ticket? TakePublication(int pid, Guid token, bool progress, TrackedCache? cache,
        out Publication changes, bool listings = false)
    {
        changes = default;
        if (Pending(pid, token) is not { } ticket) return null;
        var item = pending[token];
        if (progress || item.Preview != null)
        {
            if (cache == null || ticket.Kind != CacheKind.Tracked) return null;
            // Charge the full window before growing the private ID set or
            // path mask. From stays intact even when a preview is discarded.
            long size = end - item.From.Offset + cache.BitmapLength;
            long growth = size - (item.Preview?.Size ?? 0);
            if (growth > 0 && growth > Available())
            {
                if (progress)
                {
                    if (item.Preview != null) pending[token] = (ticket, item.From, null);
                    return null;
                }
                changes = Collect(item.From);
            }
            else
            {
                if (item.Preview == null)
                {
                    item.Preview = new(item.From);
                    pending[token] = item;
                }
                item.Preview.Size = size;
                changes = item.Preview.Read(cache);
                if (listings) changes = changes with { Paths = PathsSince(item.From) };
            }
        }
        else changes = Collect(item.From);
        if (!progress)
        {
            pending.Remove(token);
            if (pending.Count == 0) Clear();
        }
        return ticket;
    }

    // A non-streaming reader never has a cached preview.
    internal Ticket? Take(int pid, Guid token,
        out HashSet<UInt128> changed, out List<PathChange> delta)
    {
        var ticket = TakePublication(pid, token, false, null, out var changes);
        changed = changes.Files ?? [];
        delta = changes.Paths ?? [];
        return ticket;
    }

    private static Publication Collect(Batch first)
    {
        int files = 0, paths = 0;
        for (var batch = first; batch != null; batch = batch.Next)
        {
            files += batch.Files.Count;
            paths += batch.Paths.Count;
        }
        var changed = new HashSet<UInt128>(files);
        var delta = new List<PathChange>(paths);
        for (var batch = first; batch != null; batch = batch.Next)
        {
            foreach (var id in batch.Files) changed.Add(id);
            delta.AddRange(batch.Paths);
        }
        return new(changed, delta);
    }

    internal void Drop(CacheKind kind)
    {
        foreach (var (token, item) in pending)
            if (item.Ticket.Kind == kind) pending.Remove(token);
        if (pending.Count == 0) Clear();
    }

    internal void Retire(int pid)
    {
        foreach (var (token, item) in pending)
            if (item.Ticket.Pid == pid) pending.Remove(token);
        if (pending.Count == 0) Clear();
    }

    internal void DropDirectoryHits(string key)
    {
        foreach (var (token, item) in pending)
            if (item.Ticket is { Kind: CacheKind.Directory, Hit: true } hit && hit.Key == key)
                pending.Remove(token);
        if (pending.Count == 0) Clear();
    }

    // Directory publications replace a whole view. A walk started
    // before its replacement must not restore the older dirty set.
    internal void PublishedDirectory(Ticket latest)
    {
        foreach (var (token, item) in pending)
            if (item.Ticket.Kind == CacheKind.Directory && item.Ticket.Key == latest.Key &&
                item.Ticket.Start < latest.Start)
                pending.Remove(token);
        if (pending.Count == 0) Clear();
    }

    internal void Clear()
    {
        tail = null;
        oldest = end = 0;
        pending.Clear();
    }

    internal void KeepOnly(Guid token)
    {
        if (!pending.TryGetValue(token, out var item))
        {
            Clear();
            return;
        }
        pending.Clear();
        pending.Add(token, item);
        oldest = item.From.Offset;
    }
}
