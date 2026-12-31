using System.Text.Json;
using System.Text.Json.Serialization;

namespace FastGit;

// Local diagnostics must never copy argv, paths, environment values,
// command output or exception messages into a persistent log.
internal sealed class ActivityEntry(string kind, string command,
    double elapsedMs, string reason)
{
    internal const int SlowMs = 500;
    public string Kind { get; } = kind is "cache" or "gap" or "lock" or "usn" or
        "invalidate" or "reject" or "bypass" or "rebuild" or "foreground" or "service" ? kind : "other";
    public string Command { get; } = kind is "lock" or "foreground" ? SafeCommand(command) :
        IsDataCommand(command) && (kind != "usn" || command == "watch") ? command : "other";
    public double ElapsedMs { get; } = elapsedMs;
    public double? GitMs { get; private set; }
    public double? FastGitMs { get; private set; }
    public double? FastGitClientMs { get; private set; }
    public double? FastGitTransferMs { get; private set; }
    public double? FastGitPublishMs { get; private set; }
    public int? PathspecItems { get; private set; }
    public string? PathspecKind { get; private set; }
    public string? TrackedMode { get; private set; }
    public int? TrackedHits { get; internal set; }
    public int? TrackedChecked { get; internal set; }
    public int? TrackedSkipped { get; private set; }
    public int? TrackedVerifySkipped { get; private set; }
    public string? DirectoryRestore { get; private set; }
    public string? DirectoryQuery { get; private set; }
    public string? DirectoryDisplay { get; private set; }
    public string? DirectoryFallback { get; private set; }
    public bool? DirectoryPrefix { get; private set; }
    public bool? DirectoryWritable { get; private set; }
    public bool? DirectoryUntracked { get; private set; }
    public double? DirectoryPrepareMs { get; private set; }
    public double? DirectoryPrefetchMs { get; private set; }
    public double? DirectoryWalkMs { get; private set; }
    public double? DirectoryHooksMs { get; private set; }
    public double? DirectoryEncodeMs { get; private set; }
    public double? UntrackedVerifyMs { get; private set; }
    public double? UntrackedEncodeMs { get; private set; }
    public int? UntrackedVerified { get; private set; }
    public int? UntrackedEncoded { get; private set; }
    public int? UntrackedCopied { get; private set; }
    public int? DirectoriesVisited { get; internal set; }
    public int? DirectoriesReused { get; private set; }
    public int? ChecksReused { get; private set; }
    public int? ListingsAvailable { get; private set; }
    public int? ListingsReused { get; private set; }
    public string? ListingsDetail { get; private set; }
    public int? ListingsCovered { get; private set; }
    public int? ListingsScopes { get; private set; }
    public int? ListingsInvalidated { get; private set; }
    public int? ListingsExpired { get; private set; }
    public int? ListingsRechecked { get; private set; }
    public bool? Preloaded { get; private set; }
    public int? Prefetched { get; private set; }
    public int? PrefetchUnused { get; private set; }
    public string? PrefetchDetail { get; private set; }
    public int? PrefetchCandidates { get; private set; }
    public int? PrefetchPlanned { get; private set; }
    public int? PrefetchAttempted { get; private set; }
    public int? PrefetchAccepted { get; private set; }
    public int? PrefetchSkipped { get; private set; }
    public int? PrefetchExpired { get; private set; }
    public int? PrefetchRechecked { get; private set; }
    public int? PrefetchCovered { get; private set; }
    public int? PrefetchScopes { get; private set; }
    public int? PrefetchInvalidated { get; private set; }
    public string? PrefetchStage { get; private set; }
    public int? UntrackedCandidates { get; private set; }
    public int? UntrackedHits { get; private set; }
    public int? UntrackedNodes { get; private set; }
    public string Reason { get; } = (kind == "usn" ? SafeUsnReason(reason) : SafeReason(reason)) ?? "other";
    public DateTime TimeUtc { get; init; } = DateTime.UtcNow;
    public int Pid { get; } = Environment.ProcessId;
    public int? SessionId { get; } = Service.SessionId;
    public string Version =>
        typeof(Program).Assembly.GetName().Version!.ToString(3);

    // Multiple data requests can originate in the same Git process.
    public int? ClientPid { get; init; }
    public int? ClientSessionId { get; init; }
    public long? RebuildId { get; init; }
    public string? Trigger { get; init => field = SafeTrigger(value); }
    public string? TriggerKind { get; init => field = SafeTriggerKind(value); }
    public string? TriggerPlan { get; init => field = SafeTriggerPlan(value); }
    public string? TriggerCommand { get; init => field = SafeTriggerCommand(value); }
    public int? TriggerPid { get; init; }
    public int? WorkerPid { get; init; }
    public int? OwnerExitCode { get; init; }
    public int? WorkerExitCode { get; init; }
    public int? ProgressBatches { get; init; }
    public int? HandoffEntries { get; init; }
    public int? ForegroundOffers { get; init; }
    public int? ForegroundBatches { get; init; }
    public int? ForegroundVerified { get; init; }
    public int? ForegroundRejected { get; init; }
    public string? ForegroundRejectReason { get; init => field = SafeForegroundRejectReason(value); }
    public int? WorkerVerified { get; init; }
    public double? FirstVerifiedMs { get; init; }
    public long? ServiceId { get; init; }
    public long? SystemUptimeMs { get; init; }
    public string? JobObject { get; init => field = SafeJobObject(value); }
    public string? ServiceDetail { get; init => field = SafeServiceDetail(value); }
    public string? RebuildDetail { get; init => field = SafeRebuildDetail(value); }
    public double? StartupMs { get; init; }
    public double? WorkerMs { get; init; }
    public double? ValidationMs { get; init; }
    public int? CleanEntries { get; init; }
    public int? DirectoryViews { get; init; }
    public double? CacheBeginMs { get; init; }
    public double? CachePublishMs { get; init; }
    public double? MainThreadCpuMs { get; init; }
    public int? TrackedLateHits { get; init; }
    public int? DirectoryOpenWarnings { get; init; }
    public double? DirectoryWarningMs { get; init; }
    public int? PreloadLstat { get; init; }
    public double? PreloadMs { get; init; }
    public string? PreloadRoute { get; init => field = SafePreloadRoute(value); }
    public int? LimitedScans { get; init; }
    public int? RefreshLstat { get; init; }
    public bool? DirectoryHit { get; init; }
    public long? SampleDrops { get; internal set; }
    public string? Gap { get; init => field = SafeReason(value); }
    public string? GapDetail { get; init => field = SafeGapDetail(value); }
    public string? BoundaryDetail { get; init => field = SafeBoundaryDetail(value); }
    public string? DeleteStage { get; init => field = SafeDeleteStage(value); }
    public int? DeleteFiles { get; init; }
    public int? DeletePending { get; init; }
    public int? DeleteReused { get; init; }
    public int? DeleteAttempts { get; init; }
    public long? DeleteRetainedBytes { get; init; }
    public long? DeleteLookbackBytes { get; init; }
    public long? DeleteReadBytes { get; init; }
    public string? GapPhase { get; init; }
    public int? MixedParents { get; init; }
    public int? ScopedParents { get; init; }
    public long? UsnStart { get; init; }
    public long? UsnEnd { get; init; }
    public long? UsnFirst { get; init; }
    public long? UsnCursorAgeMs { get; init; }
    public int? QueuedWorktreePaths { get; init; }
    public int? QueuedIndexPaths { get; init; }
    public double? UsnReadMs { get; init; }
    public double? UsnResolveMs { get; init; }
    public int? UsnPages { get; init; }
    public int? UsnRecords { get; init; }
    public int? UsnParents { get; init; }
    public int? UsnLookups { get; init; }
    public int? UsnOutsideHits { get; init; }
    public int? UsnBudgetMs { get; init; }
    public string? UsnTimeoutStage { get; init => field = SafeTimeoutStage(value); }
    public int? ColdInFlight { get; init; }
    public string? PreloadDetail { get; init => field = SafePreloadDetail(value); }
    public double? QueueMs { get; init; }
    public int? IndexEntries { get; init; }
    public long? Gaps { get; init; }
    public bool? Journal { get; init; }
    public long? Generation { get; init; }
    public int? ChangedPaths { get; init; }
    public int? InvalidatedEntries { get; init; }
    public int? DirtyViews { get; init; }
    public int? DroppedViews { get; init; }
    public long? QueueDrops { get; internal set; }

    internal void RequestTime()
    {
        GitMs = 0;
        FastGitMs = ElapsedMs;
    }

    internal void FillTime(FillTiming timing, TimeSpan beforePublish)
    {
        // The ticket spans the response to Begin, local work, the return trip
        // and the final validation. Keep transmit and scheduling delays out
        // of the measured Git walk. Unknown timings stay absent in the log.
        bool measured = timing.ClientNs != 0 && timing.GitNs <= timing.ClientNs &&
            beforePublish.Ticks >= 0 && timing.ClientNs <= (ulong)beforePublish.Ticks * 100;
        if (Command == "directory") DirectoryWork(timing, measured ? timing.ClientNs : null);
        else if (Command == "tracked") TrackedWork(timing);
        if (!measured) return;

        // Round boundaries once, then subtract in hundredths of a millisecond.
        // Both subtotals must still add up in the serialized event.
        long total = (long)Math.Round(ElapsedMs * 100);
        long before = (long)Math.Round(beforePublish.TotalMilliseconds * 100);
        long client = (long)Math.Round(timing.ClientNs / 10_000d);
        long git = (long)Math.Round(timing.GitNs / 10_000d);
        if (before > total || client > before) return;
        GitMs = git / 100d;
        FastGitMs = (total - git) / 100d;
        FastGitClientMs = (client - git) / 100d;
        FastGitTransferMs = (before - client) / 100d;
        FastGitPublishMs = (total - before) / 100d;
    }

    private void TrackedWork(in FillTiming work)
    {
        if (work.Checked < 0 || work.Reused < 0) return;
        TrackedMode = work.Mode switch
        {
            FillMode.Serial => "serial",
            FillMode.Direct => "direct",
            FillMode.FsCache => "fscache",
            _ => null
        };
        if (TrackedMode == null) return;
        TrackedHits = work.Reused;
        TrackedChecked = work.Checked;
        if (WorkerPid > 0 && work.ReusedChecks > 0)
        {
            if (work.Mode == FillMode.Direct) TrackedSkipped = work.ReusedChecks;
            else if (work.Mode == FillMode.FsCache && work.ReusedChecks <= work.Checked)
                TrackedVerifySkipped = work.ReusedChecks;
        }
        if (work.PathspecItems >= 0) PathspecItems = work.PathspecItems;
    }

    internal void DescribePathspec(int items, FillQuery query)
    {
        if (items < 0) return;
        PathspecItems = items;
        PathspecKind = items == 0 ? "none" :
            query.HasFlag(FillQuery.Exotic) ? "other" :
            query.HasFlag(FillQuery.Exclude) ? "exclude" :
            query.HasFlag(FillQuery.ICase) ? "icase" :
            query.HasFlag(FillQuery.Glob) ? "glob" :
            query.HasFlag(FillQuery.Literal) ? "literal" : "plain";
    }

    // A foreground row retains the counters from the entire command. Its
    // directory query may have bypassed the cache before any timed work.
    internal void DirectoryWork(in FillTiming work, ulong? limitNs)
    {
        var query = work.Query;
        var flags = work.Flags;
        if (query.HasFlag(FillQuery.Present) && (uint)query < 2 * (uint)FillQuery.Killed)
        {
            DirectoryQuery = query.HasFlag(FillQuery.Listing) ? "ls-files" : "status";
            DirectoryDisplay = query.HasFlag(FillQuery.Killed) ? "killed" :
                query.HasFlag(FillQuery.Matching) ? "matching" :
                query.HasFlag(FillQuery.Ignored) ? "ignored" :
                query.HasFlag(FillQuery.Collapsed) ? "normal" : "all";
            DirectoryPrefix = query.HasFlag(FillQuery.Prefix);
            DirectoryWritable = query.HasFlag(FillQuery.Writable);
            DirectoryUntracked = query.HasFlag(FillQuery.HasUntracked);
            if ((uint)work.Fallback - 1 < FallbackNames.Length)
                DirectoryFallback = FallbackNames[(int)work.Fallback - 1];
            DescribePathspec(work.PathspecItems, query);
            DirectoryStages(work, limitNs);
            // A native walk during a rebuild can prefetch without a cache ticket.
            if (Kind == "foreground") PrefetchWork(work);
            if ((flags & (FillFlags.Prepare | FillFlags.Walk)) == 0) return;
        }
        else if (query != default || Kind == "foreground") return;

        DirectoryRestore = work.Mode switch
        {
            FillMode.Cold => "cold",
            FillMode.Restored => "restored",
            FillMode.Partial => "partial",
            FillMode.Scope => "scope",
            FillMode.Untracked => "untracked",
            FillMode.Nested => "nested",
            FillMode.Invalid => "invalid",
            _ => null
        };
        if (DirectoryRestore == null) return;
        if (query == default && work.PathspecItems >= 0) PathspecItems = work.PathspecItems;
        if (Kind != "foreground")
        {
            if (work.Checked >= 0) DirectoriesVisited = work.Checked;
            PrefetchWork(work);
        }
        if (flags.HasFlag(FillFlags.Listings))
        {
            // A check-only walk can reopen the same page for a full walk.
            if (work.Reused > 0 && work.ReusedChecks >= 0)
            {
                ListingsAvailable = work.Reused;
                ListingsReused = work.ReusedChecks;
                if (work.ListingsCovered >= 0 && work.ListingsCovered <= work.Reused &&
                    work.ListingsInvalidated >= 0 && work.ListingsInvalidated <= work.ListingsScopes &&
                    work.ListingsExpired >= 0)
                {
                    ListingsCovered = work.ListingsCovered;
                    ListingsScopes = work.ListingsScopes;
                    ListingsInvalidated = work.ListingsInvalidated;
                    ListingsExpired = work.ListingsExpired;
                    if (work.ListingsRechecked >= 0) ListingsRechecked = work.ListingsRechecked;
                }
                // The borrowed listings and the parallel prefetch have
                // independent watches and can respond differently.
                if (flags.HasFlag(FillFlags.ListingsChanged))
                {
                    bool scoped = flags.HasFlag(FillFlags.ListingsScoped) && work.ReusedChecks > 0;
                    ListingsDetail = flags.HasFlag(FillFlags.ListingsRetry)
                        ? scoped ? "scoped reuse and retry" : "retry"
                        : scoped ? "scoped reuse" : "changed";
                }
                DirectoriesReused = ChecksReused = 0;
            }
        }
        else
        {
            if (work.Reused >= 0) DirectoriesReused = work.Reused;
            if (work.ReusedChecks >= 0 && work.ReusedChecks <= work.Reused)
                ChecksReused = work.ReusedChecks;
        }
        Preloaded = flags.HasFlag(FillFlags.Preloaded);
        if (flags.HasFlag(FillFlags.Untracked))
        {
            if (work.UntrackedCandidates >= 0) UntrackedCandidates = work.UntrackedCandidates;
            if (work.UntrackedHits >= 0) UntrackedHits = work.UntrackedHits;
            if (flags.HasFlag(FillFlags.NativeUntracked) && work.UntrackedNodes >= 0)
                UntrackedNodes = work.UntrackedNodes;
        }
    }

    private void PrefetchWork(in FillTiming work)
    {
        var flags = work.Flags;
        // Starting the watch can fail before any counts are available.
        if (flags.HasFlag(FillFlags.PrefetchError)) PrefetchDetail = "watch error";
        else if (flags.HasFlag(FillFlags.PrefetchChanged))
            PrefetchDetail = flags.HasFlag(FillFlags.PrefetchScoped) ? "scoped change" : "changed";
        if (!flags.HasFlag(FillFlags.Prefetch) || work.Prefetched < 0) return;
        Prefetched = work.Prefetched;
        if (work.PrefetchUnused < 0 || work.PrefetchUnused > work.Prefetched) return;
        PrefetchUnused = work.PrefetchUnused;

        // A retry belongs to the same walk. Rejected opens can repeat
        // for a single listing, so they are not a subset of unique pages.
        if (work.PrefetchPlanned <= 0 || work.PrefetchPlanned > work.PrefetchCandidates ||
            work.PrefetchSkipped < 0 || work.PrefetchAttempted > work.PrefetchPlanned - work.PrefetchSkipped ||
            work.PrefetchAttempted < work.Prefetched || work.PrefetchAccepted > work.Prefetched ||
            work.PrefetchAccepted < work.Prefetched - work.PrefetchUnused ||
            work.PrefetchCovered < 0 || work.PrefetchCovered > work.PrefetchPlanned ||
            work.PrefetchInvalidated < 0 || work.PrefetchInvalidated > work.PrefetchScopes ||
            work.PrefetchExpired < 0 || (uint)work.PrefetchStage > 3) return;
        PrefetchCandidates = work.PrefetchCandidates;
        PrefetchPlanned = work.PrefetchPlanned;
        PrefetchAttempted = work.PrefetchAttempted;
        PrefetchAccepted = work.PrefetchAccepted;
        PrefetchSkipped = work.PrefetchSkipped;
        PrefetchExpired = work.PrefetchExpired;
        if (work.PrefetchRechecked >= 0) PrefetchRechecked = work.PrefetchRechecked;
        PrefetchCovered = work.PrefetchCovered;
        PrefetchScopes = work.PrefetchScopes;
        PrefetchInvalidated = work.PrefetchInvalidated;
        string? stage = work.PrefetchStage switch { 1 => "read", 2 => "accept", 3 => "borrow", _ => null };
        if (MatchesPrefetchStage(stage, work.PrefetchSkipped, work.Prefetched,
            work.PrefetchAccepted, work.PrefetchExpired)) PrefetchStage = stage;
    }

    private void DirectoryStages(in FillTiming work, ulong? limitNs)
    {
        var flags = work.Flags;
        double? Stage(FillFlags stage, ulong ns, ulong? parent = null) =>
            flags.HasFlag(stage) && ns <= limitNs && (parent == null || ns <= parent)
                ? Math.Round(ns / 1_000_000d, 3) : null;

        DirectoryPrepareMs = Stage(FillFlags.Prepare, work.PrepareNs);
        DirectoryWalkMs = Stage(FillFlags.Walk, work.GitNs);
        DirectoryHooksMs = Stage(FillFlags.Hooks, work.HooksNs);
        DirectoryEncodeMs = Stage(FillFlags.Encode, work.EncodeNs);

        // A nested stage is part of its parent, but may have completed
        // even if the enclosing operation was later abandoned.
        DirectoryPrefetchMs = Stage(FillFlags.Prefetch, work.PrefetchNs,
            flags.HasFlag(FillFlags.Prepare) ? work.PrepareNs : null);
        UntrackedVerifyMs = Stage(FillFlags.Verify, work.VerifyNs,
            flags.HasFlag(FillFlags.Prepare) ? work.PrepareNs : null);
        UntrackedEncodeMs = Stage(FillFlags.Write, work.WriteNs,
            flags.HasFlag(FillFlags.Encode) ? work.EncodeNs : null);
        if (flags.HasFlag(FillFlags.Verify) && work.VerifiedNodes >= 0)
            UntrackedVerified = work.VerifiedNodes;
        if (flags.HasFlag(FillFlags.Write) && work.EncodedNodes >= 0)
        {
            UntrackedEncoded = work.EncodedNodes;
            if (work.UntrackedCopied >= 0 && work.UntrackedCopied <= work.EncodedNodes)
                UntrackedCopied = work.UntrackedCopied;
        }
    }

    internal static bool IsDataCommand(string? command) =>
        command is "tracked" or "directory" or "index" or "watch" or "publish";

    internal static void Lock(string root, string command, long ms,
        long queueMs, bool timedOut, bool recovered)
    {
        if (!timedOut && !recovered && ms < SlowMs) return;
        string reason = timedOut ? "index lock timeout" :
            recovered ? "stale lock preserved" : "index lock wait";
        new ActivityEntry("lock", command, ms, reason)
        {
            QueueMs = queueMs
        }.Save(root);
    }

    internal bool Save(string root, FileIdentity? rootId = null)
    {
        try
        {
            byte[] line = JsonSerializer.SerializeToUtf8Bytes(this,
                ActivityJson.Default.ActivityEntry);
            return ActivityLog.Append(root, line, rootId);
        }
        catch (Exception) { return false; } // Do not disturb the original request.
    }

    internal static string SafeCommand(string command) => command switch
    {
        "status" or "ls-files" or "diff" or "diff-index" or "cat-file" or "rev-parse" or "show" or
        "diff-files" or "update-index" or "add" or "stage" or "rm" or
        "mv" or "commit" or "checkout" or "switch" or "merge" or
        "reset" or "read-tree" or "restore" or "cherry-pick" or
        "rebase" or "pull" or "am" or "revert" or "stash" or "apply" or
        "checkout-index" or "sparse-checkout" or "write-tree" or
        "merge-recursive" or "merge-recursive-ours" or "merge-recursive-theirs" or
        "merge-subtree" or "check-ignore" or "check-attr" or "lock"
            => command,
        _ => "other"
    };

    internal static string? SafeTimeoutStage(string? value) =>
        value is "pages" or "parents" or "history" or "boundaries" ? value : null;

    internal static string? SafeDirectoryQuery(string? value) =>
        value is "status" or "ls-files" ? value : null;

    internal static string? SafeDirectoryDisplay(string? value) =>
        value is "normal" or "all" or "ignored" or "matching" or "killed" ? value : null;

    internal static string? SafePathspecKind(string? value) =>
        value is "none" or "plain" or "literal" or "glob" or "icase" or "exclude" or "other" ? value : null;

    internal static string? SafeDirectoryRestore(string? value) => value is
        "cold" or "restored" or "partial" or "scope" or "untracked" or "nested" or "invalid" ? value : null;

    // In FillFallback order. Zero means that no fallback was observed.
    private static readonly string[] FallbackNames =
    [
        "cold", "dirty path", "display flags", "pathspec", "prefix", "borrowed", "untracked",
        "nested", "invalid", "rebuild", "unavailable", "unsafe", "unsupported"
    ];

    internal static string? SafeDirectoryFallback(string? value) =>
        FallbackNames.Contains(value) ? value : null;

    internal static string? SafePrefetchDetail(string? value) =>
        value is "changed" or "scoped change" or "watch error" ? value : null;

    internal static string? SafePrefetchStage(string? value) =>
        value is "read" or "accept" or "borrow" ? value : null;

    // A retry can skip work after the first pass rejected completed pages.
    // Both passes finish before Git can borrow a page or an exclude check.
    internal static bool MatchesPrefetchStage(string? stage, long skipped, long prefetched,
        long accepted, long expired) => stage switch
    {
        "read" => skipped > 0,
        "accept" => prefetched > accepted,
        "borrow" => skipped == 0 && prefetched == accepted,
        null => skipped == 0 && prefetched == accepted && expired == 0,
        _ => false
    };

    internal static string? SafeBoundaryDetail(string? value) => value is
        "capture" or "scope" or "ancestry" or "attributes" or "sequence" or "exterior" or
        "late link history" or "late link parent" or "late link identity" or "late link notifications" or
        "parent" or "gone" or "live" or "root" or "suffix" or "time limit" ? value : null;

    internal static string? SafeDeleteStage(string? value) => value is
        "capture" or "memory" or "replay" or "missing" or "window" or "read" or
        "mismatch" or "parent" or "suffix" or "timeout" or "verified" or "link replay" or
        "link missing" or "link window" or "link mismatch" or "link read" or
        "link timeout" or "link identity" or "link verified" or "index sampled" or "index named" ? value : null;

    internal static string? SafeUsnReason(string? value) => value is
        "requesting" or "ready" or "denied" or "failed" or "proven" ? value : null;

    internal static string? SafeForegroundRejectReason(string? value) => value is
        "capacity" or "transfer unavailable" or "no records" or "stale ticket" or
        "index unavailable" or "root changed" or "watch unavailable" or
        "invalid records" or "rebuild ended" ? value : null;

    internal static string? SafeListingsDetail(string? value) =>
        value is "changed" or "scoped reuse" or "retry" or "scoped reuse and retry" ? value : null;

    internal static string? SafeServiceDetail(string? value) =>
        value is "cold start" or "start" or "stop" or "detached" or "retire" or "error" or
            "temporary idle" ? value : null;

    internal static string? SafeJobObject(string? value) =>
        value is "none" or "member" or "kill on close" ? value : null;

    internal static string? SafeTriggerKind(string? value) =>
        value is "tracked" or "seed" or "manual" ? value : null;

    internal static string? SafeTriggerPlan(string? value) =>
        value is "tracked only" or "normal" or "all" or "index only" or "configured" ? value : null;

    internal static string? SafeTriggerCommand(string? value) =>
        ForegroundSamples.IsCommand(value) ? value : null;

    internal static string? SafeTrigger(string? value) => value is
        "cold start" or "cold cache" or "monitoring gap" or "stat settings changed" or
        "no clean entries" or "manual" or "idle timeout" or "cache cleared" or "snapshot expired"
            ? value : null;

    internal static string? SafeRebuildDetail(string? value) => value is
        "ready" or "index only" or "empty" or "directory only" or
        "stop" or "invalidate" or "superseded" or "root changed" or "worker timeout" or
        "owner timeout" or "launch" or "worker failed" or "no publication" or
        "validation" or "installation changed" or "index unavailable" or "ticket invalidated" or
        "error" ? value : null;

    internal static string? SafePreloadRoute(string? value) =>
        value is "direct" or "fscache" or "mixed" ? value : null;

    internal static string? SafePreloadDetail(string? value) => value is
        "unknown" or "client" or "generation" or "expired" or "pending" or "rules" or
        "index" or "reset" or "settings" or "rejected" or "worktree" ? value : null;

    internal static string? SafeGapDetail(string? detail) => detail switch
    {
        "journal cursor unavailable" or "journal query failed" or "journal changed" or
        "journal overrun" or "journal cursor mismatch" => detail,
        "directory casing" or "root deletion" or "mixed deletion" or
        "mixed parent count" or "mixed candidate" or "mixed origin" or "mixed capture" or
        "mixed overlap" or "mixed staged" or "mixed sibling" or "mixed suffix" or
        "incomplete deletion" or "unmatched deletion" or "unverified ignored root" or
        "relist unavailable" or "NTFS unlink unavailable" or
        "transient unsupported ID" or "transient mixed edits" or
        "transient missing link close" or "transient link change" or
        "transient directory move" or "transient unsafe directory" or
        "transient capture" or "transient boundary" or
        "transient directory limit" or "transient deletion unconfirmed" or
        "transient input unavailable" or "transient history mismatch" or
        "transient history window" or "transient time limit" or
        "transient suffix changed" or "late link history" or "late link parent" or
        "late link identity" or "late link notifications" or "late write capture" or
        "late write history" or "late write identity" or "late write confirmation" or
        "late write time limit" => detail,
        _ when DeferredDeletes.IsDetail(detail) => detail,
        _ => null
    };

    // Older logs and passive stats may include snapshot expiry details.
    internal static string? SafeRenewalBlocker(string? value) => value is
        "watch-only" or "rule" or "refs" or "index" or "index-lock" or
        "metadata" or "prefetch" or "ambiguous-usn" or "unmatched-usn" or
        "gap" or "index-identity" or "baseline" or "lfs" ? value : null;

    internal static string? SafeRenewalDetail(string? blocker, string? detail) =>
        blocker == "lfs" && detail is
            "storage location" or "unverified storage" or "object store" or
            "storage change" or "temporary directory" or "temporary name" or
            "temporary file limit" or "temporary notifications" or
            "temporary journal" or "temporary link" or "link evidence limit" or
            "incomplete temporary file" or "unfinished check" or "lost notifications"
            ? detail : null;

    // Full stats and logs copy fields from other versions verbatim.
    internal static bool IsSafeRenewalField(JsonElement entry, JsonProperty field)
    {
        if (field.NameEquals("renewalBlocker") || field.NameEquals("lastRenewalBlocker"))
            return field.Value.ValueKind == JsonValueKind.Null ||
                field.Value.ValueKind == JsonValueKind.String &&
                SafeRenewalBlocker(field.Value.GetString()) != null;
        string key;
        if (field.NameEquals("renewalDetail")) key = "renewalBlocker";
        else if (field.NameEquals("lastRenewalDetail")) key = "lastRenewalBlocker";
        else return true;
        return field.Value.ValueKind == JsonValueKind.Null ||
            field.Value.ValueKind == JsonValueKind.String &&
            entry.TryGetProperty(key, out var blocker) &&
            blocker.ValueKind == JsonValueKind.String &&
            SafeRenewalDetail(blocker.GetString(), field.Value.GetString()) != null;
    }

    internal static string? SafeReason(string? reason)
    {
        if (reason == null) return null;
        const string during = "working tree changed during query: ";
        if (reason.StartsWith(during, StringComparison.Ordinal))
            return reason.AsSpan(during.Length) switch
            {
                "index update" => "index changed during query",
                "reference or operation update" => "refs changed during query",
                "object database update" or "object store changed" => "objects changed during query",
                "multiple worktree links" or "unresolved worktree link" or
                "worktree links changed" or "snapshot expired" or
                "configuration or rule changed" => reason[during.Length..],
                _ => "worktree changed during query"
            };
        if (reason.StartsWith("Git metadata:", StringComparison.Ordinal))
            return "Git metadata changed";
        if (reason.StartsWith("Git environment changed.",
            StringComparison.Ordinal)) return "Git environment changed";
        if (reason.StartsWith("status requires the original environment.",
            StringComparison.Ordinal)) return "status environment changed";
        if (reason.StartsWith("USN parent open failed:",
            StringComparison.Ordinal) && int.TryParse(
                reason.AsSpan(reason.IndexOf(':') + 1), out int code))
            return $"USN parent open failed: {code}";
        return reason switch
        {
            "queued" or "started" or "stopped" or "completed" or "failed" or "cancelled" or
            "rebuild trigger" or "rebuild in progress" or "rebuild during command" or
            "after rebuild" or "slow command" or
            "activity queue full" or
            "cold fill" or "partial fill" or "stale fill" or "slow request" or
            "worktree change" or "index update" or "stat settings changed" or
            "tracked data rejected" or "directory data rejected" or "preload rejected" or
            "index unavailable" or "rule conflict" or "rule limit" or
            "repository layout changed" or "cache read unavailable" or
            "cache fill unavailable" or "writer check unavailable" or
            "worktree prefetch unavailable" or "incomplete worktree check" or
            "journal unavailable" or "volume mismatch" or "probe deferred" or
            "index lock wait" or "index lock timeout" or "stale lock preserved" or
            "worktree changed during query" or "Git metadata changed" or
            "index changed during query" or "refs changed during query" or
            "objects changed during query" or
            "Git environment changed" or "status environment changed" or
            "USN read failed" or "USN journal discontinuity" or
            "USN parent limit" or "USN invalid page" or
            "USN missing parent" or "USN time limit" or
            "USN parent path unavailable" or JournalFence.DeletedDirectory or
            "USN directory without matching notifications" or
            "external filter environment changed" or
            "clean filter requires the original Git invocation" or
            "clean filter requires original Git cache settings" or
            "query requires original Git configuration" or
            "initialized submodule" or "submodule changed during query" or
            "watcher overflow" or "watcher byte limit" or
            "watcher batch limit" or "invalid notification" or
            "snapshot expired" or
            "snapshot renewal unavailable" or "cache cleared" or "idle timeout" or
            "background notification read failed" or "background rebuild failed" or "pending path budget" or
            "multiple worktree links" or "unresolved worktree link" or
            "worktree links changed" or
            "modified path budget" or
            "baseline changed during scan" or
            "index changed during scan" or
            "directory identity changed" or "configuration or rule changed" or
            "Git metadata event" or "tracked path was a directory" or
            "index or reference needs full validation" or
            "unsupported output or arguments" or "refresh baseline changed" or
            "untracked status changed" or
            "configured pager" or "terminal column layout" or
            "special index entries" or "legacy FSMonitor setting" or "object store changed" or
            "Too many stat candidates for an incremental refresh." or
            "worktree path exceeds Git's path limit" or
            "really-refresh requires an index rewrite" or
            "missing or non-directory parent" or
            "native gitlink refresh" or "unsupported index.threads setting" or
            "Git output exceeds the reply limit" or
            "Too many tracked changes for tree scan." or
            "index differs from HEAD or HEAD unavailable" or
            "untracked scope requires full Git traversal" => reason,
            _ => "other"
        };
    }
}

[JsonSourceGenerationOptions(
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ActivityEntry))]
internal sealed partial class ActivityJson : JsonSerializerContext;
