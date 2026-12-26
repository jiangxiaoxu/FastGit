using System.Diagnostics;

namespace FastGit;

// Begin and Publish are separate connections. Record events even when a
// different client drained them before we learned the new file IDs.
internal sealed class CacheFills(long historyBudget = 512L * 1024 * 1024)
{
    internal sealed record Ticket(int Pid, CacheKind Kind, string Key, bool Hit, long Start,
        bool Preload, int ColdInFlight, bool Win32Names)
    {
        // Keep the slot until retirement, even after dropping the reference
        // to the original, immutable Begin reply. Neither probe renews Start.
        internal bool Refreshable { get; set; }
        internal bool EarlySlot { get; init; }
        internal byte[]? Initial { get; set; }
        private bool readEarly;

        internal bool TakeRefresh(bool early)
        {
            if (!Refreshable || early && (!EarlySlot || readEarly)) return false;
            if (early) readEarly = true;
            else
            {
                Refreshable = false;
                Initial = null;
            }
            return true;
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

    // Only the worker needs an incremental preview on a ticket. Its threads
    // finish out of order, so each batch and the final report need the union
    // of every change since Begin, even if a previous report was rejected.
    private sealed class Preview(Batch first)
    {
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

    internal Guid Begin(int pid, CacheKind kind, string key, bool hit, bool preload = false,
        long? started = null, bool win32Names = false, byte[]? refresh = null)
    {
        long now = started ?? Stopwatch.GetTimestamp();
        int cold = 0, early = 0;
        // Complete hits never need to return their ticket. A stream of
        // them should not evict a cold fill still walking a large tree.
        foreach (var (token, item) in pending)
            if (Stopwatch.GetElapsedTime(item.Ticket.Start, now).TotalMilliseconds > LifetimeMs)
                pending.Remove(token);
            else
            {
                if (item.Ticket.EarlySlot) early++;
                if (!item.Ticket.Hit && item.Ticket.Kind == kind && item.Ticket.Key == key) cold++;
            }
        if (pending.Count == Capacity)
        {
            var victim = pending.MinBy(pair => (!pair.Value.Ticket.Hit, pair.Value.Ticket.Start));
            if (victim.Value.Ticket.EarlySlot) early--;
            pending.Remove(victim.Key);
        }
        if (pending.Count == 0) Clear();
        if (tail == null) tail = new(end);
        else if (tail.Offset != end) tail = tail.Next = new(end);
        var id = Guid.NewGuid();
        // Two slots of at most 4 MiB each. All other eligible readers
        // retain their independent final probe, with no bitmap attached.
        bool slot = early < 2 && refresh is { Length: > 0 and <= CacheProtocol.ExtraLimit };
        pending.Add(id, (new Ticket(pid, kind, key, hit, now, preload, cold, win32Names)
            { Refreshable = refresh != null, EarlySlot = slot, Initial = slot ? refresh : null }, tail, null));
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

    // An ordinary reader gets one small, temporary ID set. Refuse path
    // changes before allocating anything, and leave From for final Publish.
    internal HashSet<UInt128>? CheckpointChanges(int pid, Guid token)
    {
        if (!pending.TryGetValue(token, out var item) || item.Ticket.Pid != pid ||
            !item.Ticket.EarlySlot || end - item.From.Offset > 2 * 1024 * 1024) return null;
        int files = 0;
        for (var batch = item.From; batch != null; batch = batch.Next)
        {
            if (batch.Paths.Count != 0) return null;
            files += batch.Files.Count;
        }
        var changed = new HashSet<UInt128>(files);
        for (var batch = item.From; batch != null; batch = batch.Next)
            foreach (var id in batch.Files) changed.Add(id);
        return changed;
    }

    // Allow for list growth (32 bytes per slot) and Collect's pre-sized
    // hash set (48) or path list and string overhead (16 + 32). Only the
    // active worker can additionally retain a preview's set and bitmap.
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

    internal Ticket? TakePublication(int pid, Guid token, bool progress, TrackedCache? worker,
        out Publication changes)
    {
        changes = default;
        if (Pending(pid, token) is not { } ticket) return null;
        var item = pending[token];
        if (progress || item.Preview != null)
        {
            if (worker == null || ticket.Kind != CacheKind.Tracked) return null;
            if (item.Preview == null)
            {
                item.Preview = new(item.From);
                // Keep From intact. Reserve must still evict the whole ticket
                // if the shared history no longer covers its original Begin.
                pending[token] = item;
            }
            changes = item.Preview.Read(worker);
        }
        else changes = Collect(item.From);
        if (!progress)
        {
            pending.Remove(token);
            if (pending.Count == 0) Clear();
        }
        return ticket;
    }

    // One-shot handoffs and supplements have their own observation windows.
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
