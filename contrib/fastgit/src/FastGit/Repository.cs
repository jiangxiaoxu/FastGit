using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace FastGit;

// 一次只处理一个工作树请求. 不在空闲时扫描或写索引.
internal sealed partial class Repository(string root) : IDisposable
{
    private readonly Git git = new(root);
    private RepositoryLayout layout = null!;
    private Observation? watch;
    private GitIndex? index;
    private WorktreeFiles? files;
    private UntrackedPaths? untracked;
    private IgnoredDirectories? ignored;
    private long ignoredWrites, journalWrites, importedTrees;
    private long priorRecoveredDeletes, priorMemoryRecoveries;
    private long priorOutsideParentHits, priorTransientDirectories;
    private long priorNtfsUnlinks, priorNtfsUnlinksFromHistory;
    private long priorJournalPagesPrefetched, priorJournalPagesReused;
    private int peakBatchBytes, peakQueueBytes;
    private RefreshPlan? refresh;
    private readonly Dictionary<string, StatusRecords> records = new();
    private readonly ResultCache<(string Request, string? Names)>
        exact = new(64 * 1024 * 1024);
    private readonly ResultCache<string> listings = new(Service.ReplyLimit);
    private long hits, misses, fullScans, nativeScans, incrementalScans, overflows, indexWrites, generation, forwarded;
    private long indexTransitions;
    private bool scopedStatus;
    private bool hasGitBaseline;
    // Match the worktree watch's normal queue target. Unlike an index
    // delta, pending notifications can accumulate across many writers.
    internal const int PendingPathLimit = 128 * 1024;
    private string? scanFallback;
    private long failedDiscoveries;
    private int scannedDirectories, untrackedCandidates;
    private double treeScanSeconds;
    private DateTime? observedAt, verifiedAt;
    private string? lastFallback;
    private string? lastGap;
    private string? lastGapDetail;
    private string? lastInvalidation;
    private string? lastRenewalBlocker;
    private string? lastRenewalDetail;
    private long retryJournalAt;
    private bool writing;
    private long idleEvictions;

    private readonly string? idleSetting =
        Environment.GetEnvironmentVariable("FASTGIT_IDLE_TIMEOUT_MS");
    private int lastIndexCount;

    public int IdleTimeoutMs => DaemonProcess.IdleTimeout(idleSetting,
        index?.Entries.Length ?? lastIndexCount);

    public bool IsAttached(FileIdentity rootId) => watch == null
        ? FileIdentity.At(root) == rootId
        : watch.RootIdentity == rootId && watch.StillWatchingOriginalPaths();

    public Result? Execute(Route route, bool sameEnvironment)
    {
        writing = false;
        try
        {
            bool checksWorktree = route.Operation is Operation.Status or
                Operation.WorktreeListing or Operation.Refresh or Operation.Diff or Operation.PathQuery;
            Result? RequireOriginal() => route.Operation is Operation.Status or Operation.WorktreeListing
                ? EnvironmentFallback("status requires the original environment")
                : EnvironmentFallback();
            if (watch != null && !sameEnvironment &&
                route.Operation != Operation.Self && !layout.HasChanged)
            {
                if (layout.NeedsExactEnvironment)
                    return Fallback("external filter environment changed");
                if (layout.HasPromisor && (checksWorktree ||
                    route.Operation == Operation.Files && MayReconcileWorktree))
                    return RequireOriginal();
                // Decline before incremental status or a watch rebuild.
                if (checksWorktree && HasCurrentGitlinks)
                    return ReuseGitlinkStatus(route) ?? RequireOriginal();
            }
            if (route.Operation == Operation.Self)
                return Self(route.Args, sameEnvironment);
            if (route.Operation == Operation.Forward) return null;
            // Reconciliation can itself invoke filters. Decline before
            // processing a pending edit, then recheck any rebuilt layout.
            if (watch != null && NeedsOriginalConfiguration(route) && !layout.HasChanged)
                return Fallback("query requires original Git configuration");
            bool status = route.Operation == Operation.Status;
            bool listing = route.NamesOnly;
            bool ordinary = route.Status is { Ordinary: true };
            bool foregroundRead = route.Operation != Operation.Refresh;
            long started = Stopwatch.GetTimestamp();
            long before = fullScans;
            long beforeOthers = git.UntrackedScans;
            bool expensive = false;
            // ReFS 可在基线读取期间补送父目录的 Modified 事件. 最多重建一次只读快照,
            // 持续写入则直接交给 Git. 此循环从不跨越写入点.
            for (int attempt = 0; ; ++attempt)
            {
                var refreshed = EnsureFresh(ordinary, foregroundRead, listing, route);
                if (expensive && records.Count == 0)
                    return Fallback("baseline changed during scan");
                if (!sameEnvironment && layout.NeedsExactEnvironment) return Fallback("external filter environment changed");
                if (!sameEnvironment && checksWorktree && !CanShareStatusEnvironment())
                    return RequireOriginal();
                if (route.Terminal && layout.HasPager) return Fallback("configured pager");
                if (route.Terminal && layout.HasColumns &&
                    route.Status is { MayUseColumns: true })
                    return Fallback("terminal column layout");
                if (NeedsOriginalConfiguration(route))
                    return Fallback("query requires original Git configuration");
                bool gitlinks = route.InspectsSubmodules &&
                    watch!.IndexStamp != default && Index.HasGitlinks;
                if (gitlinks && HasSubmoduleRepository())
                    return Fallback("initialized submodule");
                var links = gitlinks && sameEnvironment && ordinary
                    ? ObserveGitlinks(route) : null;
                (string Request, string? Names)? cacheKey;
                Result? result;
                if (refreshed is { } updated)
                {
                    result = updated.Reply;
                    cacheKey = exact.CanStore(result) ? updated.Key : null;
                    misses++;
                }
                else result = Query(route, out cacheKey);
                if (result == null) return Fallback("unsupported output or arguments");
                var concurrent = DrainChanges(
                    canRelist: attempt == 0 || status,
                    checkObjects: cacheKey.HasValue,
                    ignoreWrites: ordinary && cacheKey is not { Names: null },
                    foregroundRead: foregroundRead,
                    listing: listing ? ListingCheck.After : ListingCheck.None);
                bool defer = listing && concurrent.Any && CanReconcile(concurrent) &&
                    (route.Operation == Operation.Files || concurrent.ListingWrite != null);
                if (concurrent.Any && !defer) DiscardUnverifiedWorktree();
                if (attempt != 0 && status && concurrent.UntrackedRemoval)
                {
                    // A second removal can arrive during the retry.
                    // Only relist bounded untracked scopes. Never
                    // reopen a baseline or replay a writer here.
                    if (cacheKey.HasValue ||
                        !ConfirmUntracked(route, result, concurrent))
                    {
                        Reset(concurrent.Reason);
                        return Fallback("untracked status changed");
                    }
                    concurrent = DrainChanges(ignoreWrites: ordinary,
                        foregroundRead: true);
                }
                if (!concurrent.Any || defer)
                {
                    // Only defer events that cannot change this listing.
                    // A later status, diff or writer still needs the edit.
                    if (defer) pending = concurrent;
                    if (gitlinks && HasSubmoduleRepository())
                    {
                        DropWorktreeResults();
                        return Fallback("submodule changed during query");
                    }
                    if (cacheKey is { } key) exact.Add(key, result);
                    if (links != null && links.StillEmpty() &&
                        CachedStatus(route, out _) is { } snapshot)
                        emptyGitlinks.AddOrUpdate(snapshot, links);
                    if (!sameEnvironment && route.Operation is
                        Operation.Files or Operation.WorktreeListing or Operation.Status or Operation.Diff or Operation.PathQuery)
                        sharedReads++;
                    if (route.Status is { HasPaths: false } && route.OptionalLocks ||
                        route.Operation == Operation.Refresh)
                        return Refresh(route, result);
                    return result;
                }
                // Keep late file notifications for a bounded retry. Do
                // not reuse a partial read across a monitoring gap, an
                // intervening index, or a change in the active rules.
                string reason = "working tree changed during query: " +
                    concurrent.Reason;
                // Retrying an incremental read is cheap. Do not commit
                // to a second long full scan before returning to Git.
                expensive = (fullScans != before || route.Operation == Operation.WorktreeListing &&
                    git.UntrackedScans != beforeOthers) &&
                    Stopwatch.GetElapsedTime(started).TotalSeconds >= 1;
                if (CanReconcile(concurrent))
                {
                    pending = concurrent;
                    if (attempt != 0 || expensive &&
                        !(ordinary || route.Operation == Operation.WorktreeListing))
                        return Fallback(reason);
                    continue;
                }
                Reset(reason);
                if (attempt != 0 || expensive) return Fallback(reason);
            }
        }
        catch (ScanInterruption e)
        {
            // The scan worker has joined. No result was published and
            // no writer has been called. Do not enter ReadBaseline again.
            abortedScans++;
            if (e.Gap)
            {
                overflows++;
                lastGap = e.Message;
                lastGapDetail = e.Detail ?? (e.Message == JournalFence.DeletedDirectory
                    ? "mixed deletion" : null);
            }
            Reset(e.Message);
            return Fallback(e.Message);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or
            NotSupportedException or ArgumentException or Win32Exception or OverflowException)
        {
            Reset();
            if (writing || route.Operation == Operation.Self ||
                e is UnconfirmedDeletionException &&
                route.Operation is not (Operation.Files or Operation.WorktreeListing or Operation.PathQuery))
                return Result.Failure(e.Message, 128);
            return Fallback(e.Message);
        }
        finally
        {
            DiscardUnverifiedWorktree();
        }
    }

