using System.ComponentModel;
using System.Diagnostics;

namespace FastGit;

// One consumer per worktree owns all evidence and publication decisions.
// The foreground Git can always finish without a reply.
internal sealed partial class Repository(string root, Action<ActivityEntry>? log = null,
    Service.Rebuild? rebuild = null) : IDisposable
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
    private bool checkIndex, emptyBaseline;
    private CacheRequest? lastTracked;

    private static bool Unavailable(Exception e) => e is IOException or Win32Exception or
        UnauthorizedAccessException or NotSupportedException or InvalidDataException or
        ArgumentException or OverflowException;

    private static string PrimaryKey(CacheRequest request)
    {
        // Keep the exact-name flag in byte 9. Direct Win32 and FSCache
        // readers can share ASCII proofs, regardless of the rebuild plan.
        Span<byte> primary = stackalloc byte[CacheProtocol.KeySize];
        request.Key.AsSpan(0, primary.Length).CopyTo(primary);
        if (request.Kind == CacheKind.Tracked) primary[8] = primary[10] = primary[11] = 0;
        return Convert.ToHexString(primary);
    }

    // Either reader can consume the notification before the collector.
    // Leave the full index comparison off these short probes.
    private bool IndexReplaced() => layout != null && FileIdentity.At(layout.IndexPath) is { } current &&
        current != version.Id;

    // Losing a worker's original ticket ends only that scan. Its accepted
    // records are already part of the watched snapshot.
    private bool RevokeIfTicketLost(Service.Rebuild job)
    {
        if (!job.ScanningTracked || job.Pid is not int worker || fills.Owns(worker, job.TrackedToken))
            return false;
        job.RevokeTracked(this, "ticket invalidated");
        return true;
    }

    private void SelectTracked(string key)
    {
        if (statKey == key) return;
        if (tracked is { Count: > 0 })
            Invalidation("tracked", "stat settings changed", tracked.Count, 0);
        fills.Drop(CacheKind.Tracked);
        RevokePreloads("settings");
        emptyBaseline = false;
        tracked = new(index!);
        statKey = key;
    }

    // A busy reader can join before the first verified file. Installing
    // the watch and parsing the index stay off this short foreground pipe.
    internal CacheReply? BorrowProgress(int pid, CacheRequest request)
    {
        if (pid <= 0 || request.Kind != CacheKind.Tracked || request.Root != root ||
            rebuild is not { Active: true, Expired: false } job || pid == job.Pid ||
            watch is not { HasJournal: true } || layout == null ||
            request.GitDir != layout.GitDir || request.CommonDir != layout.CommonDir ||
            request.IndexPath != layout.IndexPath || version.Id.Volume != watch.RootIdentity.Volume ||
            tracked == null || statKey is not { } key || key != PrimaryKey(request)) return null;
        try
        {
            RevokeIfTicketLost(job);
            if (request.Version != version || checkIndex)
            {
                if (IndexReplaced())
                {
                    if (job.ScanningTracked) DeferWorkerIndex(job);
                    else RejectIndex();
                }
                return null;
            }
            if (ProbeTracked(pid) is not { } cache || job.Expired) return null;
            if (request.Key[11] != 1) RequireGitSpelling(cache);
            if (cache.Count == 0 && !TrackedHandoff.CanSupplement(request)) return null;
            var bitmap = cache.Bitmap();
            if (!job.OfferSupplement(fills, pid, request, key, bitmap, version.Entries - cache.Count)) return null;
            if (cache.Count == 0) trackedMisses++;
            else trackedHits++;
            return new(default, true, watch.VolumeFormat == "ReFS", bitmap, [], Job: job.Job);
        }
        catch (Exception e) when (Unavailable(e))
        {
            Reset("cache read unavailable");
            return null;
        }
    }

    // Called immediately after an accepted worker checkpoint. Its drain
    // has already removed intervening changes from this live snapshot.
    internal byte[]? TakeProgressHints(int pid, Guid token)
    {
        if (rebuild == null || rebuild.WorkerIndexChanged || checkIndex || watch is not { HasJournal: true } ||
            tracked == null || fills.Pending(pid, token) is not { } ticket ||
            !rebuild.TakeProgressHint(pid, token, version)) return null;
        if (!ticket.Win32Names) RequireGitSpelling(tracked);
        return ticket.Lend(tracked.Bitmap());
    }

    internal static bool CanRefreshTracked(CacheRequest request, int clean)
    {
        int entries = request.Version.Entries;
        return entries - clean >= 16 * 1024 && CacheProtocol.HintBitmapSize(entries) != 0 &&
            TrackedHandoff.CanSupplement(request) &&
            request.Key[4] == 1 && request.Key[9] == 0 && request.Key[11] == 0;
    }

    private CacheFills.Ticket? RefreshTicket(int pid, ref Guid token)
    {
        // Only the nonce crosses the process boundary during a rebuild.
        if (rebuild is { Active: true } job)
        {
            if (job.Expired || !job.TryResolve(pid, token, out var ticket)) return null;
            token = ticket;
        }
        return fills.Pending(pid, token) is { Kind: CacheKind.Tracked, Borrowed: not null } item &&
            item.Frame == (rebuild?.Active == true) && item.Key == statKey ? item : null;
    }

    private TrackedCache? ProbeTracked(int pid)
    {
        if (checkIndex || tracked == null || watch is not { HasJournal: true } ||
            version.Id.Volume != watch.RootIdentity.Volume ||
            !Drain(WatchRead.Lookup, pid) || !CurrentTrackedIndex()) return null;
        if (rebuild is { Active: true } job && !job.StableRoot())
        {
            RevokeObservation();
            return null;
        }
        return tracked;
    }

    // Signals are only wakeups. No probe moves the observation start.
    internal byte[]? RefreshTracked(int pid, Guid token)
    {
        if (RefreshTicket(pid, ref token) is not { } ticket) return null;
        try
        {
            if (ProbeTracked(pid) is not { } cache || !fills.Owns(pid, token)) return null;
            if (!ticket.Win32Names) RequireGitSpelling(cache);
            return ticket.Lend(cache.Bitmap());
        }
        catch (Exception e) when (Unavailable(e))
        {
            Reset("cache read unavailable");
            return null;
        }
    }

    internal bool TryCheckpoint(int pid, Guid token, byte[] data)
    {
        if (data.Length is 0 or > CacheProtocol.CheckpointLimit || data.Length % 20 != 0 ||
            RefreshTicket(pid, ref token) == null) return false;
        var job = rebuild is { Active: true } active ? active : null;
        try
        {
            if (ProbeTracked(pid) is not { } cache || job?.Expired == true ||
                fills.TakePublication(pid, token, true, cache, out var changes) is not { } ticket)
                return false;
            int before = cache.Count;
            if (!MergeTracked(ticket, changes, data, [], positive: true))
            {
                job?.Checkpoint(token, version, 0, "invalid records");
                return false;
            }
            int added = Math.Max(0, cache.Count - before);
            job?.Checkpoint(token, version, added);
            return added > 0;
        }
        catch (Exception e) when (Unavailable(e))
        {
            Reset("cache fill unavailable");
            return false;
        }
    }

    private int RequireGitSpelling(TrackedCache cache)
    {
        int removed = cache.RequireGitSpelling();
        if (removed != 0) rebuild?.EvidenceChanged(cache.Count);
        return removed;
    }

    // A reader can report its own positives before its final frame. Never
    // interpret one reader's completion as a replacement of the live table.
    private bool MergeTracked(CacheFills.Ticket ticket, CacheFills.Publication changes,
        ReadOnlySpan<byte> data, ReadOnlySpan<byte> revoked, bool positive)
    {
        if (tracked == null || ticket.Key != statKey) return false;
        long revocations = tracked.Revocations;
        bool applied = tracked.Apply(data, changes.Files,
            changes.Blocked == null ? changes.Paths : null, revoked,
            singleLink: !ticket.Preload, win32Names: ticket.Win32Names,
            progress: positive, blocked: changes.Blocked,
            excluded: ticket.Borrowed is { Length: > 0 } borrowed ? borrowed : null);
        if (tracked.Revocations != revocations) rebuild?.EvidenceChanged(tracked.Count);
        if (applied && tracked.Count > 0) emptyBaseline = false;
        return applied;
    }

    // Only the journal on the worktree volume can cover both snapshots.
    // External publications still require their own exact byte check.
    private bool PublishTracked(TrackedBatch batch, out bool unavailable)
    {
        unavailable = true;
        if (watch is { HasJournal: true } && version.Id.Volume == watch.RootIdentity.Volume)
        {
            if (!ReadIndex(layout!, null, out bool existing, batch)) return false;
            if (!existing) return true; // Already merged before Transition.
        }
        else if (checkIndex ? !ReadIndex(layout!, version, out _) : !CurrentIndex(layout!))
            return false;
        unavailable = false;
        return MergeTracked(batch.Ticket, batch.Changes, batch.Data, batch.Revoked, batch.Positive);
    }

    public CacheReply? Begin(int pid, CacheRequest request, bool worker = false)
    {
        long start = Stopwatch.GetTimestamp();
        long? issued = null;
        try
        {
            if (pid <= 0 || request.Root != root || request.Kind == CacheKind.Listings) return null;
            if (worker)
            {
                if (rebuild?.Accepts(pid, request) != true) return null;
                if (rebuild.RootChanged)
                {
                    RevokeObservation();
                    return null;
                }
            }
            else if (rebuild?.Active == true) return rebuild.Bypass();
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
            bool foreground = !worker && rebuild != null && request.Kind == CacheKind.Tracked;
            if (foreground) lastTracked = request;
            if (watch != null && !Drain(probe ? WatchRead.Lookup : WatchRead.Begin,
                pid, worker ? null : request, out var recheck))
            {
                // A late reader may still name the index used before a
                // .git file changed. Do not reattach it after the reset.
                if (rebuild?.Active == true) return worker ? null : rebuild.Bypass(recheck);
                if (probe || target.IndexPath != IndexLock.DefaultIndex(root)) return null;
            }
            // Git already has its index. A cold watch and index read
            // belong to the service loop, outside the foreground pipe.
            if (!worker && rebuild != null && watch == null &&
                request.Kind is CacheKind.Tracked or CacheKind.Seed)
                return QueueRebuild(pid, request, lastInvalidation is "idle timeout" or "cache cleared" or
                    "snapshot expired" ? lastInvalidation : "cold cache");
            if (watch == null) StartWatching(target);

            if (probe)
                return LookupIndex(request);

            if (!ReadIndex(target, request.Version, out bool existing))
            {
                if (worker && request.Kind == CacheKind.Tracked &&
                    tracked is { Count: > 0 } && IndexReplaced())
                    rebuild!.DeclineWorkerIndex();
                return null;
            }
            bool refs = watch!.VolumeFormat == "ReFS";
            if (request.Kind == CacheKind.Seed)
            {
                if (existing) indexHits++;
                else indexMisses++;
                return new(default, existing, refs, [], []);
            }

            bool batch = request.Kind == CacheKind.Tracked && request.Key[8] == 1;
            bool win32Names = request.Kind == CacheKind.Tracked && request.Key[11] == 1;
            string key = PrimaryKey(request);
            byte[]? data;
            byte[]? listings = null;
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
                        if (worker) rebuild!.IndexOnly = true;
                        BypassOnce(Bypass.Tracked, "tracked",
                            watch.HasJournal ? "volume mismatch" : "journal unavailable", pid);
                        return worker ? CacheReply.IndexOnly : null;
                    }
                    if (!win32Names && statKey == key && tracked != null)
                    {
                        int removed = RequireGitSpelling(tracked);
                        if (removed != 0) Invalidation("tracked", "stat settings changed", removed, 0);
                    }
                    if (foreground && statKey == key && emptyBaseline)
                    {
                        // All entries were dirty or ineligible. Do not
                        // repeat the cold verification in the caller.
                        trackedMisses++;
                        return null;
                    }
                    if (foreground && (statKey != key || tracked is not { Count: > 0 }))
                        return QueueRebuild(pid, request, statKey == null ? "cold cache" :
                            statKey == key ? "no clean entries" : "stat settings changed");
                    SelectTracked(key);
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
                        if (TakePreload(prior, pid) is { } detail)
                        {
                            BypassOnce(Bypass.Preload, "directory", "preload rejected", pid, detail);
                            return null;
                        }
                        bypassed &= ~Bypass.Preload;
                    }
                    // Prefer a complete result before encoding any dirty
                    // paths. Borrowing never retires changes in either view.
                    data = request.DirectoryPair ? directories.GetClean(key) : null;
                    if (data == null && request.DirectoryPair)
                    {
                        string alternate = Convert.ToHexString(request.Key.AsSpan(CacheProtocol.KeySize,
                            CacheProtocol.KeySize));
                        if (directories.GetClean(alternate) is { } borrowed)
                        {
                            directoryHits++;
                            return new(default, true, refs, borrowed, [],
                                Job: rebuild?.TakeSample(request.Kind, alternate) ?? default);
                        }
                    }
                    data ??= directories.Get(key, out dirty);
                    if (data == null)
                    {
                        directoryMisses++;
                        // Only broad walks opt in via the high bit of their
                        // key. A verified preload already has local pages.
                        // This remains a cold ticket for the exact query,
                        // including its own complete ignore-rule evidence.
                        if (!worker && prior == default && (request.Key[0] & 0x80) != 0)
                            listings = directories.GetListings(out dirty);
                    }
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
            // A worker can start with the owner's verified subset. Its own
            // parallel FSCache still needs the full observation window for
            // the following directory walk, even if no new files match.
            bool preload = batch && (worker || data == null);
            bool refreshable = request.Kind == CacheKind.Tracked &&
                version.Id.Volume == watch.RootIdentity.Volume &&
                (worker || foreground && CanRefreshTracked(request, tracked!.Count));
            var token = fills.Begin(pid, request.Kind, key, data != null, preload, issued, win32Names,
                refreshable ? data ?? [] : null);
            if (worker && request.Kind == CacheKind.Tracked)
            {
                rebuild!.TrackedToken = token;
                // The worker has now independently read the current
                // index. Its ticket protects any borrowed owner subset.
                if (data != null && version.Id.Volume == watch.RootIdentity.Volume)
                    rebuild.Verified(tracked!.Count, final: true);
            }
            if (preload) StartPreload(token, pid, issued.Value);
            return new(token, data != null || listings != null, refs, data ?? listings ?? [], dirty,
                Job: data == null ? default : rebuild?.TakeSample(request.Kind, key) ?? default);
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
            // A queued index seed runs entirely in the daemon. Its time
            // belongs on the rebuild row, not a second client request.
            if (elapsed.TotalMilliseconds >= ActivityEntry.SlowMs && !(worker && request.Kind == CacheKind.Seed))
                Record(pid, request.Kind, elapsed, "slow request");
        }
    }

    private CacheReply QueueRebuild(int pid, CacheRequest request, string cause)
    {
        // Retire only reports whose interpretation actually changed.
        if (request.Kind == CacheKind.Tracked && statKey != PrimaryKey(request))
        {
            fills.Drop(CacheKind.Tracked);
            RevokePreloads("settings");
        }
        rebuild!.Queue(pid, request, cause);
        return rebuild.Bypass();
    }

    // Even a scoped trigger with no transfer can prepare the watch for
    // the next reader. All contributors start against this live snapshot.
    internal Guid BeginHandoff(int pid, CacheRequest request, FileIdentity attached)
    {
        try
        {
            var target = new RepositoryLayout(root, request.GitDir, request.CommonDir,
                request.IndexPath, request.Version.HashLength);
            if (request.Version.Id.Volume != attached.Volume ||
                target.IndexPath != IndexLock.DefaultIndex(root) ||
                target.IndexPath != Path.Combine(target.GitDir, "index")) return default;
            if (watch == null) StartWatching(target);
            if (layout != target || watch is not { HasJournal: true } || watch.RootIdentity != attached ||
                !ReadIndex(target, request.Version, out _)) return default;
            var key = PrimaryKey(request);
            SelectTracked(key);
            if (request.Handoff == default) return default;
            return fills.Begin(pid, CacheKind.Tracked, key, false,
                preload: request.Key[8] == 1, win32Names: request.Key[11] == 1, refresh: [], frame: true);
        }
        catch (Exception e) when (Unavailable(e))
        {
            Reset("cache read unavailable");
            return default;
        }
    }

    internal int ImportHandoff(int pid, Guid token, CacheRequest request, byte[] data,
        ReadOnlySpan<byte> pages = default)
    {
        if (!TrackedHandoff.CanShareListings(request)) pages = [];
        return ImportFrame(pid, token, request.Version, data, pages, out int added) == null ? added : 0;
    }

    internal string? ImportFrame(int pid, Guid token, IndexVersion original, byte[] data,
        ReadOnlySpan<byte> pages, out int added)
    {
        added = 0;
        try
        {
            if (rebuild is not { Active: true, Expired: false } job ||
                fills.Pending(pid, token) is not { Kind: CacheKind.Tracked, Frame: true } pending ||
                pending.Key != statKey || original != version) return "stale ticket";
            if (!job.StableRoot()) return "root changed";
            if (watch is not { HasJournal: true } || layout == null || tracked == null ||
                version.Id.Volume != watch.RootIdentity.Volume || !Drain(WatchRead.Publish, pid))
                return "watch unavailable";
            RevokeIfTicketLost(job);
            if (!job.StableRoot()) return "root changed";
            if (fills.TakePublication(pid, token, false, tracked, out var changes,
                    listings: !pages.IsEmpty) is not { } ticket || job.Expired) return "stale ticket";

            int before = tracked.Count;
            if (data.Length == 0)
            {
                if (!ReadIndex(layout, null, out _)) return "index unavailable";
            }
            else if (!PublishTracked(new(ticket, changes, data, [], true), out bool unavailable))
                return unavailable ? "index unavailable" : "invalid records";
            if (!job.StableRoot())
            {
                RevokeObservation();
                return "root changed";
            }
            if (!pages.IsEmpty && version == original)
                directories.PutListings(pages, changes.Paths, ticket.Start);
            added = Math.Max(0, tracked.Count - before);
            return null;
        }
        catch (Exception e) when (Unavailable(e))
        {
            Reset("cache fill unavailable");
            return "watch unavailable";
        }
        finally { fills.Cancel(pid, token); }
    }

    // A worker failure ends a producer, not a generation. Drain the same
    // monitor and transition the index exactly as for any other reader.
    // An unreadable index leaves checkIndex set and no usable ticket.
    internal bool ValidateRebuild()
    {
        try
        {
            if (watch == null || layout == null) return false;
            if (index == null)
            {
                // A queued seed may already be obsolete at its first
                // read. There is no generation to retain in that case.
                if (directories.Bytes == 0) RevokeObservation();
                return false;
            }
            if (!watch.StillWatchingOriginalPaths() || layout.IndexPath != IndexLock.DefaultIndex(root) ||
                rebuild?.RootChanged == true)
            {
                RevokeObservation();
                return false;
            }
            return Drain(WatchRead.Background) && ReadIndex(layout, null, out _);
        }
        catch (Exception e) when (Unavailable(e))
        {
            RevokeObservation();
            return false;
        }
    }

    internal void RevokeObservation() => Reset("background rebuild failed");

    internal void RetireWorker(int pid)
    {
        fills.Retire(pid);
        foreach (var (token, preload) in preloads)
            if (preload.Pid == pid) preloads.Remove(token);
    }

    internal void CancelFill(int pid, Guid token)
    {
        if (fills.Cancel(pid, token)) preloads.Remove(token);
    }

    public bool Publish(int pid, Guid token, byte[] data, byte[] extra, FillTiming timing = default,
        bool progress = false)
    {
        long publishing = Stopwatch.GetTimestamp();
        var pending = fills.Pending(pid, token);
        bool worker = rebuild?.Pid == pid;
        if (pending != null && (pending.Frame || pending.Kind is not (CacheKind.Tracked or CacheKind.Directory)) ||
            rebuild?.Active == true && (!worker || rebuild.Expired)) return false;
        // An external index on another volume would need a byte-for-byte
        // read for every batch. Decline the preview, keep the full ticket.
        if (progress)
        {
            if (!worker || rebuild!.Published || token == default || rebuild.TrackedToken != token)
                return false;
            if (pending == null)
            {
                rebuild.RevokeTracked(this, "ticket invalidated");
                return false;
            }
            // A helper may already have the owner's verified subset. Its
            // new ranges use the same original ticket and change history.
            if (watch == null || version.Id.Volume != watch.RootIdentity.Volume ||
                pending.Kind != CacheKind.Tracked ||
                extra.Length != 0 || data.Length is 0 or > CacheProtocol.ProgressLimit) return false;
        }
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
                fills.TakePublication(pid, token, progress, tracked, out var changes) is not { } ticket)
                return false;
            var (changed, delta, _) = changes;
            source = Source(ticket.Kind);
            if (ticket.Kind == CacheKind.Tracked)
            {
                if (worker && (rebuild!.Expired || !rebuild.StableRoot())) return false;
                reason = "tracked data rejected";
                int before = tracked?.Count ?? 0;
                // Dense revocations refer to the bitmap returned by Begin.
                if (tracked == null || statKey != ticket.Key ||
                    (extra.Length == 0 ? data.Length == 0 && !worker : !ticket.Hit))
                    return false;
                if (!PublishTracked(new(ticket, changes, data, extra, progress), out bool unavailable) ||
                    progress && !fills.Owns(pid, token))
                {
                    if (unavailable) reason = "index unavailable";
                    return false;
                }
                if (worker) rebuild!.WorkerApplied(before, tracked.Count, final: !progress,
                    preview: version.Id.Volume == watch!.RootIdentity.Volume);
                if (progress)
                {
                    // Intermediate batches authorize no directory handoff
                    // and never count as a complete worker publication.
                    accepted = true;
                    return true;
                }
                if (ticket.Preload && preloads.TryGetValue(token, out var preload) &&
                    preload.Revoked == null) preload.Published = true;
                // A skipped check may have lost its foreground proof to
                // an ID collision without leaving a path in the delta.
                emptyBaseline = worker && !rebuild!.WorkerIndexChanged && !ticket.Hit &&
                    tracked.Count == 0 && !changes.HasPaths &&
                    timing.ReusedChecks == 0;
                trackedPublishes++;
            }
            else
            {
                if (checkIndex ? !ReadIndex(layout, version, out _) : !CurrentIndex(layout))
                {
                    reason = "index unavailable";
                    return false;
                }
                reason = "directory data rejected";
                if (!DirectoryCache.Split(data, out var records, out var pages)) return false;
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
                if (!directories.Put(ticket.Key, records, delta)) return false;
                directories.PutListings(pages, delta, ticket.Start);
                if (worker) rebuild!.SampleDirectory = ticket.Key;
                else if (rebuild?.SampleDirectory == ticket.Key) rebuild.SampleDirectory = null;
                fills.PublishedDirectory(ticket);
                directoryPublishes++;
            }
            accepted = true;
            lastRejection = default;
            observedAt = DateTime.UtcNow;
            var elapsed = Stopwatch.GetElapsedTime(ticket.Start);
            if (!ticket.Hit || worker && ticket.Kind == CacheKind.Tracked ||
                elapsed.TotalMilliseconds >= ActivityEntry.SlowMs)
                Record(pid, ticket.Kind, elapsed, ticket.Hit ? "partial fill" : "cold fill",
                    timing, Stopwatch.GetElapsedTime(ticket.Start, publishing), ticket.ColdInFlight);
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
            if (!accepted)
            {
                // An early rejection may not have reached Take.
                if (!progress)
                {
                    if (pending != null) fills.Cancel(pid, token);
                    if (pending is { Preload: true } && preloads.TryGetValue(token, out var preload))
                        preload.Revoked ??= "rejected";
                }
                Rejected(pid, source, reason, dropped, pending, publishing, timing);
                if (worker && reason == "index unavailable" && rebuild!.TrackedToken == token)
                    rebuild.RevokeTracked(this, reason);
                else if (progress && !fills.Owns(pid, token))
                    rebuild!.RevokeTracked(this, "ticket invalidated");
            }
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
        if (rebuild != null) rebuild.SampleDirectory = null;
        RevokePreloads("rules");
        directories.Clear();
        rules.Clear();
        fills.Drop(CacheKind.Directory);
        fills.Drop(CacheKind.Listings);
    }

    private void Reset(string reason, GapContext? gap = null, int? cleanBefore = null)
    {
        rebuild?.ClearSample();
        rebuild?.ObservationLost();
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
        RevokePreloads("reset");
        DropDirectories();
        index = spare = null;
        tracked = null;
        statKey = null;
        emptyBaseline = checkIndex = false;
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
