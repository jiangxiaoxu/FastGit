namespace FastGit;

internal sealed partial class Repository
{
    private long openedAt, retryJournalAt, blockedAt;
    private bool warmJournal;

    public int IdleTimeoutMs { get; } = DaemonProcess.IdleTimeout(
        Environment.GetEnvironmentVariable("FASTGIT_IDLE_TIMEOUT_MS"));

    public bool IsAttached(FileIdentity rootId) => watch == null
        ? FileIdentity.At(root) == rootId
        : watch.RootIdentity == rootId && watch.StillWatchingOriginalPaths();

    public WaitHandle[]? WatchSignals =>
        watch is { CanCollect: true } ? watch.Signals : null;

    private void StartWatching(RepositoryLayout target)
    {
        bool useJournal = Environment.TickCount64 >= retryJournalAt;
        var initial = useJournal ? JournalFence.FindInitialUnlinks(target) : null;
        watch = new(target, useJournal, rules, initial);
        layout = target;
        openedAt = Environment.TickCount64;
        baselineStarts++;
        generation++;
        bypassed = default;
        lastRejection = default;
    }

    // Only the service thread advances the journal or consumes the
    // directory queue. Every data kind sees the same invalidations.
    private enum WatchRead { Begin, Publish, Lookup, Writer, Prefetch, Background }

    private bool Drain(WatchRead phase, int? pid = null) => Drain(phase, pid, null, out _);

    private bool Drain(WatchRead phase, int? pid, CacheRequest? reader, out byte[]? recheck)
    {
        recheck = null;
        if (watch == null) return false;
        if (!watch.HasJournal && Environment.TickCount64 - openedAt >= Observation.WatchOnlyLifetimeMs)
        {
            Reset("snapshot expired");
            return false;
        }

        bool probe = phase is WatchRead.Lookup or WatchRead.Writer;
        // The journal can withdraw IDs before returning any paths, even
        // for a write through a hard link outside this worktree.
        int cleanBefore = tracked?.Count ?? 0;
        // Begin has already matched the worktree and index layout. Keep
        // only IDs we actually withdraw from this reader's exact index.
        int bytes = cleanBefore > 0 && phase == WatchRead.Begin && rebuild is { Active: false } &&
            reader is { Kind: CacheKind.Tracked } && reader.Version == version &&
            watch.HasJournal && version.Id.Volume == watch.RootIdentity.Volume
            ? CacheProtocol.HintBitmapSize(version.Entries) : 0;
        List<int>? withdrawn = null;
        var changes = watch.Drain(Observe, !probe, tracked);
        if (changes.Outcome == DrainOutcome.Deferred)
        {
            // Only a short probe may decline and leave the watch alive.
            // Every other caller needs either a complete drain or a reset.
            if (probe)
            {
                deferredProbes++;
                BypassOnce(Bypass.Probe, "watch", "probe deferred");
            }
            else Reset("incomplete worktree check");
            return false;
        }
        if (changes.Outcome != DrainOutcome.Complete)
        {
            // Retry once with a fresh journal cursor. If the volume keeps
            // falling behind, avoid opening the same blocked parent in a loop.
            if (changes.Result.RetryLater)
            {
                long now = Environment.TickCount64;
                if (blockedAt != 0 && now - blockedAt < Observation.WatchOnlyLifetimeMs)
                    retryJournalAt = now + Observation.WatchOnlyLifetimeMs;
                blockedAt = now;
            }
            // A gap discards the whole snapshot. An alias write can still
            // leave a stale directory listing in Git's fallback. Ask just
            // this caller to stat these slots by name, never to skip them.
            if (withdrawn != null && !changes.Index && CurrentTrackedIndex())
            {
                recheck = new byte[bytes];
                foreach (int pos in withdrawn) recheck[pos >> 3] |= (byte)(1 << (pos & 7));
            }
            Lost(changes.Reason ?? "watcher overflow", changes.GapDetail, phase, cleanBefore,
                (changes.GapContext ?? new GapContext()) with { ClientPid = pid }, reader);
            return false;
        }
        bypassed &= ~Bypass.Probe;
        ApplyChanges(changes, cleanBefore);
        return true;

        void Observe(UInt128 id)
        {
            int pos = tracked?.Invalidate(id) ?? -1;
            if (pos >= 0 && bytes != 0) (withdrawn ??= []).Add(pos);
            fills.Observe(id);
        }
    }