    private Result? Fallback(string reason)
    {
        lastFallback = reason;
        forwarded++;
        return null;
    }

    private bool CanReconcile(Changes changes) =>
        !changes.Metadata && !changes.Lost && !changes.Index &&
        !layout.NeedsExactEnvironment;

    private bool NeedsOriginalConfiguration(Route route)
    {
        // An external clean filter can see both GIT_OPTIONAL_LOCKS
        // and the -c switches used to reproduce a terminal or override
        // Git's caches. Pass through explicit FSCache settings verbatim.
        if (layout.HasCustomFilters && route.Status != null &&
            (route.OptionalLocks || route.Terminal || layout.MonitorConfigured ||
                route.GlobalOptions.Any(arg => arg != "-c" &&
                    !arg.StartsWith("core.fscache=", StringComparison.OrdinalIgnoreCase))))
            return true;
        // Even --name-only compares contents with --exit-code. The
        // driver's output and exit code can depend on unwatched files.
        if (route.Command == "diff" && route.Diff is { ExitCode: true } &&
            (layout.HasExternalDiff || layout.HasTextconv))
        {
            var options = route.Args.TakeWhile(arg => arg != "--");
            if (!options.Contains("--no-ext-diff") &&
                (layout.HasExternalDiff || !options.Contains("--no-textconv"))) return true;
        }
        // A staged rename can fetch a missing blob, too. Only the
        // original Git may use the caller's transport, stdin and stderr.
        return route.Operation == Operation.PathQuery && layout.CustomMetadata ||
            route.Listing is { Modified: true } && (layout.CustomMetadata || layout.MonitorConfigured) ||
            layout.HasPromisor && route.Diff != null ||
            layout.NeedsExactEnvironment && route.Diff is { Cached: false } ||
            (layout.NeedsExactEnvironment || layout.HasPromisor) &&
            route.Status is { ExplicitPolicy: true };
    }

    private bool CanLimitUntracked => index is { CanScopeStatus: true } &&
        !layout.NeedsExactEnvironment && !layout.HasPromisor &&
        !records.Values.Any(x => x.HasDirectoryReplacements);

    private bool CanRenderStatus(Route route)
    {
        var request = route.Status!;
        if (request.Output != StatusOutput.Records || !layout.CanRender) return false;
        if (route.GlobalOptions.Length == 0) return true;
        if (!request.MachineReadable || layout.CustomMetadata || Index.HasGitlinks)
            return false;
        // Porcelain ignores the deferred display settings. The request
        // already carries the final untracked mode. Keep Git's printer
        // for stash configuration and any change to non-NUL quoting.
        foreach (var arg in route.GlobalOptions)
        {
            if (arg is "-c" or "--literal-pathspecs") continue;
            switch (arg.Split('=', 2)[0].ToLowerInvariant())
            {
                case "status.short" or "status.branch" or "status.aheadbehind":
                case "status.showuntrackedfiles":
                case "core.quotepath" when request.Nul: break;
                default: return false;
            }
        }
        return true;
    }

    private bool ConfirmUntracked(Route route, Result result, Changes changes)
    {
        var request = route.Status!;
        if (!records.TryGetValue(request.Mode ?? layout.Untracked, out var view) ||
            view.UntrackedKey is not { } names ||
            changes.Paths.Count > 128 ||
            changes.Paths.Sum(x => x.Path.Length + 3) > 16000)
            return false;
        bool rendered = CanRenderStatus(route);
        // Never reuse --ignored, an arbitrary pathspec or unkeyed text.
        if (!rendered && !exact.Entries.Any(pair => pair.Key.Names == names &&
            ReferenceEquals(pair.Value, result))) return false;
        if (!watch!.WithinLifetime(git) ||
            !Incremental(changes.Paths, null)) return false;
        generation++;
        return view.UntrackedKey == names;
    }

