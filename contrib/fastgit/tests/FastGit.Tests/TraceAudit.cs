#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace FastGit;

// Also loaded by PowerShell. Keep only counters, never argv, paths or output.
public sealed class TraceAudit
{
    public int Commands { get; private set; }
    public int Covered { get; private set; }
    public int RebuildBypasses { get; private set; }
    public int RebuildTransitions { get; private set; }
    public int RebuildPartials { get; private set; }
    public int Nonzero { get; private set; }
    public int Incomplete { get; private set; }
    public int Malformed { get; private set; }
    public int Violations { get; private set; }
    public string? FirstProblem { get; private set; }
    public int TrackedBatches { get; private set; }
    public int DirectoryBatches { get; private set; }
    public long TrackedHits { get; private set; }
    public long TrackedChecked { get; private set; }
    public long? TrackedLateHits { get; private set; }
    public long? CheckpointEntries { get; private set; }
    public long? CheckpointsReady { get; private set; }
    public long? TrackedRefreshAttempts { get; private set; }
    public long? TrackedRefreshes { get; private set; }
    public long? TrackedArmed { get; private set; }
    public long? TrackedReverseWorkers { get; private set; }
    public int LiteralDiffFiles { get; private set; }
    public int LiteralPreloads { get; private set; }
    public long? TrackedRecheckPaths { get; private set; }
    public long? TrackedRecheckLstat { get; private set; }
    public int SupplementBatches { get; private set; }
    public long SupplementEntries { get; private set; }
    public int PreloadRoutes { get; private set; }
    public int FsCacheRoutes { get; private set; }
    public int StalledRoutes { get; private set; }
    public int ScanBudgets { get; private set; }
    public int LimitedScans { get; private set; }
    public int PrefetchPlans { get; private set; }
    public long PrefetchOmitted { get; private set; }
    public long? PrefetchInitial { get; private set; }
    public long? PrefetchOverlapUs { get; private set; }
    public long? PrefetchTailUs { get; private set; }
    public int PrefetchWalks { get; private set; }
    public long PrefetchAttempted { get; private set; }
    public long Prefetched { get; private set; }
    public long PrefetchUnused { get; private set; }
    public long PrefetchCovered { get; private set; }
    public long PrefetchSkipped { get; private set; }
    public long PrefetchAccepted { get; private set; }
    public long PrefetchExpired { get; private set; }
    public long? PrefetchRechecked { get; private set; }
    public long? PrefetchChildProbes { get; private set; }
    public long PrefetchScopes { get; private set; }
    public long PrefetchInvalidated { get; private set; }
    public long PrefetchSubscopes { get; private set; }
    public int PrefetchReadFirst { get; private set; }
    public int PrefetchAcceptFirst { get; private set; }
    public int PrefetchBorrowFirst { get; private set; }
    public long StagedEntries { get; private set; }
    public long StagedListings { get; private set; }
    public long StagedListingBytes { get; private set; }
    public long DirectoryHits { get; private set; }
    public long DirectoryReused { get; private set; }
    public long? TrackedLookupsReused { get; private set; }
    public long? ListingTickets { get; private set; }
    public long? CheckpointListings { get; private set; }
    public long ListingsAvailable { get; private set; }
    public long ListingsReused { get; private set; }
    public long ListingScopes { get; private set; }
    public long ListingWatchChanges { get; private set; }
    public long ScopedListingOpens { get; private set; }
    public long ListingRetryCandidates { get; private set; }
    public int ListingWalks { get; private set; }
    public long ListingsCovered { get; private set; }
    public long ListingsExpired { get; private set; }
    public long? ListingsRechecked { get; private set; }
    public long? ListingsChildProbes { get; private set; }
    public long ListingInvalidated { get; private set; }
    public long ListingSubscopes { get; private set; }
    public int FileCopies { get; private set; }
    public long CopyBytes { get; private set; }
    public long ClonedBytes { get; private set; }
    public long IndexWrites { get; private set; }
    public int StatusCommands { get; private set; }
    public int StatusPrintedOnce { get; private set; }
    public int StatusWrites { get; private set; }
    public int AddCommands { get; private set; }
    public int AddWrites { get; private set; }
    public int ExitCode => Violations != 0 ? 1 :
        Covered == 0 || Incomplete != 0 || Malformed != 0 ? 2 : 0;

    // Each group is emitted by adjacent calls on the same thread. Other
    // threads and even child commands may interleave their own records.
    private sealed record Pending(int Repo, int Depth, string Next, long Value,
        string? Source = null, long? Preload = null, bool Optional = false, bool MayName = false);

    private sealed record PartialReply(int Repo, int Depth, long? Checked = null, bool Staged = false);

    private sealed class Walk
    {
        public int Repo;
        public bool Full, Scanned, Directories;
        public long? Paths, TrackedLookups;
        public long? Opens, ScopedOpens, Available, Scopes;
        public bool ListingTicket;
        public long? CheckpointListings;
        public PrefetchPass? Pass;
        public long Planned;
        public bool MissingPlan, Shallow;
        public long? Initial, OverlapUs, TailUs;
        public long? Attempted, Prefetched, Unused, PrefetchScopes, PrefetchScoped;
        public WatchReport? Prefetch, Listings;
    }

    private sealed class WatchReport
    {
        public long Covered, Skipped, Accepted, Expired, Invalidated, Stage;
        public long? Subscopes, Rechecked, ChildProbes;
    }

    private sealed class PrefetchPass
    {
        public long? Candidates, Previous, Planned, Granted, Workers;
    }

    // Progress belongs to one preload. A cold reader or a rebuild participant
    // can offer and consume batches without a dynamic route decision.
    private sealed class Preload
    {
        public int Repo, Probes;
        public bool? FsCache;
        public bool Entered, Armed, Checked, Refreshed;
        public long Pending, Checkpoint;
        public long? Late, Granted, Workers;
    }

    private sealed record Literals(int Repo, int Depth, long? Count)
    {
        public bool Entered, Left, Preloaded, Used, Broken;
    }

    private sealed class Sample
    {
        public readonly Dictionary<string, Pending> Pairs = new();
        public readonly Dictionary<string, PartialReply> Replies = new();
        public readonly Dictionary<(string, int), Walk> Walks = new();
        public readonly Dictionary<(string, int), Preload> Preloads = new();
        public int MaxDepth, ShallowLimit = int.MaxValue;
        public int Start, TrackedBatches, DirectoryBatches;
        public bool Partial, RebuildBypass, RebuildTransition, RebuildPartial;
        public (string Thread, int Repo, int Depth)? InlineOwner;
        public long Hits, Checked, Full, Reused;
        public long? LateHits, RecheckPaths, RecheckLstat;
        public long? CheckpointEntries, CheckpointsReady, TrackedRefreshAttempts, TrackedRefreshes;
        public long? TrackedArmed, TrackedReverseWorkers, TrackedLookupsReused;
        public long? ListingTickets, CheckpointListings;
        public Literals? Literal;
        public string? DiffThread;
        public int Names;
        public int SupplementBatches;
        public long SupplementEntries;
        public int PreloadRoutes, FsCacheRoutes, StalledRoutes, ScanBudgets, LimitedScans, PrefetchPlans;
        public long PrefetchOmitted;
        public long? PrefetchInitial, PrefetchOverlapUs, PrefetchTailUs;
        public int PrefetchWalks, PrefetchReadFirst, PrefetchAcceptFirst, PrefetchBorrowFirst;
        public long PrefetchAttempted, Prefetched, PrefetchUnused, PrefetchCovered, PrefetchSkipped;
        public long PrefetchAccepted, PrefetchExpired, PrefetchScopes, PrefetchInvalidated, PrefetchSubscopes;
        public long? PrefetchRechecked, ListingsRechecked;
        public long? PrefetchChildProbes, ListingsChildProbes;
        public long StagedEntries, StagedListings, StagedListingBytes;
        public long ListingsAvailable, ListingsReused;
        public long ListingScopes, ListingWatchChanges, ScopedListingOpens, ListingRetryCandidates;
        public int ListingWalks;
        public long ListingsCovered, ListingsExpired, ListingInvalidated, ListingSubscopes;
        public int Copies;
        public long CopyBytes, ClonedBytes;
        public int Writes, Prints;
        public string Command = "";
    }