    // The .git file may have been redirected in place. A failed probe
    // must neither reattach a different index nor interrupt Lost above.
    private bool CurrentTrackedIndex()
    {
        try
        {
            return !checkIndex && layout != null && watch?.StillWatchingOriginalPaths() == true &&
                layout.IndexPath == IndexLock.DefaultIndex(root) && CurrentIndex(layout);
        }
        catch (Exception e) when (Unavailable(e)) { return false; }
    }

    // The journal has already revoked affected file IDs. An index
    // notification alone requires a reread before publishing, but the
    // same on-disk version can still accept a fully observed walk.
    internal void ApplyChanges(Changes changes, int? cleanBefore = null)
    {
        int clean = cleanBefore ?? tracked?.Count ?? 0;
        int views = directories.Count, dirty = 0;
        if (changes.Index) checkIndex = true;
        if (changes.Rules) DropDirectories();
        if (changes.Paths.Count > 0)
        {
            emptyBaseline = false;
            RevokePreloads("worktree");
            tracked?.Invalidate(changes.Paths);
            fills.Observe(changes.Paths);
            if (changes.ListingWrite == null) dirty = directories.Invalidate(changes.Paths);
        }

        int removed = clean - (tracked?.Count ?? 0), dropped = views - directories.Count;
        if (removed > 0 || changes.Index) rebuild?.EvidenceChanged(tracked?.Count ?? 0);
        if (removed != 0 || dropped != 0 || dirty != 0 || changes.ScopedParents != 0 ||
            changes.Deletes != null)
            Invalidation("watch", changes.Rules ? "configuration or rule changed" : "worktree change",
                removed, dropped, changes.Paths.Count, dirty,
                scopedParents: changes.ScopedParents == 0 ? null : changes.ScopedParents,
                deletes: changes.Deletes);
    }

    private void Lost(string reason, string? detail, WatchRead phase, int? cleanBefore = null,
        GapContext? context = null, CacheRequest? reader = null)
    {
        lastGap = ActivityEntry.SafeReason(reason);
        lastGapDetail = ActivityEntry.SafeGapDetail(detail);
        lastBoundaryDetail = ActivityEntry.SafeBoundaryDetail(context?.BoundaryFailure?.Text());
        lastGapPhase = phase.ToString().ToLowerInvariant();
        overflows++;
        if (rebuild is { Active: false } && lastTracked is { } request)
            rebuild.QueueGap(context?.ClientPid ?? 0, request, reader);
        Reset(lastGap ?? "watcher overflow", context ?? new(), cleanBefore);
    }

    // Rearm the watch while Git is doing the expensive part in its own
    // process. Collection does not certify any data or consume a change.
    public void CollectNotifications()
    {
        if (watch == null) return;
        try
        {
            // The helper can lose its index before the first readable batch.
            FileIdentity? scanning = rebuild is { ScanningTracked: true } ? version.Id : null;
            coalescedEvents += watch.Collect(scanning, out bool replaced);
            if (replaced && rebuild != null && !RevokeIfTicketLost(rebuild))
            {
                // Recheck off the foreground pipe. A stat-only update
                // need not waste the remaining independent helper checks.
                if (!ValidateRebuild())
                    rebuild.RevokeTracked(this, "index unavailable");
                else if (rebuild.ScanningTracked && tracked is { Count: > 0 })
                    rebuild.Verified(tracked.Count, final: true);
            }
            warmJournal = true;
            backgroundBatches++;
        }
        catch (Exception e) when (Unavailable(e))
        {
            Lost("background notification read failed", null, WatchRead.Background);
        }
    }

    public bool CanWarm => warmJournal;

    public void Warm()
    {
        try { warmJournal = watch?.WarmJournal() == true; }
        catch (Exception e) when (Unavailable(e)) { warmJournal = false; }
    }
}