    private enum ListingCheck { None, Before, After }

    private Changes DrainChanges(bool canRelist = false,
        bool checkObjects = false, bool ignoreWrites = false,
        bool ownIndexLock = false, bool foregroundRead = false,
        ListingCheck listing = ListingCheck.None)
    {
        // Only the immediate foreground read may use this batch's
        // speculative stat information. Writers and retries drop it.
        ClearPreviews();
        // Build this only for replies that depend on tracked files,
        // before matching the writes that raced the first read.
        if (records.Count != 0 || refresh != null) TrackSmallIndex();
        // The first read-only retry also reconciles before any reply.
        // Build a cold lookup only if the journal found a deletion.
        var known = ignoreWrites && ignored != null && pending == null &&
            records.Count != 0 && CanLimitUntracked ? ignored : null;
        bool checkLinks = ignoreWrites && canRelist && pending == null &&
            records.Count != 0 && watch!.Tracked != null;
        bool cachedOutput = checkObjects || exact.Count != 0;
        var changes = watch!.Drain(
            cachedOutput: cachedOutput,
            relist: canRelist && pending == null ? RelistPaths : null,
            ignored: known, ownIndexLock: ownIndexLock,
            trackedFiles: checkLinks ? Files : null,
            largeRead: foregroundRead && index is { Entries.Length: > 4096 },
            gitlinks: index?.HasGitlinks ?? cachedOutput,
            listing: listing != ListingCheck.None, previousWrite: pending?.ListingWrite);
        RecordDrain(changes);
        if (changes.RelistImport) importedTrees++;
        if (ignored != null && (changes.Metadata || changes.Lost ||
            changes.Index || changes.Refs ||
            ignored.InvalidatedBy(changes.Paths)))
            ignored = null;
        if (!changes.RebuildWorktree && changes.Paths.Count > 0 &&
            !changes.Lost && !changes.Metadata &&
            (records.Count != 0 || refresh != null))
            changes = CheckWrites(changes, ignored != null && known != null,
                checkLinks);
        // Drop affected views before any retry or writer probe. Index
        // listings do not depend on ignore rules or worktree links.
        if (changes.RebuildWorktree)
        {
            DropWorktreeResults();
            if (changes.ListingWrite != null) changes = changes with { ListingWrite = null };
        }
        if (prefetched != null &&
            (changes.Index || changes.Metadata || changes.Lost))
        {
            spare = prefetched.Index;
            prefetched = null;
        }
        // A listing can leave tracked content checks for the next status.
        // Merge any concurrent changes before the caller decides
        // whether the current reply can still be used.
        if (pending == null || listing == ListingCheck.After && !changes.Any)
        {
            Coalesce(changes.Paths);
            return changes;
        }

        // Writer probes can observe several commands before the next
        // status. Preserve all invalidations since the cached snapshot.
        var first = pending;
        pending = null;
        first.Paths.AddRange(changes.Paths);
        Coalesce(first.Paths);
        // Bound the queue across writers even when no reader arrives.
        bool large = first.Paths.Count > PendingPathLimit;
        return new Changes(first.Metadata || changes.Metadata || large,
            first.Lost || changes.Lost, large ? [] : first.Paths,
            large ? "pending path budget" : changes.Reason ?? first.Reason,
            first.Index || changes.Index,
            first.Refs || changes.Refs, first.Objects || changes.Objects,
            first.PreviousIndex)
        {
            RebuildWorktree = first.RebuildWorktree || changes.RebuildWorktree,
            ListingWrite = first.ListingWrite == null || !changes.Any
                ? first.ListingWrite : changes.ListingWrite
        };

        UntrackedPaths? RelistPaths() =>
            records.Count != 0 && CanLimitUntracked ? Boundaries : null;
    }

    private void RecordWatchPeaks(Observation current)
    {
        peakBatchBytes = Math.Max(peakBatchBytes, current.PeakBatchBytes);
        peakQueueBytes = Math.Max(peakQueueBytes, current.PeakQueueBytes);
    }

    private void RecordDrain(Changes changes)
    {
        RecordWatchPeaks(watch!);
        if (!changes.Lost) return;
        overflows++;
        lastGap = changes.Reason;
        lastGapDetail = changes.GapDetail;
    }