    private readonly Dictionary<string, Sample> active = new();
    private int line;

    public static TraceAudit Read(IEnumerable<string> lines)
    {
        var audit = new TraceAudit();
        // PowerShell 7.2 lacks JsonDocumentOptions.AllowDuplicateProperties.
        // Check the flat event envelope before TryGetProperty can silently
        // select the last copy. Nested payloads are not audit inputs.
        var fields = new HashSet<string>(StringComparer.Ordinal);
        foreach (string text in lines)
        {
            audit.line++;
            if (string.IsNullOrWhiteSpace(text)) continue;
            try
            {
                using var json = JsonDocument.Parse(text);
                audit.Accept(json.RootElement, fields);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                // Escaped unpaired surrogates can fail only when decoded.
                audit.Invalid();
            }
        }
        foreach (var sample in audit.active.Values)
        {
            audit.Incomplete++;
            audit.FirstProblem ??= $"Line {sample.Start}: missing command exit";
        }
        audit.active.Clear();
        if (audit.Covered == 0)
            audit.FirstProblem ??= "No complete FastGit counters or rebuild markers";
        return audit;
    }

    private void Invalid()
    {
        Malformed++;
        FirstProblem ??= $"Line {line}: invalid Trace2 event";
        foreach (var sample in active.Values)
        {
            sample.Pairs.Clear();
            sample.Replies.Clear();
            if (sample.Literal is { Used: false } literal) literal.Broken = true;
        }
    }

    private void Check(bool valid, string rule)
    {
        if (valid) return;
        if (Violations++ == 0) FirstProblem = $"Line {line}: {rule}";
    }

    private static string Text(JsonElement item, string key) =>
        item.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String
            ? field.GetString()! : "";

    private static int Number(JsonElement item, string key) =>
        item.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.Number
            && field.TryGetInt32(out int n) ? n : -1;

