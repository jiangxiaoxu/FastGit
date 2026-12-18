namespace FastGit;

internal sealed partial class Repository
{
    private readonly string? idleSetting = Environment.GetEnvironmentVariable("FASTGIT_IDLE_TIMEOUT_MS");
    private int lastIndexCount;
    private long openedAt, retryJournalAt, blockedAt;
    private bool warmJournal;

    public int IdleTimeoutMs => DaemonProcess.IdleTimeout(idleSetting,
        index?.Entries.Length ?? lastIndexCount);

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
    }

    // Only the service thread advances the journal or consumes the
    // directory queue. Every data kind sees the same invalidations.
    private enum WatchRead { Begin, Publish, Lookup, Writer, Prefetch, Background }

    private bool Drain(WatchRead phase)
    {
        if (watch == null) return false;
        if (!watch.HasJournal && Environment.TickCount64 - openedAt >= Observation.WatchOnlyLifetimeMs)
        {
            Reset("snapshot expired");
            return false;
        }

        bool probe = phase is WatchRead.Lookup or WatchRead.Writer;
        var changes = watch.Drain(Observe, !probe, tracked);
        if (changes.Deferred)
        {
            // Only a short probe may decline and leave the watch alive.
            // Every other caller needs either a complete drain or a reset.
            if (probe) deferredProbes++;
            else Reset("incomplete worktree check");
            return false;
        }
        if (changes.Lost)
        {
            // Retry once with a fresh journal cursor. If the volume keeps
            // falling behind, avoid opening the same blocked parent in a loop.
            if (watch.JournalBlocked)
            {
                long now = Environment.TickCount64;
                if (blockedAt != 0 && now - blockedAt < Observation.WatchOnlyLifetimeMs)
                    retryJournalAt = now + Observation.WatchOnlyLifetimeMs;
                blockedAt = now;
            }
            Lost(changes.Reason ?? "watcher overflow", changes.GapDetail, phase);
            return false;
        }
        ApplyChanges(changes);
        return true;

        void Observe(UInt128 id)
        {
            tracked?.Invalidate(id);
            fills.Observe(id);
        }
    }

    // The journal has already revoked affected file IDs. An index
    // notification alone requires a reread before publishing, but the
    // same on-disk version can still accept a fully observed walk.
    internal void ApplyChanges(Changes changes)
    {
        if (changes.Index) checkIndex = true;
        if (changes.Rules) DropDirectories();
        if (changes.Paths.Count > 0)
        {
            preload = default;
            tracked?.Invalidate(changes.Paths);
            fills.Observe(changes.Paths);
            if (changes.ListingWrite == null) directories.Invalidate(changes.Paths);
        }
    }

    private void Lost(string reason, string? detail, WatchRead phase)
    {
        lastGap = ActivityEntry.SafeReason(reason);
        lastGapDetail = ActivityEntry.SafeGapDetail(detail);
        lastGapPhase = phase.ToString().ToLowerInvariant();
        overflows++;
        Reset(lastGap ?? "watcher overflow");
        new ActivityEntry("gap", "watch", 0, lastGap ?? "watcher overflow")
        {
            Gap = lastGap, GapDetail = lastGapDetail, Gaps = 1
        }.Save(root);
    }

    // Rearm the watch while Git is doing the expensive part in its own
    // process. Collection does not certify any data or consume a change.
    public void CollectNotifications()
    {
        if (watch == null) return;
        try
        {
            coalescedEvents += watch.Collect();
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