    private Changes CheckWrites(Changes changes, bool canIgnore, bool checkLinks)
    {
        // The other name of a hard link may be tracked and need not
        // receive a matching notification. A relist of the reported
        // directory alone cannot prove that the tracked view is valid.
        // Inspect original writes before structural events replace
        // them during coalescing, including writes through a new name.
        canIgnore &= !changes.Objects && !changes.RelistImport;
        var probes = new HashSet<string>(StringComparer.Ordinal);
        List<PathChange>? aliases = null;
        if (changes.LinkedWrite is { } names && !Include(names))
            return changes with { Metadata = true, Reason = "multiple worktree links" };
        foreach (var item in changes.Paths)
        {
            if (item.Kind != ChangeKind.Modified)
            {
                canIgnore = false;
                if (item.Kind is ChangeKind.Removed or ChangeKind.RenamedFrom &&
                    !watch!.HasJournal && probes.Contains(item.Path))
                    return changes with
                    {
                        RebuildWorktree = true, Reason = "unverified removed link"
                    };
                continue;
            }
            if (changes.JournalWrite) continue; // Already opened by ID.
            if (!probes.Add(item.Path)) continue;
            if (probes.Count > PendingPathLimit)
                return changes with
                {
                    Metadata = true, Reason = "modified path budget"
                };
            string path = Path.Combine(root, item.Path);
            using var file = FileIdentity.OpenLink(path);
            var links = file.IsInvalid ? FileIdentity.Links.Unknown : FileIdentity.Inspect(file);
            if (links != FileIdentity.Links.Unknown && changes.Written is { Count: > 0 } ids)
            {
                var id = FileIdentity.Read(file);
                if (id.Volume == watch!.RootIdentity.Volume) ids.Remove(id.Id);
            }
            if (links == FileIdentity.Links.Multiple)
            {
                if (watch is { HasJournal: true, MayHaveLinkChanges: true })
                    return changes with { Metadata = true, Reason = "worktree links changed" };
                if (!checkLinks ||
                    WorktreeLinks.Resolve(root, item.Path, observed: file) is not { } group ||
                    !Include(group))
                    return changes with { Metadata = true, Reason = "multiple worktree links" };
                continue;
            }
            if (links == FileIdentity.Links.Unknown &&
                !changes.UntrackedRemoval && watch!.MayHaveLinkChanges &&
                !Directory.Exists(path) && !File.Exists(path))
                return changes with { Metadata = true, Reason = "unresolved worktree link" };
            if (canIgnore && (links != FileIdentity.Links.Single ||
                !ignored!.Covers(item.Path))) canIgnore = false;
        }
        if (changes.Written is { Count: > 0 } remaining)
        {
            // An atomic save can name the new file only at its destination.
            foreach (var item in changes.Paths)
            {
                if (item.Kind is not (ChangeKind.Added or ChangeKind.RenamedTo) ||
                    !probes.Add(item.Path)) continue;
                if (probes.Count > PendingPathLimit) break;
                using var file = FileIdentity.OpenLink(Path.Combine(root, item.Path));
                if (file.IsInvalid || FileIdentity.Inspect(file) != FileIdentity.Links.Single)
                    continue;
                var id = FileIdentity.Read(file);
                if (id.Volume == watch!.RootIdentity.Volume && remaining.Remove(id.Id) &&
                    remaining.Count == 0) break;
            }
            // A replaced alias may hide an edit to another tracked name.
            if (remaining.Count != 0)
                return changes with
                {
                    RebuildWorktree = true, Reason = "unmatched worktree file write"
                };
        }
        if (aliases != null) changes.Paths.AddRange(aliases);
        if (!canIgnore) return changes;
        ignoredWrites += changes.JournalWrite ? 1 : probes.Count;
        if (changes.JournalWrite) journalWrites++;
        DropUnkeyed();
        changes.Paths.Clear();
        return changes with { Reason = null };

        bool Include(string[] links)
        {
            // Never suppress a write through an ignored alias. Check
            // tracked names individually and relist untracked scopes.
            if (aliases == null && (changes.Index || changes.Refs ||
                changes.Objects || changes.RelistImport || changes.UntrackedRemoval ||
                changes.Paths.Exists(p => p.Kind != ChangeKind.Modified) ||
                !CanLimitUntracked || Boundaries.HasDuplicateNames)) return false;
            aliases ??= [];
            canIgnore = false;
            foreach (string name in links)
            {
                int slash = name.IndexOf('/');
                string top = slash < 0 ? name : name[..slash];
                if (layout.ContainsGitInput(Path.Combine(root, top))) return false;
                if (Files.TryFind(name, out var entry))
                {
                    if (!Files.IsRegular(entry) || !Boundaries.IsTrackedFile(name))
                        return false;
                }
                else if (Boundaries.Boundary(name) == null) return false;
                if (probes.Add(name)) aliases.Add(new(name, ChangeKind.Modified));
                if (probes.Count > PendingPathLimit) return false;
            }
            return true;
        }
    }

    private sealed record SavedListings(FileIdentity Root, RepositoryLayout Layout,
        GitIndex Index, (string Key, Result Value)[] Replies);

    private readonly record struct UpdatedHeaders(Result Reply, (string Request, string? Names) Key);

    private UpdatedHeaders? EnsureFresh(bool ignoreWrites = false, bool foregroundRead = false,
        bool listing = false, Route? route = null)
    {
        SavedListings? saved = null;
        if (watch != null)
        {
            var previews = statPreviews;
            var changes = DrainChanges(canRelist: true,
                ignoreWrites: ignoreWrites, foregroundRead: foregroundRead,
                listing: listing ? ListingCheck.Before : ListingCheck.None);
            if (changes.Metadata || changes.Lost)
            {
                // Keep candidates local to this one gap. All other resets,
                // including expiry and explicit invalidation, remain final.
                if (!changes.Metadata && index != null && listings.Count != 0 &&
                    watch.HasCurrentBaseline)
                    saved = new(watch.RootIdentity, layout, index,
                        listings.Entries.ToArray());
                Reset(changes.Reason);
            }
            else if (!watch.WithinLifetime(git))
                Reset("snapshot renewal unavailable");
            // Moving the replacement directory out can produce just one
            // event for the tracked name, none for its untracked children.
            else if (changes.Paths.Count != 0 && records.Values.Any(
                view => view.DirectoryReplacementChanged(changes.Paths)))
                Reset("tracked path was a directory");
            else if (changes.Index || changes.Refs)
            {
                var headers = changes.RefsOrObjectsOnly && !changes.Objects &&
                    route is { OptionalLocks: false, Status.Output: StatusOutput.WithHeaders }
                    ? RefreshHeaders(route) : null;
                exact.Clear();
                if (headers != null)
                {
                    generation++;
                    observedAt = DateTime.UtcNow;
                    return headers;
                }
                if (!Advance(changes))
                    Reset("index or reference needs full validation");
            }
            else if (changes.Paths.Count > 0)
            {
                if (listing && (changes.ListingWrite != null || CanDeferContentChecks(changes)))
                {
                    pending = changes;
                    return null;
                }
                if (changes.Objects) exact.Clear();
                if (!Incremental(changes.Paths, previews))
                {
                    exact.Clear();
                    if (!Advance(changes)) DropWorktreeResults();
                }
                generation++;
            }
            else if (changes.Objects)
                exact.Clear();
            else if (changes.RebuildWorktree)
                generation++;
        }
        if (watch != null) return null;
        bool useJournal = Environment.TickCount64 >= retryJournalAt;
        var initial = useJournal ? JournalFence.FindInitialUnlinks(root) : null;
        layout = new RepositoryLayout(root, git);
        if (Git.InstallRoot == null) git.SurveyNames = CanVerifyNames;
        watch = new Observation(layout, useJournal, git.IgnoreInputs, initial);
        baselineStarts++;
        generation++;
        if (saved != null) RestoreListings(saved);
        return null;
    }

    private void RestoreListings(SavedListings saved)
    {
        if (watch!.RootIdentity != saved.Root ||
            !layout.SameListingInputs(saved.Layout)) return;
        try
        {
            // Compare the complete file even with index.skipHash. Check
            // its identity again after releasing the comparison handle.
            if (!IndexWriter.Matches(layout.IndexPath, saved.Index.Data,
                    out var id, FileShare.Read | FileShare.Delete) || id == null ||
                FileIdentity.At(layout.IndexPath) != id) return;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return; // A busy index must not prevent an unrelated query.
        }
        index = saved.Index;
        foreach (var (key, result) in saved.Replies)
            listings.Add(key, result);
    }

    private GitIndex Index => index ??= GitIndex.Read(layout.IndexPath, layout.HashLength);