    private static long? Count(JsonElement item) =>
        item.TryGetProperty("value", out var value) &&
        long.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long n) ? n : null;

    private void Accept(JsonElement item, HashSet<string> fields)
    {
        if (item.ValueKind != JsonValueKind.Object) { Invalid(); return; }
        fields.Clear();
        foreach (var property in item.EnumerateObject())
            if (!fields.Add(property.Name)) { Invalid(); return; }
        string kind = Text(item, "event"), sid = Text(item, "sid");
        if (sid.Length == 0 || kind.Length == 0) { Invalid(); return; }
        if (kind == "start")
        {
            if (active.ContainsKey(sid))
            {
                Incomplete++;
                FirstProblem ??= $"Line {line}: repeated command start";
            }
            active[sid] = new Sample { Start = line };
            return;
        }
        if (!active.TryGetValue(sid, out var sample))
        {
            if (kind is not ("exit" or "data" or "cmd_name" or "region_enter" or "region_leave"))
                return;
            Incomplete++;
            FirstProblem ??= $"Line {line}: missing command start";
            return;
        }
        if (kind == "exit")
        {
            active.Remove(sid);
            Finish(sample, Number(item, "code"));
            return;
        }
        string thread = Text(item, "thread"), category = Text(item, "category");
        string field = Text(item, "key");
        int depth = Number(item, "nesting"), repo = Number(item, "repo");
        // The EVENT nesting limit is fixed for the entire process. An empty
        // region can be shallow only if nothing deeper appears in this SID.
        if (kind is "region_enter" or "region_leave" or "data" or "data_json")
            sample.MaxDepth = Math.Max(sample.MaxDepth, depth);
        if (sample.Pairs.Remove(thread, out var prior) &&
            (kind != "data" || category != "fastgit" ||
             (prior.Next != field && !(prior.MayName && field == "tracked/by_name")) ||
             prior.Repo != repo || prior.Depth != depth))
        {
            if (!prior.Optional) sample.Partial = true;
            prior = null;
        }
        if (kind == "cmd_name")
        {
            string name = Text(item, "name");
            sample.Names++;
            if (name == "diff-files" && thread.Length != 0) sample.DiffThread = thread;
            sample.Command = name is "status" or "add" ? name : "";
            return;
        }

        // Older builds and ls-files also emit the producer alone. Only a
        // matching diff-files consumer establishes use of this bitmap.
        if (kind == "data" && category == "fastgit" && field == "pathspec/literals")
        {
            if (sample.DiffThread != null)
            {
                if (sample.Literal != null) sample.Literal.Broken = true;
                else sample.Literal = new(repo, depth, Count(item)) { Broken = thread != sample.DiffThread };
            }
            return;
        }
        if (sample.Literal is { Used: false } literal && thread == sample.DiffThread &&
            depth == literal.Depth && category == "index" && Text(item, "label") == "preload")
        {
            if (item.TryGetProperty("repo", out _)) literal.Broken = true;
            if (kind == "region_enter" && !literal.Entered) literal.Entered = true;
            else if (kind == "region_leave" && literal.Entered && !literal.Left) literal.Left = true;
            else literal.Broken = true;
        }

        // A partial reply can lead to a serial check at the current depth
        // or to the next index/preload. The publish region itself intervenes
        // between checked and supplement, but neither may escape that batch.
        if (sample.Replies.TryGetValue(thread, out var reply))
        {
            if (reply.Staged)
            {
                // An extra revocation bitmap would be reported immediately
                // after the publish. Supplements are positive records only.
                if (kind == "data" && category == "fastgit" && field == "tracked/revoked_bytes")
                {
                    if (repo != reply.Repo || depth != reply.Depth) sample.Partial = true;
                    else Check(false, "Rebuild supplement included revocations");
                }
                sample.Replies.Remove(thread);
            }
            else if ((kind == "region_leave" && depth < reply.Depth) ||
                (kind == "data" && category == "fastgit" && field is "tracked/published" or "tracked/handoff"))
                sample.Replies.Remove(thread);
            else if (kind == "region_enter" && depth == reply.Depth &&
                     category == "index" && Text(item, "label") == "preload")
            {
                if (reply.Checked == null) sample.Replies[thread] = reply with { Depth = depth + 1 };
                else sample.Replies.Remove(thread);
            }
        }
        if (kind == "data" && category == "index" && field == "write/cache_nr")
            sample.Writes++;
        if (kind == "region_enter" && category == "status" && Text(item, "label") == "print")
            sample.Prints++;
        // The decision and both region boundaries share a depth. Only
        // counters inside preload can disappear at the nesting limit.
        if (category == "index" && Text(item, "label") == "preload")
        {
            var scope = (thread, depth + 1);
            if (kind == "region_enter")
            {
                if (!sample.Preloads.TryGetValue(scope, out var preload))
                    sample.Preloads[scope] = preload = new();
                if (preload.Entered) sample.Partial = true;
                preload.Entered = true;
            }
            else if (kind == "region_leave")
            {
                if (!sample.Preloads.Remove(scope, out var preload) || !preload.Entered)
                    sample.Partial = true;
                else if (!preload.Checked && (preload.Workers != null || preload.FsCache != null))
                    sample.ShallowLimit = Math.Min(sample.ShallowLimit, depth);
            }
        }
        if (category == "fastgit" && Text(item, "label") == "directory-prefetch")
        {
            if (!sample.Walks.TryGetValue((thread, depth), out var owner) || owner.Repo != repo)
                sample.Partial = true;
            else if (kind == "region_enter" && owner.Pass == null)
                owner.Pass = new();
            else if (kind == "region_leave" && owner.Pass != null)
            {
                FinishPrefetch(sample, owner, owner.Pass, depth);
                owner.Pass = null;
            }
            else
                sample.Partial = true;
            return;
        }
        if (category == "dir" && Text(item, "label") == "read_directory")
        {
            // A region's direct data has one more nesting level.
            if (repo <= 0 || depth <= 0 || thread.Length == 0) { sample.Partial = true; return; }
            var scope = (thread, depth + 1);
            if (kind == "region_enter")
            {
                if (sample.Walks.ContainsKey(scope)) sample.Partial = true;
                sample.Walks[scope] = new Walk { Repo = repo };
            }
            else if (kind == "region_leave")
            {
                if (!sample.Walks.Remove(scope, out var finished) || finished.Repo != repo ||
                    finished.Pass != null || (finished.Planned > 0 && (finished.MissingPlan || finished.Attempted == null)) ||
                    (finished.Full && (!finished.Directories || finished.Paths == null)))
                    sample.Partial = true;
                else
                    FinishWalk(sample, finished);
            }
            return;
        }
        if (kind != "data" || category is not ("fastgit" or "read_directory")) return;
        if (category == "read_directory" &&
            field is not ("directories-visited" or "paths-visited")) return;
        bool watch = field is "directory/prefetch_scopes" or "directory/prefetch_scoped_used" or "directory/prefetch_unused"
            or "directory/prefetch_covered" or "directory/prefetch_skipped" or "directory/prefetch_accepted"
            or "directory/prefetch_expired" or "directory/prefetch_invalidated" or "directory/prefetch_stage"
            or "directory/prefetch_subscopes" or "directory/listings_covered" or "directory/listings_expired"
            or "directory/listings_invalidated" or "directory/listings_subscopes"
            or "directory/prefetch_rechecked" or "directory/listings_rechecked"
            or "directory/prefetch_child_probes" or "directory/listings_child_probes";
        // Historical traces named each of the two probes separately.
        if (field is "tracked/early_refresh" or "tracked/final_refresh") field = "tracked/refresh";
        if (category == "fastgit" && !watch && field is not ("rebuild_bypass" or "rebuild_transition" or "rebuild_partial"
            or "cow/bytes" or "cow/cloned"
            or "scan/requested_workers" or "scan/granted_workers" or "scan/contention"
            or "tracked/route_stalled" or "tracked/route_pending" or "tracked/route_parents" or "tracked/route_direct_us"
            or "tracked/route_fscache_us" or "tracked/route_fscache"
            or "tracked/hits" or "tracked/checked" or "tracked/supplement" or "tracked/late_hits"
            or "tracked/checkpoint_entries" or "tracked/checkpoint_ready" or "tracked/refresh" or "tracked/armed" or "tracked/workers"
            or "tracked/reverse_workers"
            or "pathspec/preload_literals" or "pathspec/diff_literals" or "directory/tracked_lookups_reused"
            or "tracked/recheck_paths" or "tracked/recheck_lstat"
            or "tracked/handoff" or "tracked/handoff_listings" or "tracked/handoff_listing_bytes"
            or "tracked/by_name" or "tracked/fscache" or "directory/hit"
            or "directory/listings_ticket" or "directory/listings_checkpoint"
            or "directory/listings_available" or "directory/listings_reused"
            or "directory/listings_scopes" or "directory/listings_changed"
            or "directory/listings_scoped_used" or "directory/listings_prefetch_retry"
            or "directory/prefetch_candidates" or "directory/prefetch_previous_permille"
            or "directory/prefetch_initial" or "directory/prefetch_overlap_us" or "directory/prefetch_tail_us"
            or "directory/prefetch_planned" or "directory/prefetch_workers" or "directory/prefetch_attempted"
            or "directory/prefetched" or "directory/reused" or "directory/checks")) return;
        bool invalidRepo = watch ? item.TryGetProperty("repo", out _) : field switch
        {
            "scan/requested_workers" or "scan/granted_workers" or "scan/contention" or
                "cow/bytes" or "cow/cloned" or "tracked/recheck_lstat" or "directory/reused" or "directory/checks" or
                "directory/listings_ticket" or "directory/listings_checkpoint" or
                "directory/listings_available" or "directory/listings_reused" or "directory/listings_scopes" or
                "directory/listings_changed" or "directory/listings_scoped_used" or
                "directory/listings_prefetch_retry" => item.TryGetProperty("repo", out _),
            // A later Begin includes the repo, while Publish omits it.
            "rebuild_transition" => repo <= 0 && item.TryGetProperty("repo", out _),
            _ => repo <= 0
        };
        if (depth <= 0 || thread.Length == 0 || invalidRepo)
        {
            sample.Partial = true;
            return;
        }
        if (Count(item) is not long n)
        {
            Invalid();
            return;
        }
        Counter(sample, thread, repo, depth, field, n, prior);
    }

    private void FinishPrefetch(Sample sample, Walk walk, PrefetchPass pass, int depth)
    {
        // Old versions report no plan. A shallow trace can omit all data
        // inside the region while still reporting attempts in the caller.
        if (pass.Planned is not long planned)
        {
            walk.MissingPlan = true;
            if (pass.Previous != null || pass.Granted != null ||
                (pass.Candidates == null) != (pass.Workers == null))
                sample.Partial = true;
            if (pass.Candidates == null)
            {
                walk.Shallow = true;
                sample.ShallowLimit = Math.Min(sample.ShallowLimit, depth);
            }
            return;
        }
        if (pass.Candidates is not long candidates || pass.Workers == null)
        {
            sample.Partial = true;
            return;
        }
        Check(planned > 0 && planned <= candidates, "Invalid directory prefetch plan");
        Check(pass.Granted == null || pass.Workers <= pass.Granted, "Prefetch workers exceed grant");
        if (planned <= 0 || planned > candidates) return;
        if (planned < candidates && pass.Previous == null) sample.Partial = true;
        walk.Planned += planned;
        sample.PrefetchPlans++;
        sample.PrefetchOmitted += candidates - planned;
    }

    // A policy reread can repeat without a watch failure. Preserve an
    // unreported counter separately from an observed zero, even across SIDs.
    private static long? SumOptional(long? total, long? value) =>
        value is long count ? (total ?? 0) + count : total;

    private void FinishWalk(Sample sample, Walk walk)
    {
        if (walk.Initial is long initial)
        {
            if (walk.OverlapUs == null || walk.TailUs == null ||
                walk.Prefetched == null || walk.Attempted == null)
                sample.Partial = true;
            else
            {
                Check(initial <= walk.Prefetched && walk.Prefetched <= walk.Attempted,
                    "Invalid progressive prefetch counts");
                sample.PrefetchInitial = SumOptional(sample.PrefetchInitial, initial);
                sample.PrefetchOverlapUs = SumOptional(sample.PrefetchOverlapUs, walk.OverlapUs);
                sample.PrefetchTailUs = SumOptional(sample.PrefetchTailUs, walk.TailUs);
            }
        }
        if (walk.ListingTicket)
        {
            if (walk.Opens == null || (walk.CheckpointListings != null &&
                (walk.Attempted == null || walk.Prefetched == null)))
                sample.Partial = true;
            // Pages can expire between a checkpoint and final acceptance.
            // They still count toward successful reads across all passes.
            else if (walk.CheckpointListings is long pages)
                Check(pages <= walk.Prefetched && walk.Prefetched <= walk.Attempted,
                    "Listing checkpoints exceed completed prefetch reads");
            sample.ListingTickets = SumOptional(sample.ListingTickets, 1);
            sample.CheckpointListings = SumOptional(sample.CheckpointListings, walk.CheckpointListings);
        }
        if (walk.TrackedLookups is long reused)
        {
            if (!walk.Directories || walk.Paths is not >= 0) sample.Partial = true;
            else Check(!walk.Full && reused > 0 && reused <= walk.Paths, "Invalid reused tracked lookups");
            sample.TrackedLookupsReused = SumOptional(sample.TrackedLookupsReused, reused);
        }
        // Older walks omit the entire report. Count the new metrics only
        // when their corresponding totals are available in this walk.
        if (walk.Listings is { } listings)
        {
            if (!walk.Scanned || walk.ScopedOpens == null || walk.Opens == null ||
                walk.Available is not long available || walk.Scopes is not long scopes ||
                listings.Subscopes is not long subscopes)
            {
                sample.Partial = true;
                return;
            }
            Check(available > 0 && listings.Covered <= available && (listings.Covered == 0 || subscopes > 0),
                "Invalid listing coverage");
            Check(listings.Invalidated <= scopes && subscopes <= scopes, "Invalid listing watch counts");
            sample.ListingWalks++;
            sample.ListingsCovered += listings.Covered;
            sample.ListingsExpired += listings.Expired;
            sample.ListingsRechecked = SumOptional(sample.ListingsRechecked, listings.Rechecked);
            sample.ListingsChildProbes = SumOptional(sample.ListingsChildProbes, listings.ChildProbes);
            sample.ListingInvalidated += listings.Invalidated;
            sample.ListingSubscopes += subscopes;
        }
        Check(walk.ScopedOpens is null or 0 || walk.Available > 0,
            "Scoped listing used without an available page");
        if (walk.ScopedOpens > 0 && (walk.Opens == null || walk.Scopes == null))
        {
            // An available page belongs to this walk, but its report
            // was cut short. Do not infer a zero total for the missing tail.
            sample.Partial = true;
            return;
        }
        Check(walk.ScopedOpens is null or 0 || (walk.ScopedOpens <= walk.Opens && walk.Scopes > 0),
            "Scoped listing opens exceed protected reuse");
        if (walk.Prefetch is not { } prefetch) return;
        if (walk.Attempted is not long attempted || walk.Prefetched is not long done ||
            walk.Unused is not long unused || walk.PrefetchScopes is not long watches ||
            walk.PrefetchScoped is not long scoped || prefetch.Subscopes is not long children ||
            (!walk.Shallow && walk.Planned == 0))
        {
            sample.Partial = true;
            return;
        }
        if (!walk.Shallow)
        {
            Check(prefetch.Covered <= walk.Planned, "Prefetch coverage exceeds plans");
            Check(prefetch.Skipped <= walk.Planned - attempted, "Prefetch attempts and skips exceed plans");
        }
        Check(done <= attempted && prefetch.Accepted <= done, "Invalid prefetch acceptance");
        Check(unused <= done && done - unused <= prefetch.Accepted, "Prefetch use exceeds acceptance");
        Check(scoped == 0 || (watches > 0 && scoped <= done - unused), "Invalid scoped prefetch use");
        Check(prefetch.Invalidated <= watches && children <= watches && (prefetch.Covered == 0 || children > 0),
            "Invalid prefetch watch counts");
        // An accept failure can precede skips in a retry. Both reads finish
        // before borrowing, where even a .gitignore probe can fail without
        // an expired open. A tree-wide rejection needs no branch failure.
        Check(prefetch.Stage switch
        {
            0 => prefetch.Skipped == 0 && done == prefetch.Accepted && prefetch.Expired == 0,
            1 => prefetch.Skipped > 0,
            2 => done > prefetch.Accepted,
            3 => prefetch.Skipped == 0 && done == prefetch.Accepted,
            _ => false
        }, "Invalid first prefetch rejection stage");
        sample.PrefetchWalks++;
        sample.PrefetchAttempted += attempted;
        sample.Prefetched += done;
        sample.PrefetchUnused += unused;
        sample.PrefetchCovered += prefetch.Covered;
        sample.PrefetchSkipped += prefetch.Skipped;
        sample.PrefetchAccepted += prefetch.Accepted;
        sample.PrefetchExpired += prefetch.Expired;
        sample.PrefetchRechecked = SumOptional(sample.PrefetchRechecked, prefetch.Rechecked);
        sample.PrefetchChildProbes = SumOptional(sample.PrefetchChildProbes, prefetch.ChildProbes);
        sample.PrefetchScopes += watches;
        sample.PrefetchInvalidated += prefetch.Invalidated;
        sample.PrefetchSubscopes += children;
        if (prefetch.Stage == 1) sample.PrefetchReadFirst++;
        if (prefetch.Stage == 2) sample.PrefetchAcceptFirst++;
        if (prefetch.Stage == 3) sample.PrefetchBorrowFirst++;
    }

    private void Counter(Sample sample, string thread, int repo, int depth,
        string field, long n, Pending? prior)
    {
        const int limit = 64 * 1024 * 1024;
        if (field == "rebuild_bypass")
        {
            // A command-level fallback is observable without a cache batch.
            Check(n == 1, "Invalid rebuild bypass");
            sample.RebuildBypass |= n == 1;
            return;
        }
        if (field == "rebuild_transition")
        {
            Check(n == 1, "Invalid rebuild transition");
            sample.RebuildTransition |= n == 1;
            return;
        }
        if (field == "rebuild_partial")
        {
            // Receiving verified positions does not imply a pathspec matched any.
            Check(n == 1, "Invalid partial rebuild reply");
            sample.RebuildPartial |= n == 1;
            if (n == 1) sample.Replies[thread] = new(repo, depth);
            return;
        }
        Check(n >= 0, "Negative counter");
        // Subtree counters omit repo. Attribute them to their enclosing
        // walk, but still require the hit and traversal data to match it.
        sample.Walks.TryGetValue((thread, depth), out var walk);
        switch (field)
        {
            case "pathspec/preload_literals":
            case "pathspec/diff_literals":
                bool preload = field == "pathspec/preload_literals";
                if (sample.Literal is not { Used: false, Broken: false } literal ||
                    sample.DiffThread != thread || literal.Repo != repo || literal.Depth <= 0 ||
                    depth != literal.Depth + (preload ? 1 : 0) ||
                    (preload ? !literal.Entered || literal.Left || literal.Preloaded : literal.Entered != literal.Left))
                {
                    sample.Partial = true;
                    break;
                }
                if (literal.Count == null) { Invalid(); break; }
                if (n is < 2 or > int.MaxValue || n != literal.Count)
                {
                    Check(false, "Invalid literal pathspec count");
                    literal.Broken = true;
                    break;
                }
                if (preload) literal.Preloaded = true;
                else literal.Used = true;
                break;
            case "scan/requested_workers":
                sample.Pairs[thread] = new(repo, depth, "scan/granted_workers", n);
                break;
            case "scan/granted_workers" when prior != null:
                Check(prior.Value >= 2 && n > 0 && n <= prior.Value, "Invalid scan worker grant");
                sample.Pairs[thread] = new(repo, depth, "scan/contention", n < prior.Value ? 1 : 0);
                if (sample.Walks.TryGetValue((thread, depth - 1), out var owner) && owner.Pass != null)
                    owner.Pass.Granted = n;
                else if (sample.Preloads.TryGetValue((thread, depth), out var scanBudget))
                    scanBudget.Granted = n;
                break;
            case "scan/contention" when prior != null:
                Check(n == prior.Value, "Scan contention disagrees with grant");
                if (n != prior.Value) break;
                sample.ScanBudgets++;
                if (n == 1) sample.LimitedScans++;
                break;
            case "tracked/route_stalled":
                Check(n > 0, "Invalid stalled preload queue");
                sample.Pairs[thread] = new(repo, depth, "tracked/route_pending", n, field);
                break;
            case "tracked/route_pending":
                sample.Pairs[thread] = new(repo, depth, "tracked/route_parents", n, prior?.Source);
                break;
            case "tracked/route_parents" when prior != null:
                Check(n > 0 && n <= prior.Value, "Invalid preload parent count");
                sample.Pairs[thread] = prior with { Next = "tracked/route_direct_us" };
                break;
            case "tracked/route_direct_us" or "tracked/route_fscache_us" when prior != null:
                Check(n > 0, "Invalid preload estimate");
                sample.Pairs[thread] = prior with { Next = field == "tracked/route_direct_us"
                    ? "tracked/route_fscache_us" : "tracked/route_fscache" };
                break;
            case "tracked/route_fscache" when prior != null:
                Check(n is 0 or 1, "Invalid preload route");
                if (n is not (0 or 1)) break;
                if (prior.Source == "tracked/route_stalled")
                {
                    Check(n == 0, "Stalled preload did not select direct checks");
                    if (n == 0) sample.StalledRoutes++;
                }
                if (!sample.Preloads.TryAdd((thread, depth + 1), new() { Repo = repo, FsCache = n == 1, Pending = prior.Value }))
                    sample.Partial = true;
                sample.PreloadRoutes++;
                if (n == 1) sample.FsCacheRoutes++;
                break;
            case "cow/bytes":
                sample.Pairs[thread] = new(repo, depth, "cow/cloned", n);
                break;
            case "cow/cloned":
                if (prior == null) { sample.Partial = true; break; }
                Check(n <= prior.Value, "Cloned range exceeds source length");
                sample.CopyBytes += prior.Value;
                sample.ClonedBytes += n;
                sample.Copies++;
                break;
            case "tracked/recheck_paths":
                Check(n > 0 && n <= 4 * 1024 * 1024 * 8, "Invalid recheck bitmap population");
                if (sample.RecheckPaths != null || sample.RecheckLstat != null) sample.Partial = true;
                sample.RecheckPaths = n;
                break;
            case "tracked/recheck_lstat":
                // Refresh and diff can revisit a marked path. A direct
                // reader or a pathspec can also do no extra lookups.
                if (sample.RecheckLstat != null) sample.Partial = true;
                sample.RecheckLstat = n;
                break;
            case "tracked/workers":
                if (!sample.Preloads.TryGetValue((thread, depth), out var workers) ||
                    !workers.Entered || workers.Checked || workers.Workers != null ||
                    (workers.Repo != 0 && workers.Repo != repo))
                {
                    sample.Partial = true;
                    break;
                }
                Check(n > 0 && (workers.Granted == null || n == workers.Granted), "Invalid preload worker count");
                workers.Repo = repo;
                workers.Workers = n;
                break;
            case "tracked/reverse_workers":
                if (!sample.Preloads.TryGetValue((thread, depth), out var follower) ||
                    !follower.Armed || follower.Checked || follower.Repo != repo ||
                    follower.Workers is not long count)
                {
                    sample.Partial = true;
                    break;
                }
                Check(n <= count, "Reversed ranges exceed preload workers");
                sample.TrackedReverseWorkers = SumOptional(sample.TrackedReverseWorkers, n);
                sample.Pairs[thread] = new(repo, depth, "tracked/fscache", n);
                break;
            case "tracked/armed" when !sample.Preloads.ContainsKey((thread, depth)):
                // After applying the initial bitmap, a small direct queue
                // finishes inline, without a worker count or preload region.
                if (!sample.Replies.TryGetValue(thread, out var serial))
                {
                    // The owner's bypass marker is inside tracked-begin,
                    // one level deeper than the gate and final handoff.
                    if (sample.InlineOwner != null) sample.Partial = true;
                    sample.InlineOwner = (thread, repo, depth);
                    if (!sample.RebuildBypass) sample.ShallowLimit = Math.Min(sample.ShallowLimit, depth);
                }
                else if (serial.Repo != repo || serial.Depth != depth || serial.Checked != null)
                {
                    sample.Partial = true;
                    break;
                }
                Check(n is 0 or 1, "Invalid preload gate state");
                sample.TrackedArmed = SumOptional(sample.TrackedArmed, n);
                sample.Pairs[thread] = new(repo, depth, "tracked/hits", 0, MayName: true);
                break;
            case "tracked/checkpoint_entries":
            case "tracked/checkpoint_ready":
            case "tracked/refresh":
            case "tracked/armed":
            case "tracked/late_hits":
                if (!sample.Preloads.TryGetValue((thread, depth), out var active) ||
                    !active.Entered || active.Checked || active.Late != null || active.Repo != repo ||
                    (field != "tracked/late_hits" && (active.Workers == null || active.Armed)))
                {
                    sample.Partial = true;
                    break;
                }
                if (field == "tracked/checkpoint_entries")
                {
                    Check(n is > 0 and <= 131072, "Invalid checkpoint size");
                    sample.Pairs[thread] = new(repo, depth, "tracked/checkpoint_ready", n);
                    break;
                }
                if (field == "tracked/checkpoint_ready")
                {
                    if (prior == null) { sample.Partial = true; break; }
                    Check(n is 0 or 1, "Invalid checkpoint result");
                    active.Checkpoint += prior.Value;
                    sample.CheckpointEntries = SumOptional(sample.CheckpointEntries, prior.Value);
                    sample.CheckpointsReady = SumOptional(sample.CheckpointsReady, n);
                    break;
                }
                if (field == "tracked/refresh")
                {
                    Check(n is 0 or 1, "Invalid refresh result");
                    // The scheduler's probe budget varies between builds.
                    // Trace2 carries the individual results, not that limit.
                    active.Probes++;
                    active.Refreshed |= n == 1;
                    sample.TrackedRefreshes = SumOptional(sample.TrackedRefreshes, n);
                    break;
                }
                if (field == "tracked/armed")
                {
                    Check(n is 0 or 1, "Invalid preload gate state");
                    active.Armed = true;
                    sample.TrackedArmed = SumOptional(sample.TrackedArmed, n);
                    break;
                }
                // Older direct routes reported late hits without a probe.
                if (active.Probes > 0)
                    Check(active.Refreshed || n == 0, "Late hits without a successful refresh");
                else if (active.FsCache != false || active.Checkpoint > 0 || active.Armed)
                    sample.Partial = true;
                active.Late = n;
                sample.Pairs[thread] = new(repo, depth, "tracked/hits", 0, prior?.Source, prior?.Preload, MayName: true);
                break;
            case "tracked/by_name":
                if (prior?.Source == "tracked/fscache")
                {
                    // Opportunistic single-link checks are additional lookups
                    // on this enumeration, not a second batch or a direct route.
                    Check(n <= prior.Preload, "Name checks exceed FSCache checks");
                    sample.Pairs[thread] = prior with { MayName = false };
                    break;
                }
                sample.Pairs[thread] = new(repo, depth, "tracked/hits", 0, field, n);
                break;
            case "tracked/fscache":
                bool expectLate = sample.Preloads.TryGetValue((thread, depth), out var scan) && scan.Probes > 0;
                sample.Pairs[thread] = new(repo, depth, expectLate ? "tracked/late_hits" : "tracked/hits",
                    0, field, n, MayName: !expectLate);
                break;
            case "tracked/hits":
                sample.Pairs[thread] = new(repo, depth, "tracked/checked", n,
                    prior?.Source, prior?.Preload);
                break;
            case "tracked/checked":
                if (prior == null) { sample.Partial = true; break; }
                if (sample.Preloads.TryGetValue((thread, depth), out var route))
                {
                    if (!route.Entered || route.Checked || (route.Repo != 0 && route.Repo != repo) ||
                        (route.FsCache != null && prior.Source == null) || (route.Probes > 0 && route.Late == null))
                        sample.Partial = true;
                    else
                    {
                        long late = route.Late ?? 0;
                        Check(late <= prior.Value, "Late hits exceed tracked hits");
                        Check(route.Checkpoint <= n, "Checkpoints exceed checks");
                        // Only direct checks consume the exact pending queue.
                        // FSCache traverses physical index slots.
                        if (route.FsCache is bool fsCache)
                        {
                            Check(prior.Value > late, "Dynamic route without initial tracked hits");
                            Check(fsCache == (prior.Source == "tracked/fscache"),
                                "Tracked checks disagree with preload route");
                            Check(route.Checkpoint <= route.Pending - late,
                                "Checkpoints and late hits exceed pending queue");
                            Check(fsCache || n == route.Pending - late,
                                "Direct checks and late hits differ from pending queue");
                        }
                        sample.LateHits = SumOptional(sample.LateHits, route.Late);
                        if (route.Probes > 0)
                            sample.TrackedRefreshAttempts = SumOptional(sample.TrackedRefreshAttempts, route.Probes);
                    }
                    route.Checked = true;
                }
                if (prior.Source == "tracked/fscache")
                    Check(prior.Preload == n, "Preload count differs from checks");
                if (prior.Source == "tracked/by_name")
                    Check(prior.Preload <= n, "Name checks exceed checks");
                if (sample.Replies.Remove(thread, out var reply) && reply.Checked == null &&
                    reply.Repo == repo && reply.Depth == depth)
                    sample.Replies[thread] = reply with { Checked = n };
                sample.Hits += prior.Value;
                sample.Checked += n;
                sample.TrackedBatches++;
                break;
            case "tracked/supplement":
                if (!sample.Replies.Remove(thread, out var batch) || batch.Repo != repo ||
                    batch.Depth != depth || batch.Checked is not long checks)
                {
                    sample.Partial = true;
                    break;
                }
                Check(n <= checks && n <= limit / 20, "Invalid rebuild supplement");
                sample.Replies[thread] = batch with { Staged = true };
                sample.SupplementBatches++;
                sample.SupplementEntries += n;
                break;
            case "tracked/handoff_listings":
                sample.Pairs[thread] = new(repo, depth, "tracked/handoff_listing_bytes", n);
                break;
            case "tracked/handoff_listing_bytes":
                if (prior == null) { sample.Partial = true; break; }
                Check((n == 0) == (prior.Value == 0) && prior.Value <= sample.Checked &&
                    prior.Value <= n, "Invalid directory handoff");
                sample.StagedListings += prior.Value;
                sample.StagedListingBytes += n;
                sample.Pairs[thread] = new(repo, depth, "tracked/handoff", n);
                break;
            case "tracked/handoff":
                if (sample.TrackedBatches == 0) { sample.Partial = true; break; }
                if (sample.InlineOwner == (thread, repo, depth)) sample.InlineOwner = null;
                // A command may stage only tracked records. A listing payload,
                // when present, shares the same 64 MiB transfer.
                long bytes = prior?.Value ?? 0;
                Check(n <= sample.Checked && bytes is >= 0 and <= limit && n <= (limit - bytes) / 20,
                    "Invalid tracked handoff");
                sample.StagedEntries += n;
                break;
            case "directory/listings_ticket":
                if (walk == null || walk.ListingTicket || walk.Available != null || walk.Scanned)
                {
                    sample.Partial = true;
                    break;
                }
                Check(n == 1, "Invalid listing ticket");
                walk.ListingTicket = true;
                break;
            case "directory/listings_checkpoint":
                // A pipeline can still lend a completed batch while Git walks
                // the tree, after leaving the preparation region.
                if (walk is { ListingTicket: true, Initial: not null, OverlapUs: null, Attempted: null })
                {
                    walk.CheckpointListings = SumOptional(walk.CheckpointListings, n);
                    break;
                }
                if (!sample.Walks.TryGetValue((thread, depth - 1), out var listing) ||
                    !listing.ListingTicket || listing.Pass is not { Planned: not null, Workers: null })
                {
                    sample.Partial = true;
                    break;
                }
                listing.CheckpointListings = SumOptional(listing.CheckpointListings, n);
                break;
            case "directory/listings_available":
                if (walk == null || walk.Available != null) { sample.Partial = true; break; }
                walk.Available = n;
                sample.ListingsAvailable += n;
                break;
            case "directory/listings_reused":
                if (walk == null || !walk.Scanned || walk.Opens != null) { sample.Partial = true; break; }
                // A check-only visit and a later full visit can open the
                // same listing twice. Git emits one total for both visits.
                Check(n == 0 || walk.Available > 0, "Directory listing used without an available page");
                walk.Opens = n;
                sample.ListingsReused += n;
                break;
            case "directory/listings_scopes":
                if (walk == null || walk.Scopes != null) { sample.Partial = true; break; }
                walk.Scopes = n;
                sample.ListingScopes += n;
                break;
            case "directory/listings_changed":
                // A poll can also occur inside a nested traversal region.
                Check(n == 1, "Invalid directory listing watch change");
                sample.ListingWatchChanges += n;
                break;
            case "directory/listings_scoped_used":
                if (walk == null || walk.ScopedOpens != null) { sample.Partial = true; break; }
                walk.ScopedOpens = n;
                sample.ScopedListingOpens += n;
                break;
            case "directory/listings_covered" when walk is { Listings: null }:
                walk.Listings = new() { Covered = n };
                sample.Pairs[thread] = new(repo, depth, "directory/listings_expired", n);
                break;
            case "directory/listings_expired" when prior != null && walk?.Listings != null:
                walk.Listings.Expired = n;
                sample.Pairs[thread] = prior with { Next = "directory/listings_invalidated" };
                break;
            case "directory/listings_invalidated" when prior != null && walk?.Listings != null:
                walk.Listings.Invalidated = n;
                sample.Pairs[thread] = prior with { Next = "directory/listings_subscopes" };
                break;
            case "directory/listings_subscopes" when prior != null && walk?.Listings != null:
                walk.Listings.Subscopes = n;
                sample.Pairs[thread] = prior with { Next = "directory/listings_rechecked", Optional = true };
                break;
            case "directory/listings_rechecked" when prior != null && walk?.Listings != null:
                walk.Listings.Rechecked = n;
                sample.Pairs[thread] = prior with { Next = "directory/listings_child_probes" };
                break;
            case "directory/listings_child_probes" when prior != null && walk?.Listings != null:
                walk.Listings.ChildProbes = n;
                break;
            case "directory/listings_prefetch_retry":
                if (walk == null) { sample.Partial = true; break; }
                Check(walk.Available > 0 && n > 0, "Empty directory listing retry");
                sample.ListingRetryCandidates += n;
                break;
            case "directory/prefetch_candidates" or "directory/prefetch_previous_permille"
                or "directory/prefetch_planned" or "directory/prefetch_workers":
                if (!sample.Walks.TryGetValue((thread, depth - 1), out var parent) ||
                    parent.Repo != repo || parent.Pass is not { } pass)
                {
                    sample.Partial = true;
                    break;
                }
                switch (field)
                {
                    case "directory/prefetch_candidates" when pass.Candidates == null && pass.Workers == null:
                        pass.Candidates = n;
                        break;
                    case "directory/prefetch_previous_permille" when pass.Previous == null &&
                        pass.Candidates != null && pass.Planned == null:
                        Check(n <= 1000, "Invalid prefetch usage");
                        pass.Previous = n;
                        break;
                    case "directory/prefetch_planned" when pass.Candidates != null &&
                        pass.Planned == null && pass.Workers == null:
                        pass.Planned = n;
                        break;
                    case "directory/prefetch_workers" when pass.Workers == null:
                        pass.Workers = n;
                        break;
                    default:
                        sample.Partial = true;
                        break;
                }
                break;
            case "directory/prefetch_initial":
                if (walk == null || walk.Repo != repo || walk.Pass != null ||
                    walk.Initial != null || walk.Attempted != null || walk.Prefetched != null ||
                    (walk.Planned == 0 && !walk.Shallow))
                {
                    sample.Partial = true;
                    break;
                }
                // A checkpoint can precede acceptance, but cannot include
                // pages beyond the coordinator's published watermark.
                Check(n > 0 && (walk.CheckpointListings ?? 0) <= n, "Invalid initial prefetch count");
                walk.Initial = n;
                break;
            case "directory/prefetch_overlap_us":
                if (walk is not { Initial: not null, OverlapUs: null, Attempted: null } || walk.Repo != repo)
                {
                    sample.Partial = true;
                    break;
                }
                walk.OverlapUs = n;
                sample.Pairs[thread] = new(repo, depth, "directory/prefetch_tail_us", n);
                break;
            case "directory/prefetch_tail_us" when prior != null && walk != null:
                walk.TailUs = n;
                break;
            case "directory/prefetch_attempted":
                // Before retry support, the single pass reported attempts
                // inside directory-prefetch, after the worker count.
                if (walk == null && sample.Walks.TryGetValue((thread, depth - 1), out var legacy) &&
                    legacy.Repo == repo && legacy.Attempted == null &&
                    legacy.Pass is { Candidates: not null, Workers: not null, Planned: null })
                {
                    legacy.Attempted = n;
                    break;
                }
                if (walk == null || walk.Repo != repo || walk.Pass != null || walk.Attempted != null)
                {
                    sample.Partial = true;
                    break;
                }
                // A retry has its own plan but shares the final total.
                if (!walk.MissingPlan && walk.Planned > 0)
                    Check(n <= walk.Planned, "Directory prefetch attempts exceed plans");
                walk.Attempted = n;
                break;
            case "directory/prefetched":
                if (walk == null && sample.Walks.TryGetValue((thread, depth - 1), out var old) &&
                    old.Pass is { Planned: null } && old.Repo == repo)
                    walk = old;
                if (walk == null || walk.Repo != repo || walk.Prefetched != null ||
                    (walk.Initial != null && walk.Attempted == null))
                {
                    sample.Partial = true;
                    break;
                }
                walk.Prefetched = n;
                break;
            case "directory/prefetch_scopes" when walk is { PrefetchScopes: null }:
                walk.PrefetchScopes = n;
                break;
            case "directory/prefetch_scoped_used" when walk is { PrefetchScoped: null }:
                walk.PrefetchScoped = n;
                break;
            case "directory/prefetch_unused" when walk is { Unused: null }:
                walk.Unused = n;
                break;
            case "directory/prefetch_covered" when walk is { Prefetch: null }:
                walk.Prefetch = new() { Covered = n };
                sample.Pairs[thread] = new(repo, depth, "directory/prefetch_skipped", n);
                break;
            case "directory/prefetch_skipped" when prior != null && walk?.Prefetch != null:
                walk.Prefetch.Skipped = n;
                sample.Pairs[thread] = prior with { Next = "directory/prefetch_accepted" };
                break;
            case "directory/prefetch_accepted" when prior != null && walk?.Prefetch != null:
                walk.Prefetch.Accepted = n;
                sample.Pairs[thread] = prior with { Next = "directory/prefetch_expired" };
                break;
            case "directory/prefetch_expired" when prior != null && walk?.Prefetch != null:
                walk.Prefetch.Expired = n;
                sample.Pairs[thread] = prior with { Next = "directory/prefetch_invalidated" };
                break;
            case "directory/prefetch_invalidated" when prior != null && walk?.Prefetch != null:
                walk.Prefetch.Invalidated = n;
                sample.Pairs[thread] = prior with { Next = "directory/prefetch_stage" };
                break;
            case "directory/prefetch_stage" when prior != null && walk?.Prefetch != null:
                walk.Prefetch.Stage = n;
                sample.Pairs[thread] = prior with { Next = "directory/prefetch_subscopes" };
                break;
            case "directory/prefetch_subscopes" when prior != null && walk?.Prefetch != null:
                walk.Prefetch.Subscopes = n;
                sample.Pairs[thread] = prior with { Next = "directory/prefetch_rechecked", Optional = true };
                break;
            case "directory/prefetch_rechecked" when prior != null && walk?.Prefetch != null:
                walk.Prefetch.Rechecked = n;
                sample.Pairs[thread] = prior with { Next = "directory/prefetch_child_probes" };
                break;
            case "directory/prefetch_child_probes" when prior != null && walk?.Prefetch != null:
                walk.Prefetch.ChildProbes = n;
                break;
            case "directory/reused":
                sample.Pairs[thread] = new(repo, depth, "directory/checks", n);
                break;
            case "directory/checks":
                if (prior == null || walk == null || walk.Directories || walk.Paths != null)
                {
                    sample.Partial = true;
                    break;
                }
                Check(n <= prior.Value, "Directory checks exceed reused subtrees");
                Check(!walk.ListingTicket || prior.Value == 0, "Listing ticket reused a cached subtree");
                Check(!walk.Full && !walk.Scanned, "Multiple outcomes for one directory walk");
                walk.Scanned = true;
                sample.Reused += prior.Value;
                sample.DirectoryBatches++;
                break;
            case "directory/hit":
                if (walk == null || walk.Repo != repo) { sample.Partial = true; break; }
                if (walk.Directories || walk.Paths != null) { sample.Partial = true; break; }
                Check(n == 1 && !walk.Full && !walk.Scanned, "Invalid full directory hit");
                walk.Full = true;
                sample.Full++;
                sample.DirectoryBatches++;
                break;
            case "directories-visited":
            case "paths-visited":
                if (walk == null || walk.Repo != repo) { sample.Partial = true; break; }
                if (walk.Full) Check(n == 0, "Full directory hit traversed the worktree");
                if (field == "directories-visited") walk.Directories = true;
                // A later duplicate cannot increase the bound for a reused lookup.
                else walk.Paths = walk.Paths == null ? n : -1;
                break;
            case "directory/tracked_lookups_reused":
                if (walk == null || walk.Repo != repo || walk.Paths == null || walk.TrackedLookups != null)
                {
                    sample.Partial = true;
                    break;
                }
                walk.TrackedLookups = n;
                break;
            default:
                // A later member of a group arrived without its predecessor.
                sample.Partial = true;
                break;
        }
    }

    private void Finish(Sample sample, int code)
    {
        // The optional bitmap and the bypass marker share the Begin
        // depth. A shallow trace can show just the final lookup count.
        if (sample.RecheckPaths != null &&
            (sample.RecheckLstat == null || !(sample.RebuildBypass || sample.RebuildTransition)))
            sample.Partial = true;
        if (sample.Literal is { } literal && (literal.Used || literal.Preloaded) &&
            (!literal.Used || literal.Broken || sample.Names != 1)) sample.Partial = true;
        if (code < 0 || sample.Partial || sample.InlineOwner != null || sample.Pairs.Count != 0 || sample.Walks.Count != 0 ||
            sample.Preloads.Count != 0 || sample.MaxDepth > sample.ShallowLimit)
        {
            Incomplete++;
            FirstProblem ??= $"Line {line}: incomplete command or counter pair";
            return;
        }
        Commands++;
        if (code != 0) Nonzero++;
        if (sample.RebuildBypass) RebuildBypasses++;
        if (sample.RebuildTransition) RebuildTransitions++;
        if (sample.RebuildPartial) RebuildPartials++;
        if (sample.Copies != 0 || sample.RebuildBypass || sample.RebuildTransition || sample.RebuildPartial ||
            sample.TrackedBatches != 0 || sample.DirectoryBatches != 0 || sample.Literal?.Used == true) Covered++;
        if (sample.Literal?.Used == true)
        {
            LiteralDiffFiles++;
            if (sample.Literal.Preloaded) LiteralPreloads++;
        }
        CheckpointEntries = SumOptional(CheckpointEntries, sample.CheckpointEntries);
        CheckpointsReady = SumOptional(CheckpointsReady, sample.CheckpointsReady);
        TrackedRefreshAttempts = SumOptional(TrackedRefreshAttempts, sample.TrackedRefreshAttempts);
        TrackedRefreshes = SumOptional(TrackedRefreshes, sample.TrackedRefreshes);
        TrackedArmed = SumOptional(TrackedArmed, sample.TrackedArmed);
        TrackedReverseWorkers = SumOptional(TrackedReverseWorkers, sample.TrackedReverseWorkers);
        ListingTickets = SumOptional(ListingTickets, sample.ListingTickets);
        CheckpointListings = SumOptional(CheckpointListings, sample.CheckpointListings);
        TrackedLookupsReused = SumOptional(TrackedLookupsReused, sample.TrackedLookupsReused);
        FileCopies += sample.Copies;
        CopyBytes += sample.CopyBytes;
        ClonedBytes += sample.ClonedBytes;
        TrackedBatches += sample.TrackedBatches;
        DirectoryBatches += sample.DirectoryBatches;
        TrackedHits += sample.Hits;
        TrackedChecked += sample.Checked;
        TrackedLateHits = SumOptional(TrackedLateHits, sample.LateHits);
        TrackedRecheckPaths = SumOptional(TrackedRecheckPaths, sample.RecheckPaths);
        TrackedRecheckLstat = SumOptional(TrackedRecheckLstat, sample.RecheckLstat);
        SupplementBatches += sample.SupplementBatches;
        SupplementEntries += sample.SupplementEntries;
        PreloadRoutes += sample.PreloadRoutes;
        FsCacheRoutes += sample.FsCacheRoutes;
        StalledRoutes += sample.StalledRoutes;
        ScanBudgets += sample.ScanBudgets;
        LimitedScans += sample.LimitedScans;
        PrefetchPlans += sample.PrefetchPlans;
        PrefetchOmitted += sample.PrefetchOmitted;
        PrefetchInitial = SumOptional(PrefetchInitial, sample.PrefetchInitial);
        PrefetchOverlapUs = SumOptional(PrefetchOverlapUs, sample.PrefetchOverlapUs);
        PrefetchTailUs = SumOptional(PrefetchTailUs, sample.PrefetchTailUs);
        PrefetchWalks += sample.PrefetchWalks;
        PrefetchAttempted += sample.PrefetchAttempted;
        Prefetched += sample.Prefetched;
        PrefetchUnused += sample.PrefetchUnused;
        PrefetchCovered += sample.PrefetchCovered;
        PrefetchSkipped += sample.PrefetchSkipped;
        PrefetchAccepted += sample.PrefetchAccepted;
        PrefetchExpired += sample.PrefetchExpired;
        PrefetchRechecked = SumOptional(PrefetchRechecked, sample.PrefetchRechecked);
        PrefetchChildProbes = SumOptional(PrefetchChildProbes, sample.PrefetchChildProbes);
        PrefetchScopes += sample.PrefetchScopes;
        PrefetchInvalidated += sample.PrefetchInvalidated;
        PrefetchSubscopes += sample.PrefetchSubscopes;
        PrefetchReadFirst += sample.PrefetchReadFirst;
        PrefetchAcceptFirst += sample.PrefetchAcceptFirst;
        PrefetchBorrowFirst += sample.PrefetchBorrowFirst;
        StagedEntries += sample.StagedEntries;
        StagedListings += sample.StagedListings;
        StagedListingBytes += sample.StagedListingBytes;
        DirectoryHits += sample.Full;
        DirectoryReused += sample.Reused;
        ListingsAvailable += sample.ListingsAvailable;
        ListingsReused += sample.ListingsReused;
        ListingScopes += sample.ListingScopes;
        ListingWatchChanges += sample.ListingWatchChanges;
        ScopedListingOpens += sample.ScopedListingOpens;
        ListingRetryCandidates += sample.ListingRetryCandidates;
        ListingWalks += sample.ListingWalks;
        ListingsCovered += sample.ListingsCovered;
        ListingsExpired += sample.ListingsExpired;
        ListingsRechecked = SumOptional(ListingsRechecked, sample.ListingsRechecked);
        ListingsChildProbes = SumOptional(ListingsChildProbes, sample.ListingsChildProbes);
        ListingInvalidated += sample.ListingInvalidated;
        ListingSubscopes += sample.ListingSubscopes;
        IndexWrites += sample.Writes;
        if (sample.Command == "status")
        {
            StatusCommands++;
            if (sample.Prints == 1) StatusPrintedOnce++;
            StatusWrites += sample.Writes;
        }
        if (sample.Command == "add")
        {
            AddCommands++;
            AddWrites += sample.Writes;
        }
    }
}
