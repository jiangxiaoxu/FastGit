using System.ComponentModel;
using System.Diagnostics;

namespace FastGit;

// One consumer per worktree. No Git process, filter, formatter or index
// writer runs here. The foreground Git can always finish without a reply.
internal sealed partial class Repository(string root) : IDisposable
{
    internal const int PendingPathLimit = 128 * 1024;
    private readonly CacheFills fills = new();
    private readonly DirectoryCache directories = new();
    private readonly IgnoreInputs rules = new();
    private RepositoryLayout? layout;
    private Observation? watch;
    private GitIndex? index, spare;
    private IndexVersion version;
    private TrackedCache? tracked;
    private string? statKey;
    private bool checkIndex;

    private static bool Unavailable(Exception e) => e is IOException or Win32Exception or
        UnauthorizedAccessException or NotSupportedException or InvalidDataException or
        ArgumentException or OverflowException;

    public CacheReply? Begin(int pid, CacheRequest request)
    {
        long start = Stopwatch.GetTimestamp();
        try
        {
            if (pid <= 0 || request.Root != root) return null;
            var target = new RepositoryLayout(root, request.GitDir, request.CommonDir,
                request.IndexPath, request.Version.HashLength);
            bool probe = request.Kind == CacheKind.Lookup;
            // A 50 ms single-object probe must not consume a bulk change
            // under its short journal budget and invalidate all readers.
            if (probe && (layout != target || !CanLookup(request) || watch!.QueuedPaths > 512))
                return null;
            if (layout != target)
            {
                // The native descriptor must belong to this worktree, even
                // if another index has the same contents and timestamps.
                if (target.IndexPath != Path.Combine(target.GitDir, "index") ||
                    target.IndexPath != IndexLock.DefaultIndex(root)) return null;
                Reset("repository layout changed");
            }
            if (watch != null && !Drain(probe ? WatchRead.Lookup : WatchRead.Begin))
            {
                if (probe) return null;
            }
            if (watch == null) StartWatching(target);

            if (probe)
                return LookupIndex(request);

            if (!ReadIndex(target, request.Version, out bool existing)) return null;
            bool refs = watch!.VolumeFormat == "ReFS";
            if (request.Kind == CacheKind.Seed)
            {
                if (existing) indexHits++;
                else indexMisses++;
                return new(default, existing, refs, [], []);
            }

            string key = Convert.ToHexString(request.Key);
            byte[]? data;
            byte[] dirty = [];
            switch (request.Kind)
            {
                case CacheKind.Tracked:
                    // Only the volume journal sees writes through a name
                    // outside this tree. Never infer these from a watcher.
                    if (!watch.HasJournal || watch.RootIdentity.Volume != version.Id.Volume)
                    {
                        trackedMisses++;
                        return null;
                    }
                    if (statKey != key)
                    {
                        fills.Drop(CacheKind.Tracked);
                        tracked = new(index!);
                        statKey = key;
                    }
                    data = tracked!.Count == 0 ? null : tracked.Bitmap();
                    if (data == null) trackedMisses++;
                    else trackedHits++;
                    break;
                case CacheKind.Directory:
                    if (!watch.CanRetainWorktree)
                    {
                        directoryMisses++;
                        return null;
                    }
                    data = directories.Get(key, out dirty);
                    if (data == null) directoryMisses++;
                    else
                    {
                        directoryHits++;
                        if (dirty.Length != 0) directoryRefreshes++;
                    }
                    break;
                default:
                    return null;
            }
            var token = fills.Begin(pid, request.Kind, key, data != null);
            return new(token, data != null, refs, data ?? [], dirty);
        }
        catch (Exception e) when (Unavailable(e))
        {
            Reset("cache read unavailable");
            return null;
        }
        finally
        {
            if (Stopwatch.GetElapsedTime(start).TotalMilliseconds >= ActivityEntry.SlowMs)
                Record(pid, request.Kind, start, "slow request");
        }
    }

    public bool Publish(int pid, Guid token, byte[] data, byte[] extra)
    {
        bool accepted = false;
        try
        {
            if (watch == null || layout == null || !fills.Owns(pid, token) ||
                data.Length > CacheProtocol.DataLimit || extra.Length > IgnoreInputs.Capacity)
                return false;
            // Do not allow a concurrent Begin or a writer probe to consume
            // changes needed to verify this fill, including outside aliases.
            if (!Drain(WatchRead.Publish) || checkIndex ||
                fills.Take(pid, token, out var changed, out var delta) is not { } ticket ||
                !CurrentIndex(layout))
                return false;
            if (ticket.Kind == CacheKind.Tracked)
            {
                if (extra.Length != 0 || tracked == null || statKey != ticket.Key) return false;
                // An empty frame revokes every position when the list of
                // individual revocations would exceed the transfer limit.
                if (data.Length == 0)
                {
                    tracked = new(index!);
                    fills.Drop(CacheKind.Tracked);
                }
                else if (!tracked.Apply(data, changed, delta)) return false;
                trackedPublishes++;
            }
            else
            {
                // Merge only complete rule records. Other directory keys
                // may still need evidence for subtrees skipped by this walk.
                var inputs = new IgnoreInputs();
                if (!inputs.Read(extra, root) || inputs.Intersects(changed) ||
                    inputs.Changed(root, watch!.HasJournal ? watch.RootIdentity.Volume : null, delta))
                    return false;
                if (!rules.Merge(inputs))
                {
                    DropDirectories();
                    return false;
                }
                if (!directories.Put(ticket.Key, data, delta)) return false;
                fills.PublishedDirectory(ticket);
                directoryPublishes++;
            }
            accepted = true;
            observedAt = DateTime.UtcNow;
            if (!ticket.Hit || ActivityEntry.Since(ticket.Start) >= ActivityEntry.SlowMs)
                Record(pid, ticket.Kind, ticket.Start, ticket.Hit ? "partial fill" : "cold fill");
            return true;
        }
        catch (Exception e) when (Unavailable(e))
        {
            Reset("cache fill unavailable");
            return false;
        }
        finally
        {
            if (!accepted) rejectedPublishes++;
        }
    }

    private void DropDirectories()
    {
        directories.Clear();
        rules.Clear();
        fills.Drop(CacheKind.Directory);
    }

    private void Reset(string reason)
    {
        if (watch != null)
        {
            RecordWatch(watch);
            lastInvalidation = reason;
            watch.Dispose();
            watch = null;
        }
        warmJournal = false;
        fills.Clear();
        DropDirectories();
        if (index != null) lastIndexCount = index.Entries.Length;
        index = spare = null;
        tracked = null;
        statKey = null;
        checkIndex = false;
        layout = null;
        observedAt = null;
    }

    public void ReleaseIdleCache()
    {
        if (watch == null) return;
        idleEvictions++;
        Reset("idle timeout");
        // A large daemon can otherwise retain index storage until the
        // next request creates enough allocation pressure for a collection.
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive,
            blocking: true, compacting: true);
    }

    public void Dispose() => Reset("stopped");
}