    private void TrackSmallIndex()
    {
        const int limit = 4096;
        if (watch is { HasJournal: true, Tracked: null } && watch.IndexStamp != default &&
            (index != null || GitIndex.WithinEntryLimit(layout.IndexPath, limit)) &&
            Index.Entries.Length is > 0 and <= limit)
            watch.Tracked = TreeScan.Track(root, Index);
    }

    private WorktreeFiles Files => files ??= new(layout, Index, git, watch!);
    private UntrackedPaths Boundaries =>
        (untracked ??= new UntrackedPaths(Index)).Prepare(Index);

    private static bool IsRule(string path) =>
        Path.GetFileName(path).ToLowerInvariant() is
            ".gitignore" or ".gitattributes" or ".gitmodules" or ".git";

    private bool Incremental(List<PathChange> changes,
        Dictionary<string, WorktreeFiles.Probe>? previews)
    {
        // An external clean filter can see the private configuration
        // and pathspec used for content checks.
        if (index == null || layout.NeedsExactEnvironment || !MayReconcileWorktree)
            return false;
        var entries = new Dictionary<string, IndexEntry>(StringComparer.Ordinal);
        int candidateLimit = StatScan.MetadataLimit(index.Entries.Length);
        var scopes = new HashSet<string>(StringComparer.Ordinal);
        bool listAll = false;
        foreach (var item in changes)
        {
            bool tracked = Files.TryFind(item.Path, out var entry);
            bool ignore = Path.GetFileName(item.Path).Equals(
                ".gitignore", StringComparison.OrdinalIgnoreCase);
            if (tracked)
            {
                if (IsRule(item.Path) && !ignore ||
                    item.Kind != ChangeKind.Modified ||
                    !Files.IsRegular(entry)) return false;
                entries[item.Path] = entry;
            }
            else
            {
                var boundary = Boundaries.Boundary(item.Path);
                // A rule under a wholly untracked directory cannot
                // affect tracked siblings. Relist that whole directory.
                if (boundary == null || (boundary == item.Path &&
                    !ignore && IsRule(item.Path)))
                    return false;
                if (boundary != item.Path || !ignore)
                {
                    scopes.Add(boundary);
                    ignore = false;
                }
            }
            // A changed ignore rule can affect every sibling below
            // its parent. Git applies the new rules to that subtree.
            if (ignore)
            {
                int slash = item.Path.LastIndexOf('/');
                if (slash < 0) listAll = true;
                else scopes.Add(item.Path[..slash]);
            }
            // Hand a larger change set to Git's scoped comparison.
            if (entries.Count > candidateLimit) return false;
        }
        if ((listAll || scopes.Count > 0) &&
            !RefreshOthers(listAll ? null : scopes)) return false;
        if (!listAll && scopes.Count > 0 &&
            Index.Entries.Length > 4096 && CanLimitUntracked &&
            changes.Exists(item => item.Kind == ChangeKind.Modified &&
                item.Path.Contains('/')))
            (ignored ??= new(layout)).Learn(git, scopes, Boundaries);
        if (entries.Count != 0) exact.Clear();
        else DropUnkeyed();
        if (!Files.TryInspect(entries.Values, false, Apply,
            StatScan.CandidateLimit(index.Entries.Length), previews)) return false;
        incrementalScans++;
        observedAt = DateTime.UtcNow;
        return true;

        bool Apply(IndexEntry entry, WorktreeFiles.FileCheck state)
        {
            watch!.Tracked?.Update(root, entry.Path);
            foreach (var snapshot in records.Values)
                if (!snapshot.TrySetModified(Index, entry, state.Dirty)) return false;
            refresh?.Set(entry, state);
            // A scoped view has no complete refresh plan. A stat touch
            // on one file must not schedule another full index scan.
            if (state.Update.HasValue && Index.Entries.Length <= 4096)
                scopedStatus = false;
            return true;
        }
    }

    private void DropUnkeyed()
    {
        // Only Git's text for the same verified file list can survive
        // an untracked edit. Drop all diffs, --ignored and pathspecs.
        exact.RemoveWhere(static key => key.Names == null);
    }

    private bool RefreshOthers(HashSet<string>? scopes)
    {
        records.TryGetValue("all", out var all);
        if (all != null && !Update(all, "all")) return false;
        if (!records.TryGetValue("normal", out var normal)) return true;
        if (all != null && TryFold(all, normal)) return true;
        return Update(normal, "normal");

        bool Update(StatusRecords view, string mode) =>
            !view.HasDirectoryReplacements && (scopes == null
                ? UntrackedPaths.ListOthers(git, view, mode, null)
                : UntrackedPaths.Refresh(git, view, mode, scopes));
    }

    private bool TryFold(StatusRecords all, StatusRecords normal)
    {
        if (all.HasDirectoryReplacements ||
            normal.HasDirectoryReplacements || !Index.CanScopeStatus)
            return false;
        return all.HasUntracked ? Boundaries.Fold(all, normal)
            : normal.ReplaceUntracked(null, []);
    }

    private Result? Query(Route route,
        out (string Request, string? Names)? cacheKey)
    {
        cacheKey = null;
        string[] args = route.Args;
        switch (route.Operation)
        {
            case Operation.Refresh:
                return Result.Ok([]);
            case Operation.Diff:
                return Exact(route, out cacheKey);
            case Operation.PathQuery:
                return ReadPathQuery(route, out cacheKey);
            case Operation.Files:
            {
                string key = ExactKey(route);
                if (listings.TryGetValue(key, out var cached))
                {
                    hits++;
                    return cached;
                }
                misses++;
                var options = route.Files!;
                Result result;
                if (options.UseGit)
                {
                    // Validate the complete index before Git can open a
                    // split index or expand a sparse directory from trees.
                    if (!options.FullWidth(Index.HashLength) ||
                        (long)options.FormatBytes * Index.Entries.Length > Service.ReplyLimit)
                        return null;
                    result = git.Read([.. Git.DiskOptions, .. route.GlobalOptions,
                        route.Command, .. args]);
                    if (result.Code != 0 || result.Error.Length != 0) return null;
                }
                else
                {
                    var bytes = LsFiles.Render(Index, options, layout.QuotePath);
                    if (bytes == null) return null;
                    result = Result.Ok(bytes);
                }
                if (result.Output.Length > Service.ReplyLimit) return null;
                listings.Add(key, result);
                return result;
            }
            case Operation.WorktreeListing:
                return ListWorktree(route, out cacheKey);
            case Operation.Status:
            {
                var request = route.Status!;
                // Keep rendering and the output cache specific to the options.
                if (CanRenderStatus(route))
                    return Result.Ok(Records(request.Mode ?? layout.Untracked, interruptible: true)
                        .Render(request.Format!.Value, request.Nul, layout.QuotePath));
                return Exact(route, out cacheKey);
            }
            default: return null;
        }
    }

