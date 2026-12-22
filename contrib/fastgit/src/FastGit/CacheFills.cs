using System.Diagnostics;

namespace FastGit;

// Begin and Publish are separate connections. Record events even when a
// different client drained them before we learned the new file IDs.
internal sealed class CacheFills(long historyBudget = 512L * 1024 * 1024)
{
    internal sealed record Ticket(int Pid, CacheKind Kind, string Key, bool Hit, long Start,
        bool Preload, int ColdInFlight, bool Win32Names);

    // Each reader holds the first batch it needs. Once a reader goes away,
    // its private prefix can be collected without copying the remaining log.
    private sealed class Batch(long offset)
    {
        internal readonly long Offset = offset;
        internal readonly List<UInt128> Files = [];
        internal readonly List<PathChange> Paths = [];
        internal Batch? Next;
    }

    internal const int Capacity = 128;
    internal const int LifetimeMs = 180_000;
    private readonly Dictionary<Guid, (Ticket Ticket, Batch From)> pending = [];
    private Batch? tail;
    private long oldest, end;

    internal Guid Begin(int pid, CacheKind kind, string key, bool hit, bool preload = false,
        long? started = null, bool win32Names = false)
    {
        long now = started ?? Stopwatch.GetTimestamp();
        int cold = 0;
        // Complete hits never need to return their ticket. A stream of
        // them should not evict a cold fill still walking a large tree.
        foreach (var (token, item) in pending)
            if (Stopwatch.GetElapsedTime(item.Ticket.Start, now).TotalMilliseconds > LifetimeMs)
                pending.Remove(token);
            else if (!item.Ticket.Hit && item.Ticket.Kind == kind && item.Ticket.Key == key)
                cold++;
        if (pending.Count == Capacity)
            pending.Remove(pending.MinBy(pair => (!pair.Value.Ticket.Hit, pair.Value.Ticket.Start)).Key);
        if (pending.Count == 0) Clear();
        if (tail == null) tail = new(end);
        else if (tail.Offset != end) tail = tail.Next = new(end);
        var id = Guid.NewGuid();
        pending.Add(id, (new(pid, kind, key, hit, now, preload, cold, win32Names), tail));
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

    // Allow for list growth (32 bytes per slot) and Take's pre-sized
    // hash set (48) or path list and string overhead (16 + 32).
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

    internal Ticket? Take(int pid, Guid token,
        out HashSet<UInt128> changed, out List<PathChange> delta, bool progress = false)
    {
        // A worker can report disjoint batches from several threads.
        // Every one needs the whole history since the original Begin,
        // including events preceding a different thread's first stat.
        if (!Owns(pid, token) || !pending.TryGetValue(token, out var item))
        {
            changed = [];
            delta = [];
            return null;
        }
        if (!progress) pending.Remove(token);
        int files = 0, paths = 0;
        for (var batch = item.From; batch != null; batch = batch.Next)
        {
            files += batch.Files.Count;
            paths += batch.Paths.Count;
        }
        changed = new(files);
        delta = new(paths);
        for (var batch = item.From; batch != null; batch = batch.Next)
        {
            foreach (var id in batch.Files) changed.Add(id);
            delta.AddRange(batch.Paths);
        }
        if (pending.Count == 0) Clear();
        return item.Ticket;
    }

    internal void Drop(CacheKind kind)
    {
        foreach (var (token, item) in pending)
            if (item.Ticket.Kind == kind) pending.Remove(token);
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
}
