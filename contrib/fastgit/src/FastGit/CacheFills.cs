using System.Diagnostics;

namespace FastGit;

// Begin and Publish are separate connections. Record events even when a
// different client drained them before we learned the new file IDs.
internal sealed class CacheFills
{
    internal sealed record Ticket(int Pid, CacheKind Kind, string Key,
        bool Hit, long Start, int FileOffset, int PathOffset);

    private const int Capacity = 128;
    private const int IdLimit = 256 * 1024;
    private const int LifetimeMs = 180_000;
    private readonly Dictionary<Guid, Ticket> pending = [];
    private readonly List<UInt128> files = [];
    private readonly List<PathChange> paths = [];
    private int nameBytes;

    internal Guid Begin(int pid, CacheKind kind, string key, bool hit)
    {
        long now = Stopwatch.GetTimestamp();
        // Complete hits never need to return their ticket. A stream of
        // them should not evict a cold fill still walking a large tree.
        foreach (var (token, item) in pending)
            if (Stopwatch.GetElapsedTime(item.Start, now).TotalMilliseconds > LifetimeMs)
                pending.Remove(token);
        if (pending.Count == Capacity)
            pending.Remove(pending.MinBy(pair => (!pair.Value.Hit, pair.Value.Start)).Key);
        if (pending.Count == 0) Clear();
        var id = Guid.NewGuid();
        pending.Add(id, new(pid, kind, key, hit, now, files.Count, paths.Count));
        return id;
    }

    internal bool Owns(int pid, Guid token) =>
        pending.TryGetValue(token, out var ticket) && ticket.Pid == pid &&
        Stopwatch.GetElapsedTime(ticket.Start).TotalMilliseconds <= LifetimeMs;

    internal void Observe(UInt128 id)
    {
        if (pending.Count == 0) return;
        if (files.Count == IdLimit && !Trim(1, 0)) return;
        files.Add(id);
    }

    internal void Observe(List<PathChange> changes)
    {
        if (pending.Count == 0) return;
        foreach (var change in changes)
        {
            int size = change.Path.Length * sizeof(char);
            if (size > CacheProtocol.DirtyLimit)
            {
                Clear();
                return;
            }
            if (paths.Count == Repository.PendingPathLimit || nameBytes + size > CacheProtocol.DirtyLimit)
            {
                int count = 0, bytes = nameBytes;
                do { bytes -= paths[count++].Path.Length * sizeof(char); }
                while (bytes + size > CacheProtocol.DirtyLimit);
                if (!Trim(0, count)) return;
            }
            paths.Add(change);
            nameBytes += size;
        }
    }

    // A long series of hot hits can leave unreturned tickets. Reclaim
    // history no remaining reader needs before rejecting a recent fill.
    private bool Trim(int minFile, int minPath)
    {
        int fileOffset = files.Count, pathOffset = paths.Count;
        foreach (var (token, item) in pending)
        {
            if (item.FileOffset < minFile || item.PathOffset < minPath)
            {
                pending.Remove(token);
                continue;
            }
            fileOffset = Math.Min(fileOffset, item.FileOffset);
            pathOffset = Math.Min(pathOffset, item.PathOffset);
        }
        if (pending.Count == 0)
        {
            Clear();
            return false;
        }
        for (int i = 0; i < pathOffset; i++)
            nameBytes -= paths[i].Path.Length * sizeof(char);
        files.RemoveRange(0, fileOffset);
        paths.RemoveRange(0, pathOffset);
        foreach (var (token, item) in pending)
            pending[token] = item with
            {
                FileOffset = item.FileOffset - fileOffset,
                PathOffset = item.PathOffset - pathOffset
            };
        return true;
    }

    internal Ticket? Take(int pid, Guid token,
        out HashSet<UInt128> changed, out List<PathChange> delta)
    {
        changed = [];
        delta = [];
        if (!Owns(pid, token) || !pending.Remove(token, out var ticket)) return null;
        for (int i = ticket.FileOffset; i < files.Count; i++) changed.Add(files[i]);
        if (ticket.PathOffset != paths.Count)
            delta = paths.GetRange(ticket.PathOffset, paths.Count - ticket.PathOffset);
        if (pending.Count == 0) Clear();
        return ticket;
    }

    internal void Drop(CacheKind kind)
    {
        foreach (var (token, item) in pending)
            if (item.Kind == kind) pending.Remove(token);
        if (pending.Count == 0) Clear();
    }

    // Directory publications replace a whole view. A walk started
    // before its replacement must not restore the older dirty set.
    internal void PublishedDirectory(Ticket latest)
    {
        foreach (var (token, item) in pending)
            if (item.Kind == CacheKind.Directory && item.Key == latest.Key &&
                item.Start < latest.Start)
                pending.Remove(token);
        if (pending.Count == 0) Clear();
    }

    internal void Clear()
    {
        files.Clear();
        paths.Clear();
        nameBytes = 0;
        pending.Clear();
    }
}