    private StatusRecords Records(string mode, bool interruptible = false,
        bool strict = false)
    {
        if (records.TryGetValue(mode, out var snapshot))
        {
            hits++;
            return snapshot;
        }
        misses++;
        return TryNative(mode, interruptible) ?? ReadBaseline(mode, strict, interruptible);
    }

    private string[] StatusOptions()
    {
        // An FSMonitor hook also requires the original environment,
        // but it must stay disabled for independent worktree checks.
        if (!layout.HasCustomFilters) return Git.StatusOptions;
        // Do not inject private configuration into a clean filter.
        // Without these overrides Git must have no cached state to trust.
        if (layout.MonitorConfigured || watch!.IndexStamp != default &&
            Index.Extensions.Any(e => e.Signature is "UNTR" or "FSMN"))
            throw new NotSupportedException("clean filter requires original Git cache settings");
        return [];
    }

    private StatusRecords ReadBaseline(string mode, bool strict = false, bool interruptible = false)
    {
        var options = strict ? Git.DiskOptions : StatusOptions();
        var result = ScanWithNotifications(_ =>
            git.Query(null, null, [.. options, "status", "--porcelain=v2", "-z",
                "--no-show-stash", $"--untracked-files={mode}"], checkNames: mode != "no"),
            interruptible);
        if (result.Code != 0 || result.Error.Length > 0 ||
            result.Output.Length > StatusRecords.ByteLimit)
            throw new NotSupportedException("Git status requires direct execution");
        var snapshot = StatusRecords.Parse(result.Output);
        snapshot.ConfirmDeletions(root);
        fullScans++;
        // A cold verification must not change the next status policy.
        if (strict) return snapshot;
        records.Add(mode, snapshot);
        // Tracked records survive mode changes and partial index updates.
        hasGitBaseline = true;
        if (Index.Entries.Length > 4096 && refresh == null)
            scopedStatus = true;
        observedAt = DateTime.UtcNow;
        return snapshot;
    }

    private static bool CanReadBaseline(Exception error) =>
        error is NotSupportedException or IOException and not UnconfirmedDeletionException;

    private StatusRecords? TryNative(string mode, bool interruptible,
        bool allowFullListing = true)
    {
        StatusRecords snapshot;
        // Only the untracked listing differs across -uno, -unormal
        // and -uall. Submodules also encode dirtiness in tracked data.
        if (records.Count != 0 && !Index.HasGitlinks)
        {
            var source = records.FirstOrDefault(kv => kv.Key == "all");
            if (source.Value == null)
                source = records.FirstOrDefault(kv => kv.Key == "normal");
            if (source.Value == null) source = records.First();
            // Normal status can hide files below a replaced or
            // conflicted index entry. Only expand a verified view.
            if (source.Value.HasDirectoryReplacements) return null;
            snapshot = source.Value.CopyTracked();
            if (mode != "no")
            {
                bool complete = source.Key == "all" &&
                    TryFold(source.Value, snapshot);
                if (source.Key == "normal" && source.Value.CanExpand &&
                    Index.CanScopeStatus)
                    complete = !source.Value.HasUntracked ||
                        Boundaries.Expand(git, source.Value, snapshot);
                if (!complete && (!allowFullListing ||
                    !UntrackedPaths.ListOthers(git, snapshot, mode, null)))
                    return null;
            }
            records.Add(mode, snapshot);
            return snapshot;
        }
        if (Index.Entries.Length > 4096 && layout.CanWrite)
        {
            try
            {
                snapshot = ScanWithNotifications(token => Discover(mode, token), interruptible);
                records.Add(mode, snapshot);
                nativeScans++;
                fullScans++;
                observedAt = DateTime.UtcNow;
                return snapshot;
            }
            catch (Exception e) when (CanReadBaseline(e))
            {
                failedDiscoveries++;
                scanFallback = e.Message;
            }
        }
        return null;
    }

    private StatusRecords Discover(string mode, CancellationToken stop)
    {
        scannedDirectories = untrackedCandidates = 0;
        TreeScan? tree = null;
        var plan = Files.Prepare(Scan, stop);
        stop.ThrowIfCancellationRequested();
        var snapshot = StatusRecords.FromWorktree(Index, Files, plan);
        if (tree != null)
        {
            if (!UntrackedPaths.Discover(git, snapshot, mode, tree, stop,
                out var excluded))
                throw new NotSupportedException(
                    "untracked scope requires full Git traversal");
            if (excluded.Length > 0 && CanLimitUntracked)
                (ignored ??= new(layout)).Remember(excluded);
            if (watch!.HasJournal)
                watch.Tracked = new TrackedFileIds(Index, tree.FileIds);
        }
        refresh = plan;
        scanFallback = null;
        return snapshot;

        IndexEntry[]? Scan()
        {
            // A removed gitlink is absent from the index. Repository settings
            // can hide its staged deletion from diff-index, but not from status.
            var head = git.Read("diff-index", "--cached", "--quiet", "--no-ext-diff",
                "--no-textconv", "--ignore-submodules=none", "HEAD", "--");
            if (head.Code != 0 || head.Error.Length != 0)
                throw new NotSupportedException("index differs from HEAD or HEAD unavailable");
            if (mode == "no")
            {
                statScans++;
                return null;
            }
            long start = Stopwatch.GetTimestamp();
            try
            {
                tree = TreeScan.Read(root, Index, layout.TrustCTime,
                    new DateTimeOffset(watch!.IndexStamp.Modified)
                        .ToUnixTimeSeconds(), stop);
                scannedDirectories = tree.Directories;
                untrackedCandidates = tree.OtherCount;
                return tree.Candidates;
            }
            finally
            {
                treeScanSeconds += Stopwatch.GetElapsedTime(start)
                    .TotalSeconds;
            }
        }
    }

    private static string ExactKey(Route route) =>
        (route.Terminal ? "tty" : "pipe") + "\0" +
        route.Display?.Key + "\0" +
        string.Join('\0', route.GlobalOptions) + "\0" +
        route.Command + "\0" + string.Join('\0', route.Args);

