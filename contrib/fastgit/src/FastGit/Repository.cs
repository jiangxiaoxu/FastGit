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

    // Either reader can consume the index notification before the
    // background collector. Only an actual replacement or lost ticket
    // cancels the worker. An owner is always free to finish its command.
    private bool IndexReplaced() => layout != null && FileIdentity.At(layout.IndexPath) is { } current &&
        current != version.Id;

    // Resolve ownership before checking the index. RejectIndex itself can
    // clear a live ticket when it discovers a genuine replacement.
    private bool RevokeIfTicketLost(Service.Rebuild job)
    {
        if (job.Pid is not int worker || job.Published || fills.Owns(worker, job.TrackedToken)) return false;
        job.RevokeTracked(this, "ticket invalidated");
        return true;
    }

    private bool PreviewIndex(Service.Rebuild job, RepositoryLayout target, bool publishing = false)
    {
        // A recovered directory boundary also marks the index for a
        // reread. An off-pipe import can verify it just like a worker
        // publication. Never charge that read to a foreground preview.
        if (publishing && checkIndex ? ReadIndex(target, version, out _) : CurrentIndex(target)) return true;
        if (job.Pid is not int worker) job.WithdrawProgress("index unavailable");
        else if (!job.Published && (!fills.Owns(worker, job.TrackedToken) || checkIndex && IndexReplaced()))
            job.RevokeTracked(this, "index unavailable");
        return false;
    }

    // A preview cannot install a watch, reread an index or receive a pipe
    // publication ticket. A parallel reader can offer independent checks
    // under a new, service-owned observation window.
    internal CacheReply? BorrowProgress(int pid, CacheRequest request)
    {
        if (pid <= 0 || request.Kind != CacheKind.Tracked || request.Root != root ||
            rebuild is not { Active: true, Readable: true, Expired: false } job ||
            watch is not { HasJournal: true } ||
            layout == null || request.GitDir != layout.GitDir || request.CommonDir != layout.CommonDir ||
            request.IndexPath != layout.IndexPath || version.Id.Volume != watch.RootIdentity.Volume ||
            tracked is not { Count: > 0 } || statKey is not { } key || key != PrimaryKey(request)) return null;
        // The owner has already surrendered its one-shot ticket. Once
        // the helper starts, only its own live ticket or final publication
        // can support another preview.
        int? worker = job.Pid;
        if (worker == null && !job.OwnerPreview) return null;
        try
        {
            if (request.Version != version || checkIndex)
            {
                if (!job.Published && IndexReplaced())
                {
                    if (worker == null) job.WithdrawProgress("index unavailable");
                    else if (!RevokeIfTicketLost(job)) job.RevokeTracked(this, "index unavailable");
                }
                return null;
            }
            // A short read must defer to the worker if a complete drain
            // would be expensive. Never trust the event or an old snapshot.
            bool drained = Drain(WatchRead.Lookup, pid);
            if (RevokeIfTicketLost(job) || !drained || !PreviewIndex(job, layout) || !job.StableRoot()) return null;
            if (request.Key[11] != 1) tracked.RequireGitSpelling();
            if (tracked.Count == 0 || job.Expired) return null;
            var bitmap = tracked.Bitmap();
            job.OfferSupplement(fills, pid, request, key, bitmap, version.Entries - tracked.Count);
            // A slow copy or mapping can cross the job deadline even while
            // the younger fill ticket is live. Advance retires any offer.
            if (job.Expired) return null;
            trackedHits++;
            return new(default, true, watch.VolumeFormat == "ReFS", bitmap, [], Job: job.Job);
        }
        catch (Exception e) when (Unavailable(e))
        {
            Reset("cache read unavailable");
            job.RevokeTracked(this, "ticket invalidated");
            return null;
        }
    }

    // Called immediately after an accepted worker checkpoint. Its drain
    // has already removed intervening changes from this live snapshot.
    // Never reuse an earlier reader's bitmap or advance the fill ticket.
    internal byte[]? TakeProgressHints(int pid, Guid token) =>
        rebuild != null && rebuild.TakeProgressHint(pid, token, version) &&
        !checkIndex && watch is { HasJournal: true } && tracked is { Count: > 0 } &&
        fills.Owns(pid, token) ? tracked.Bitmap() : null;

    // Git also checks the actual direct queue after its native exclusions.
    // Only whole-tree readers offer a nonce. Never refresh a raw spelling.
    internal static bool CanRefreshTracked(CacheRequest request, int clean)
    {
        int entries = request.Version.Entries;
        return clean > 0 && clean <= entries / 16 && entries - clean >= 16 * 1024 &&
            CacheProtocol.HintBitmapSize(entries) != 0 && TrackedHandoff.CanSupplement(request) &&
            request.Key[4] == 1 && request.Key[9] == 0 && request.Key[11] == 0;
    }

    // Layout, index and stat-key transitions all retire this ticket.
    private CacheFills.Ticket? RefreshTicket(int pid, Guid token)
    {
        if (rebuild is not { Active: false } ||
            fills.Pending(pid, token) is not { Kind: CacheKind.Tracked, Hit: true, Preload: false,
                Win32Names: false, Refreshable: true } ticket || ticket.Key != statKey) return null;
        return ticket;
    }

    private TrackedCache? ProbeTracked(int pid) =>
        !checkIndex && tracked != null && watch is { HasJournal: true } &&
        version.Id.Volume == watch.RootIdentity.Volume &&
        Drain(WatchRead.Lookup, pid) && CurrentTrackedIndex() ? tracked : null;

    // A peer's completion is only a wakeup. Neither probe advances the
    // observation window. The final probe also retires any unused early work.
    internal byte[]? RefreshTracked(int pid, Guid token, bool early)
    {
        if (RefreshTicket(pid, token)?.TakeRefresh(early) != true) return null;
        try
        {
            if (ProbeTracked(pid) is not { } cache || !fills.Owns(pid, token)) return null;
            cache.RequireGitSpelling();
            return cache.Count > 0 ? cache.Bitmap() : null;
        }
        catch (Exception e) when (Unavailable(e))
        {
            Reset("cache read unavailable");
            return null;
        }
    }

    // Only an independently checked, positive batch can wake a peer.
    // Leave the original ticket intact for the complete final publication.
    internal bool TryCheckpoint(int pid, Guid token, byte[] data)
    {
        if (data.Length is 0 or > CacheProtocol.CheckpointLimit || data.Length % 20 != 0 ||
            RefreshTicket(pid, token) is not { Initial: { } initial } ticket) return false;
        ticket.Initial = null;
        try
        {
            if (ProbeTracked(pid) is not { } cache ||
                fills.CheckpointChanges(pid, token) is not { } changed) return false;
            int before = cache.Count;
            return fills.Owns(pid, token) &&
                cache.Apply(data, changed, progress: true, borrowed: initial) && cache.Count > before;
        }
        catch (Exception e) when (Unavailable(e))
        {
            Reset("cache fill unavailable");
            return false;
        }
    }

    // A supplement extends only the preview that issued it. The worker
    // retains its own ticket and its entire (usually longer) history.
    internal string? ImportSupplement(int pid, Guid token, IndexVersion original,
        byte[] borrowed, byte[] data, out int added)
    {
        added = 0;
        if (rebuild is not { Active: true, Published: false, Readable: true, Expired: false } job ||
            job.Pid == null && !job.OwnerPreview || !fills.Owns(pid, token)) return "stale ticket";
        try
        {
            if (!job.StableRoot()) return "root changed";
            if (watch is not { HasJournal: true } || layout == null || tracked == null ||
                version.Id.Volume != watch.RootIdentity.Volume || !Drain(WatchRead.Publish, pid))
            {
                job.RevokeTracked(this, "ticket invalidated");
                return "watch unavailable";
            }
            if (RevokeIfTicketLost(job)) return "stale ticket";
            if (version != original || !PreviewIndex(job, layout, publishing: true)) return "index unavailable";
            if (RevokeIfTicketLost(job)) return "stale ticket";
            if (!job.StableRoot()) return "root changed";
            if (fills.Take(pid, token, out var changed, out var delta) is not
                { Kind: CacheKind.Tracked, Hit: true, Preload: false } ticket || ticket.Key != statKey)
                return "stale ticket";
            int before = tracked.Count;
            if (job.Expired) return "stale ticket";
            if (!tracked.Apply(data, changed, delta, win32Names: ticket.Win32Names, progress: true,
                rebuilding: true, borrowed: borrowed)) return "invalid records";
            if (job.Expired)
            {
                job.WithdrawProgress();
                return "stale ticket";
            }
            added = Math.Max(0, tracked.Count - before);
            return null;
        }
        catch (Exception e) when (Unavailable(e))
        {
            Reset("cache fill unavailable");
            job.RevokeTracked(this, "ticket invalidated");
            return "watch unavailable";
        }
    }

    public CacheReply? Begin(int pid, CacheRequest request, bool worker = false)
    {
        long start = Stopwatch.GetTimestamp();
        long? issued = null;
        try
        {
            if (pid <= 0 || request.Root != root) return null;
            if (worker)
            {
                if (rebuild?.Accepts(pid, request) != true) return null;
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
                        int removed = tracked.RequireGitSpelling();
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
                    if (statKey != key)
                    {
                        if (tracked is { Count: > 0 })
                            Invalidation("tracked", "stat settings changed", tracked.Count, 0);
                        fills.Drop(CacheKind.Tracked);
                        RevokePreloads("settings");
                        emptyBaseline = false;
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
                        if (prior == default && (request.Key[0] & 0x80) != 0)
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
            bool refreshable = foreground && version.Id.Volume == watch.RootIdentity.Volume &&
                CanRefreshTracked(request, tracked!.Count);
            var token = fills.Begin(pid, request.Kind, key, data != null, preload, issued, win32Names,
                refreshable ? data : null);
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
        // An old reader must never publish into a replacement baseline.
        fills.Clear();
        RevokePreloads("reset");
        rebuild!.Queue(pid, request, cause);
        return rebuild.Bypass();
    }

    // The nonce crosses the process boundary, the actual observation
    // ticket stays here. An imported stat bitmap can be borrowed, but
    // neither a directory preload nor a writer hint is available yet.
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
            return fills.Begin(pid, CacheKind.Tracked, PrimaryKey(request), false,
                preload: request.Key[8] == 1, win32Names: request.Key[11] == 1);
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
        try
        {
            if (watch is not { HasJournal: true } || index == null || layout == null ||
                version != request.Version || !Drain(WatchRead.Publish, pid) ||
                fills.Take(pid, token, out var changed, out var delta) is not
                    { Kind: CacheKind.Tracked, Hit: false } ticket ||
                ticket.Key != PrimaryKey(request)) return 0;

            // Stat positions belong to the original, digest-checked
            // index. First revoke every observed ID and path. If Git
            // published an index, the ordinary transition then carries
            // forward only entries with equal persisted fields.
            TrackedCache? candidate = null;
            if (data.Length != 0)
            {
                candidate = new(index);
                if (!candidate.Apply(data, changed, delta, singleLink: !ticket.Preload,
                    win32Names: ticket.Win32Names)) return 0;
                if (candidate.Count != 0)
                {
                    tracked = candidate;
                    statKey = ticket.Key;
                    emptyBaseline = false;
                }
            }
            if (!ReadIndex(layout, null, out _) || rebuild?.StableRoot() != true)
            {
                Reset("background rebuild failed");
                return 0;
            }
            // A tracked-only helper cannot read these pages. They stay
            // behind the rebuild barrier, including the helper's final
            // drain. Never reinsert them across an index transition.
            if (!pages.IsEmpty && version == request.Version && TrackedHandoff.CanShareListings(request))
                directories.PutListings(pages, delta, ticket.Start);
            return candidate?.Count ?? 0;
        }
        catch (Exception e) when (Unavailable(e)) { Reset("cache fill unavailable"); return 0; }
        finally { fills.Cancel(pid, token); }
    }

    internal bool ValidateRebuild()
    {
        try
        {
            // A final drain also catches edits made while the directory
            // walk was running. ReadIndex retains only unchanged slots.
            // Where tracked certification is unavailable, retain the
            // independently verified index and the NTFS directory watch.
            return watch != null && layout != null && index != null &&
                (tracked != null || rebuild?.IndexOnly == true) &&
                Drain(WatchRead.Background) && ReadIndex(layout, null, out _);
        }
        catch (Exception e) when (Unavailable(e)) { return false; }
    }

    private bool CanRetainProgress() => watch is { HasJournal: true } &&
        version.Id.Volume == watch.RootIdentity.Volume && tracked is { Count: > 0 } &&
        rebuild?.StableRoot() == true;

    // The obsolete helper has stopped. Only its already accepted positive
    // stats can survive, never the rejected batch, preload or directory
    // pages. The normal live-index transition retires every old ticket
    // and remaps just the entries with identical persisted fields.
    internal bool RetainRebuildProgress(bool requireNewFile)
    {
        var previous = version;
        if (!CanRetainProgress() || !ValidateRebuild() || version == previous ||
            requireNewFile && version.Id == previous.Id || !CanRetainProgress()) return false;
        DropDirectories();
        return true;
    }

    internal bool RetainTimedOutProgress()
    {
        try
        {
            // Cancel only checks ownership and removes the original ticket.
            // Never read its expired history or accept another frame. There
            // is no index transition here to retire other tickets for us.
            if (rebuild?.Pid is not int worker || !fills.Cancel(worker, rebuild.TrackedToken)) return false;
            fills.Clear();
            RevokePreloads("reset");
            var previous = version;
            if (!CanRetainProgress() || !ValidateRebuild() || version != previous ||
                !CurrentTrackedIndex() || !CanRetainProgress()) return false;
            DropDirectories();
            emptyBaseline = false;
            return true;
        }
        catch (Exception e) when (Unavailable(e)) { return false; }
    }

    internal void RejectRebuild() => Reset("background rebuild failed");

    internal void CancelFill(int pid, Guid token)
    {
        if (!fills.Cancel(pid, token)) return;
        preloads.Remove(token);
        if (rebuild?.TrackedToken == token) rebuild.WithdrawProgress();
    }

    public bool Publish(int pid, Guid token, byte[] data, byte[] extra, FillTiming timing = default,
        bool progress = false)
    {
        long publishing = Stopwatch.GetTimestamp();
        var pending = fills.Pending(pid, token);
        bool worker = rebuild?.Pid == pid;
        if (rebuild?.Active == true && !worker) return false;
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
                fills.TakePublication(pid, token, progress, worker ? tracked : null, out var changes) is not { } ticket)
                return false;
            var (changed, delta, blocked) = changes;
            source = Source(ticket.Kind);
            if (checkIndex ? !ReadIndex(layout, version, out _) : !CurrentIndex(layout))
            {
                reason = "index unavailable";
                return false;
            }
            if (ticket.Kind == CacheKind.Tracked)
            {
                if (progress && rebuild!.Expired) return false;
                reason = "tracked data rejected";
                int before = tracked?.Count ?? 0;
                // Dense revocations refer to the bitmap returned by Begin.
                if (tracked == null || statKey != ticket.Key ||
                    (extra.Length == 0 ? data.Length == 0 && !worker : !ticket.Hit) ||
                    !tracked.Apply(data, changed, delta, extra, singleLink: !ticket.Preload,
                        win32Names: ticket.Win32Names, progress: progress, rebuilding: worker, blocked: blocked))
                    return false;
                // The worker deadline starts before its fill ticket. A
                // checkpoint crossing it disqualifies the whole preview.
                if (progress && rebuild!.Expired)
                {
                    rebuild.WithdrawProgress();
                    reason = "stale fill";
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
                if (worker) rebuild!.Published = true;
                // A skipped check may have lost its foreground proof to
                // an ID collision without leaving a path in the delta.
                emptyBaseline = worker && !ticket.Hit && tracked.Count == 0 && !changes.HasPaths &&
                    timing.ReusedChecks == 0;
                trackedPublishes++;
            }
            else
            {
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
                    if (rebuild?.TrackedToken == token) rebuild.WithdrawProgress();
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
    }

    private void Reset(string reason, GapContext? gap = null, int? cleanBefore = null)
    {
        rebuild?.ClearSample();
        rebuild?.WithdrawProgress();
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
