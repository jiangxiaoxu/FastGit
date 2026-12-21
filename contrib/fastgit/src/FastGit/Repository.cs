using System.ComponentModel;
using System.Diagnostics;

namespace FastGit;

// One consumer per worktree. No Git process, filter, formatter or index
// writer runs here. The foreground Git can always finish without a reply.
internal sealed partial class Repository(string root, Action<ActivityEntry>? log = null) : IDisposable
{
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
    private (Guid Token, int Pid, long Generation, bool Published) preload;

    private static bool Unavailable(Exception e) => e is IOException or Win32Exception or
        UnauthorizedAccessException or NotSupportedException or InvalidDataException or
        ArgumentException or OverflowException;

    public CacheReply? Begin(int pid, CacheRequest request)
    {
        long start = Stopwatch.GetTimestamp();
        long? issued = null;
        try
        {
            if (pid <= 0 || request.Root != root) return null;
            var target = new RepositoryLayout(root, request.GitDir, request.CommonDir,
                request.IndexPath, request.Version.HashLength);
            bool probe = request.Kind == CacheKind.Lookup;
            // Drain can defer a short probe without consuming the batch.
            if (probe && (layout != target || !CanLookup(request)))
                return null;
            if (layout != target)
            {
                // The native descriptor must belong to this worktree, even
                // if another index has the same contents and timestamps.
                if (target.IndexPath != Path.Combine(target.GitDir, "index") ||
                    target.IndexPath != IndexLock.DefaultIndex(root)) return null;
                Reset("repository layout changed");
            }
            if (watch != null && !Drain(probe ? WatchRead.Lookup : WatchRead.Begin, pid))
            {
                // A late reader may still name the index used before a
                // .git file changed. Do not reattach it after the reset.
                if (probe || target.IndexPath != IndexLock.DefaultIndex(root)) return null;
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

            // The source of a cold stat does not change Git's stat rules.
            Span<byte> primary = stackalloc byte[CacheProtocol.KeySize];
            request.Key.AsSpan(0, primary.Length).CopyTo(primary);
            bool batch = request.Kind == CacheKind.Tracked && primary[8] == 1;
            if (batch) primary[8] = 0;
            string key = Convert.ToHexString(primary);
            byte[]? data;
            byte[] dirty = [];
            switch (request.Kind)
            {
                case CacheKind.Tracked:
                    // Git checks each tracked file against the worktree
                    // volume. A linked worktree's external index has its
                    // own directory watch and independent version checks.
                    if (!watch.HasJournal || target.RelativeIndex != null &&
                        watch.RootIdentity.Volume != version.Id.Volume)
                    {
                        trackedMisses++;
                        BypassOnce(Bypass.Tracked, "tracked",
                            watch.HasJournal ? "volume mismatch" : "journal unavailable", pid);
                        return null;
                    }
                    if (statKey != key)
                    {
                        if (tracked is { Count: > 0 })
                            Invalidation("tracked", "stat settings changed", tracked.Count, 0);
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
                        BypassOnce(Bypass.Directory, "directory", "journal unavailable", pid);
                        return null;
                    }
                    // A reused FSCache predates this directory ticket.
                    // Allow it once, after the same client's successful
                    // preload and an uninterrupted, quiet worktree watch.
                    var prior = request.PreloadToken;
                    if (prior != default)
                    {
                        if (preload != (prior, pid, generation, true))
                        {
                            BypassOnce(Bypass.Preload, "directory", "preload rejected", pid);
                            return null;
                        }
                        bypassed &= ~Bypass.Preload;
                        preload = default;
                    }
                    // Prefer a complete result before encoding any dirty
                    // paths. Borrowing never retires changes in either view.
                    data = request.DirectoryPair ? directories.GetClean(key) : null;
                    if (data == null && request.DirectoryPair && directories.GetClean(
                        Convert.ToHexString(request.Key.AsSpan(CacheProtocol.KeySize,
                            CacheProtocol.KeySize))) is { } borrowed)
                    {
                        directoryHits++;
                        return new(default, true, refs, borrowed, []);
                    }
                    data ??= directories.Get(key, out dirty);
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
            issued = Stopwatch.GetTimestamp();
            var token = fills.Begin(pid, request.Kind, key, data != null, batch && data == null, issued);
            if (batch && data == null) preload = (token, pid, generation, false);
            return new(token, data != null, refs, data ?? [], dirty);
        }
        catch (Exception e) when (Unavailable(e))
        {
            if (watch == null) BypassOnce(Bypass.Watch, "watch", "cache read unavailable", pid);
            Reset("cache read unavailable");
            return null;
        }
        finally
        {
            var elapsed = Stopwatch.GetElapsedTime(start, issued ?? Stopwatch.GetTimestamp());
            if (elapsed.TotalMilliseconds >= ActivityEntry.SlowMs)
                Record(pid, request.Kind, elapsed, "slow request");
        }
    }

    public bool Publish(int pid, Guid token, byte[] data, byte[] extra, FillTiming timing = default)
    {
        long publishing = Stopwatch.GetTimestamp();
        var pending = fills.Pending(pid, token);
        bool accepted = false;
        string source = "publish", reason = "stale fill";
        int? dropped = null;
        try
        {
            if (watch == null || layout == null || pending == null ||
                data.Length > CacheProtocol.DataLimit || extra.Length > CacheProtocol.ExtraLimit)
                return false;
            // Do not allow a concurrent Begin or a writer probe to consume
            // changes needed to verify this fill, including outside aliases.
            if (!Drain(WatchRead.Publish, pid) ||
                fills.Take(pid, token, out var changed, out var delta) is not { } ticket)
                return false;
            source = Source(ticket.Kind);
            if (checkIndex ? !ReadIndex(layout, version, out _) : !CurrentIndex(layout))
            {
                reason = "index unavailable";
                return false;
            }
            if (ticket.Kind == CacheKind.Tracked)
            {
                reason = "tracked data rejected";
                // Dense revocations refer to the bitmap returned by Begin.
                if (tracked == null || statKey != ticket.Key ||
                    (extra.Length == 0 ? data.Length == 0 : !ticket.Hit) ||
                    !tracked.Apply(data, changed, delta, extra, singleLink: !ticket.Preload))
                    return false;
                if (preload.Token == token) preload.Published = true;
                trackedPublishes++;
            }
            else
            {
                reason = "directory data rejected";
                // Merge only complete rule records. Other directory keys
                // may still need evidence for subtrees skipped by this walk.
                var inputs = new IgnoreInputs();
                if (!inputs.Read(extra, root)) return false;
                if (inputs.Intersects(changed) ||
                    inputs.Changed(root, watch!.HasJournal ? watch.RootIdentity.Volume : null, delta))
                {
                    reason = "configuration or rule changed";
                    return false;
                }
                // A cold walk can reuse an evicted key without revisiting
                // the old paths. Its rules belong to a separate view.
                if (!ticket.Hit && !directories.Contains(ticket.Key) && rules.Detach(ticket.Key))
                    fills.DropDirectoryHits(ticket.Key);
                var merge = rules.Merge(ticket.Key, inputs);
                if (merge == IgnoreInputs.MergeResult.Full && ReclaimRules(ticket))
                    merge = rules.Merge(ticket.Key, inputs);
                if (merge != IgnoreInputs.MergeResult.Merged)
                {
                    // A full table rejects this walk but leaves the evidence
                    // for previously published views intact.
                    if (merge == IgnoreInputs.MergeResult.Conflict)
                    {
                        reason = "rule conflict";
                        dropped = directories.Count;
                        DropDirectories();
                    }
                    else reason = "rule limit";
                    return false;
                }
                if (!directories.Put(ticket.Key, data, delta)) return false;
                fills.PublishedDirectory(ticket);
                directoryPublishes++;
            }
            accepted = true;
            lastRejection = default;
            observedAt = DateTime.UtcNow;
            var elapsed = Stopwatch.GetElapsedTime(ticket.Start);
            if (!ticket.Hit || elapsed.TotalMilliseconds >= ActivityEntry.SlowMs)
                Record(pid, ticket.Kind, elapsed, ticket.Hit ? "partial fill" : "cold fill",
                    timing, Stopwatch.GetElapsedTime(ticket.Start, publishing));
            return true;
        }
        catch (Exception e) when (Unavailable(e))
        {
            reason = "cache fill unavailable";
            Reset("cache fill unavailable");
            return false;
        }
        finally
        {
            if (!accepted) Rejected(pid, source, reason, dropped, pending, publishing, timing);
        }
    }

    // A partial walk can reuse rules without sending them back. Keep
    // the current hit even if its view was evicted after Begin. Other
    // hits on evicted views must expire before we forget their rules.
    private bool ReclaimRules(CacheFills.Ticket current) =>
        rules.RemoveViews(key =>
        {
            if (directories.Contains(key) || current.Hit && current.Key == key)
                return false;
            fills.DropDirectoryHits(key);
            return true;
        });

    private void DropDirectories()
    {
        preload = default;
        directories.Clear();
        rules.Clear();
        fills.Drop(CacheKind.Directory);
    }

    private void Reset(string reason, GapContext? gap = null, int? cleanBefore = null)
    {
        if (watch != null)
        {
            if (reason != "stopped")
                Invalidation("watch", reason, cleanBefore ?? tracked?.Count ?? 0, directories.Count, gap: gap);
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