    private Result? Exact(Route route, out (string Request, string? Names)? cacheKey)
    {
        cacheKey = null;
        string key = ExactKey(route);
        string? mode = route.Status is { } request ? request.Mode ?? layout.Untracked : null;
        bool worktreeDiff = route.Diff is { Cached: false };
        if ((!worktreeDiff || watch!.Tracked != null) &&
            exact.TryGetValue((key, null), out var output) ||
            mode != null && records.TryGetValue(mode, out var prior)
            && prior.UntrackedKey is { } names &&
            exact.TryGetValue((key, names), out output))
        {
            hits++;
            return output;
        }
        misses++;
        if (route.InspectsSubmodules) TrackSmallIndex();
        bool narrowed = false;
        string? untrackedKey = null;
        var result = mode == null ? ReadDiff(route, out narrowed)
            : ReadStatus(route, mode, out narrowed, out untrackedKey);
        if (result == null || result.Error.Length > 0 ||
            result.Code != 0 && !(result.Code == 1 && route.Diff is { ExitCode: true }))
            return null;
        // Objects in alternate stores can change abbreviations without
        // generating a notification under either watched Git directory.
        if ((!worktreeDiff || watch!.Tracked != null) &&
            exact.CanStore(result) &&
            !File.Exists(Path.Combine(layout.CommonDir, "objects", "info",
                "alternates")))
            cacheKey = (key, untrackedKey);
        if (!narrowed) fullScans++;
        observedAt = DateTime.UtcNow;
        return result;
    }

    private Result? ReadDiff(Route route, out bool narrowed)
    {
        narrowed = false;
        string[] command = route.Args;
        var diff = route.Diff!;
        bool worktree = route.Command == "diff" && !diff.Cached;
        if (worktree && watch!.IndexStamp == default) return null;
        // Only index-to-worktree comparisons can use this plan. Leave
        // user pathspecs intact and keep the original argv as the key.
        // The plan needs file IDs to catch writes through outside links.
        if (route.Command is "diff" or "diff-files" &&
            route.Diff is { Cached: false, Revision: null } &&
            route.GlobalOptions.Length == 0 && refresh != null && watch!.Tracked != null)
        {
            int separator = Array.IndexOf(command, "--");
            if ((separator < 0 || separator == command.Length - 1) &&
                refresh.DiffPaths(Index) is { Count: > 0 } paths)
            {
                narrowed = true;
                var options = command.TakeWhile(arg => arg != "--");
                if (Git.InstallRoot != null)
                    return git.ReadWorktreePaths([route.Command, .. options], paths);
                command = [.. options, "--", .. paths.Select(path => ":(literal)" + path)];
            }
        }
        string[] args = [.. Git.DiskOptions, route.Command, .. command];
        if (diff.Revision is { } target && (worktree || target != "HEAD"))
        {
            // A blob and one filename also make a valid diff. Never cache
            // that form, an abbreviation in a SHA-256 repo, or a lazy fetch.
            if (target != "HEAD" && target.Length != layout.HashLength * 2) return null;
            var type = git.Read("--no-lazy-fetch", "cat-file", "-t", target);
            if (type.Code != 0 || type.Error.Length != 0 ||
                !type.Output.AsSpan().SequenceEqual("commit\n"u8) &&
                !(diff.Cached && type.Output.AsSpan().SequenceEqual("tree\n"u8))) return null;
        }
        return worktree ? git.WorktreeDiff(args, Index, watch!.IndexStamp.Modified) : git.Read(args);
    }

    // A previously published pair proves the records and HEAD agreed
    // at the last drain. Never use the HEAD read before the watch started.
    private UpdatedHeaders? RefreshHeaders(Route route)
    {
        if (layout.CustomMetadata || layout.RefDependentConfig ||
            !records.TryGetValue(route.Status!.Mode ?? layout.Untracked, out var view) ||
            view.UntrackedKey is not { } names) return null;
        var key = (ExactKey(route), names);
        if (!exact.TryGetValue(key, out var prior) || prior?.StatusHead == null)
            return null;
        var result = ReadHeaders(route, view, prior.StatusHead);
        return result == null ? null : new(result, key);
    }

    private Result? ReadHeaders(Route route, StatusRecords view, string? previous = null)
    {
        var headers = git.Read([.. Git.StatusOptions, "status", .. route.Args,
            "--internal-status-headers"]);
        if (headers.Code != 0 || headers.Error.Length != 0) return null;
        int end = Array.IndexOf(headers.Output, (byte)0);
        if (end != 0 && end != layout.HashLength * 2) return null;
        string? head = end == 0 ? null : Encoding.ASCII.GetString(headers.Output, 0, end);
        if (previous != null && previous != head) return null;
        var body = view.Render(StatusFormat.V2, route.Status!.Nul, layout.QuotePath);
        return new Result(0, [.. headers.Output.AsSpan(end + 1), .. body], [])
            { StatusHead = head };
    }

    private Result? ReadStatus(Route route, string mode, out bool narrowed, out string? untrackedKey)
    {
        // 传输管道会改变 isatty. 自动配色取决于调用者的终端, 显式配置由 Git 解释.
        bool dumb = route.Display?.Dumb ??
            Environment.GetEnvironmentVariable("TERM") == "dumb";
        string[] color = route.Terminal && layout.AutoColor && !dumb
            ? ["-c", "color.status=always"] : [];
        narrowed = false;
        untrackedKey = null;
        string[] command = [route.Command, .. route.Args];
        // A directory listing can miss a write through another hard link.
        // Never narrow a different -c policy using Git's tracked records,
        // or seed the shared views with a command-line override. A
        // custom filter can even observe the spelling of a boolean.
        var fsCache = Array.FindLast(route.GlobalOptions, static arg =>
            arg.StartsWith("core.fscache=", StringComparison.OrdinalIgnoreCase));
        bool samePolicy = fsCache == null || layout.FsCache ==
            fsCache.Equals("core.fscache=true", StringComparison.OrdinalIgnoreCase);
        if (route.Status!.Ordinary && !layout.NeedsExactEnvironment
            && (samePolicy || !hasGitBaseline)
            && File.Exists(layout.IndexPath))
        {
            var view = records.TryGetValue(mode, out var known)
                ? known : TryNative(mode, interruptible: true);
            // On a large checkout, keep Git's verified records if the
            // native discovery declined a staged or racy index. Without
            // them every change invalidates the only cached text.
            if (view == null && samePolicy && Index.Entries.Length > 4096 &&
                Index.CanScopeStatus)
                view = ReadBaseline(mode);
            // Git computes branch and stash headers against the same
            // monitored refs. The final drain checks both halves before
            // publishing the combined reply under the original argv.
            if (view != null && Git.InstallRoot != null && !layout.HasPromisor &&
                route.Status.Output == StatusOutput.WithHeaders &&
                route.GlobalOptions.Length == 0 && !Index.HasGitlinks)
            {
                narrowed = true;
                if (Index.CanScopeStatus) untrackedKey = view.UntrackedKey;
                return ReadHeaders(route, view);
            }
            if (view?.FormattingPaths(Index) is { } paths)
            {
                command = [.. command, "--", .. paths];
                if (!route.GlobalOptions.Contains("--literal-pathspecs"))
                    command = ["--literal-pathspecs", .. command];
                narrowed = true;
                if (Index.CanScopeStatus && !layout.HasPromisor)
                    untrackedKey = view.UntrackedKey;
            }
        }
        return git.Query(null, route.Display,
            [.. route.GlobalOptions, .. StatusOptions(), .. color, .. command],
            checkNames: !narrowed && mode != "no");
    }

    private Result? Refresh(Route route, Result status)
    {
        bool optional = route.Operation == Operation.Status;
        // Execute has just verified this same result for a read-only
        // caller. With continuous file ID tracking and nothing to write,
        // do not reopen every dirty file on each optional status hit.
        if (optional && refresh != null &&
            watch is { HasJournal: true, HasCurrentBaseline: true, Tracked: not null } &&
            !refresh.HasUpdates) return status;
        // Avoid a second pass over a large ReFS worktree solely for an
        // optional write. Explicit refresh still verifies the whole index.
        if (optional && refresh == null && (scopedStatus || index != null &&
            StatScan.SkipOptionalPass(watch!.VolumeFormat, index.Entries.Length))) return status;
        if (!optional && File.Exists(layout.IndexPath + ".lock")) return new(Service.WaitForIndex, [], []);
        // diff-files can hide a gitlink under submodule.<name>.ignore.
        // update-index decides from its own flags at the refresh callback.
        if (!optional && Index.HasGitlinks) return Fallback("native gitlink refresh");
        try
        {
            if (refresh == null)
            {
                statScans++;
                refresh = Files.Prepare();
            }
        }
        catch (NotSupportedException e) when (optional &&
            (layout.MonitorConfigured || Index.Entries.Length > 4096))
        {
            // 原生可选写回不可用时, 不能让一次带旧 FSMonitor 位图的重查覆盖已核验状态.
            lastFallback = "optional write skipped: " + e.Message;
            if (Index.Entries.Length > 4096) scopedStatus = true;
            return status;
        }
        Result reply = optional ? status : refresh.Report(route.Refresh!, root);
        var updates = refresh.Updates;
        var concurrent = DrainChanges(
            ignoreWrites: route.Status is { Ordinary: true });
        if (concurrent.Any || !refresh.StillValid(root))
        {
            if (concurrent.Any && CanReconcile(concurrent))
                pending = concurrent;
            else Reset(concurrent.Reason);
            return Fallback("refresh baseline changed");
        }
        if (updates.Length == 0) return reply;

        writing = true;
        var outcome = IndexWriter.Commit(layout.IndexPath, Index,
            out var published, updates,
            () => !DrainChanges(ownIndexLock: true).Any && refresh.StillValid(root),
            untrackedBaseline: layout.CanRetainUntrackedCache ? watch!.IndexStamp.Modified : null);
        if (outcome == WriteResult.Written)
        {
            indexWrites++;
            // 核对自写后继续使用同一工作树基线. 已成功发布, 即便缓存不能沿用也不能重放写入.
            try
            {
                bool accepted = watch!.AcceptPublishedIndex(published!, out var after);
                RecordDrain(after);
                if (accepted)
                {
                    var updated = GitIndex.Parse(published!.Data, Index.HashLength);
                    files = Files.AfterRefresh(updated);
                    index = updated;
                    refresh.Published(updates);
                    if (updates.Any(u => files.IsRacy(u.MTimeSeconds)))
                        refresh = null;
                    exact.Clear(); // diff-files 等直接依赖磁盘 stat.
                    generation++;
                }
                else Reset(after.Reason);
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException
                or Win32Exception or NotSupportedException)
            {
                Reset();
            }
            return reply;
        }
        // Git permits status on a readable worktree with a read-only
        // Git directory. Explicit refresh still needs the native error.
        if (outcome == WriteResult.Unavailable && optional) return status;
        if (outcome == WriteResult.Busy) return new(Service.WaitForIndex, [], []);
        Reset();
        // 尚未提交任何字节. 由 Git 保留原生锁错误或基于新索引重新判断.
        return Fallback($"index {outcome}");
    }

    private void Reset(string? reason = null)
    {
        if (watch != null)
        {
            // The idle collector can retire a watch before its next drain.
            RecordWatchPeaks(watch);
            priorRecoveredDeletes += watch.RecoveredDeletes;
            priorMemoryRecoveries += watch.RecoveredDeletesFromMemory;
            priorOutsideParentHits += watch.OutsideParentHits;
            priorTransientDirectories += watch.TransientDirectories;
            priorNtfsUnlinks += watch.NtfsUnlinks;
            priorNtfsUnlinksFromHistory += watch.NtfsUnlinksFromHistory;
            priorJournalPagesPrefetched += watch.JournalPagesPrefetched;
            priorJournalPagesReused += watch.JournalPagesReused;
            lastInvalidation = reason ?? "cache cleared";
            lastRenewalBlocker = reason is "snapshot expired" or
                "snapshot renewal unavailable" or
                "working tree changed during query: snapshot expired"
                ? watch.RenewalBlocker : null;
            lastRenewalDetail = ActivityEntry.SafeRenewalDetail(
                lastRenewalBlocker, watch.RenewalDetail);
        }
        // A busy volume or a protected parent can break every attempt
        // to cross-check USN. Discard this baseline first. Rebuild from
        // disk with a new directory watch and its shorter expiry.
        if (watch?.JournalBlocked == true)
            retryJournalAt = Environment.TickCount64 +
                Observation.WatchOnlyLifetimeMs;
        watch?.Dispose();
        watch = null;
        ClearPreviews();
        pending = null;
        prefetched = null;
        spare = null;
        untracked = null;
        // Keep the effective timeout visible in stats after eviction.
        if (index != null) lastIndexCount = index.Entries.Length;
        index = null;
        listings.Clear();
        DropWorktreeResults();
    }

    private void DropWorktreeResults()
    {
        git.ClearNames();
        if (watch != null && index is { Entries.Length: <= 4096 })
            watch.Tracked = null;
        ignored = null;
        files = null;
        scopedStatus = false;
        hasGitBaseline = false;
        refresh = null;
        records.Clear();
        exact.Clear();
        observedAt = null;
    }

    // Keep the pipe and process alive. A client may already have seen
    // the service mutex and be about to connect to this instance.
    public void ReleaseIdleCache()
    {
        if (layout == null) return;
        if (watch != null) idleEvictions++;
        Reset("idle timeout");
        layout = null!;
        // With no further requests there may be no allocation pressure
        // to return the index, listing and watch buffers to Windows.
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive,
            blocking: true, compacting: true);
    }

    public void Dispose() => Reset();
}
