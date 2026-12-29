using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FastGit;

internal sealed record ServiceStats(bool Running, int Pid, string Root, string Git,
    string? IndexPath, bool Watching, bool Journal, long Hits, long Misses,
    long Overflows, string? LastGap, string? LastInvalidation,
    double DaemonCpuSeconds, long WorkingSetBytes, long PrivateBytes,
    long AllocatedBytes, DateTime? ObservedAt)
{
    public DateTime StartedAt { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SessionId { get; init; }
    public string? DaemonVersion { get; init; }
    public string PriorityClass { get; init; } = "";
    public string? ProcessorAffinity { get; init; }
    public bool? EfficiencyCoresOnly { get; init; }
    public long Generation { get; init; }
    public long BaselineStarts { get; init; }
    public int? IdleTimeoutMs { get; init; }
    public long? IdleEvictions { get; init; }
    public int IndexEntries { get; init; }
    public int CleanEntries { get; init; }
    public long TrackedHits { get; init; }
    public long TrackedMisses { get; init; }
    public long TrackedPublishes { get; init; }
    public bool? Rebuilding { get; init; }
    public int? RebuildPid { get; init; }
    public long? RebuildsStarted { get; init; }
    public long? RebuildsCompleted { get; init; }
    public long? RebuildsFailed { get; init; }
    public long? RebuildBypasses { get; init; }
    public double? LastRebuildMs { get; init; }
    public long DirectoryHits { get; init; }
    public long DirectoryMisses { get; init; }
    public long DirectoryRefreshes { get; init; }
    public long DirectoryPublishes { get; init; }
    public int DirectoryViews { get; init; }
    public long DirectoryBytes { get; init; }
    public long IndexHits { get; init; }
    public long IndexMisses { get; init; }
    public long RejectedPublishes { get; init; }
    public long IndexTransitions { get; init; }
    public long WriterChecks { get; init; }
    public long IndexPrefetches { get; init; }
    public long BackgroundBatches { get; init; }
    public long CoalescedEvents { get; init; }
    public long? RecoveredDeletes { get; init; }
    public long? RecoveredDeletesFromMemory { get; init; }
    public int? CachedOutsideParents { get; init; }
    public long? OutsideParentHits { get; init; }
    public long? MatchedWriteParents { get; init; }
    public long? TransientDirectories { get; init; }
    public long? NtfsUnlinks { get; init; }
    public long? NtfsUnlinksFromHistory { get; init; }
    public long? JournalPagesPrefetched { get; init; }
    public long? JournalPagesReused { get; init; }
    public long? DeferredProbes { get; init; }
    public string? LastGapPhase { get; init; }
    public string? LastGapDetail { get; init; }
    public string? LastBoundaryDetail { get; init; }
    public int WatchBufferBytes { get; init; }
    public int PeakBatchBytes { get; init; }
    public int PeakQueueBytes { get; init; }
}

internal sealed record IndexReport(int Version, string Hash, bool ChecksumPresent, int Entries, string[] Extensions);
internal sealed record Capabilities(string Platform, string Fallback, string[] Candidates, string[] Self);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Capabilities))]
[JsonSerializable(typeof(ServiceStats))]
[JsonSerializable(typeof(IndexReport))]
[JsonSerializable(typeof(ActivityReport))]
internal sealed partial class Reports : JsonSerializerContext;

internal sealed partial class Repository
{
    private readonly DateTime startedAt = DateTime.UtcNow;
    private DateTime? observedAt;
    private long trackedHits, trackedMisses, trackedPublishes;
    private long directoryHits, directoryMisses, directoryRefreshes, directoryPublishes;
    private long indexHits, indexMisses, indexTransitions, rejectedPublishes;
    private long baselineStarts, generation, writerChecks, indexPrefetches, idleEvictions;
    private long backgroundBatches, coalescedEvents, overflows, deferredProbes;
    private long priorRecoveredDeletes, priorMemoryRecoveries;
    private long priorOutsideParentHits, priorMatchedWriteParents, priorTransientDirectories;
    private long priorNtfsUnlinks, priorNtfsUnlinksFromHistory;
    private long priorJournalPagesPrefetched, priorJournalPagesReused;
    private int peakBatchBytes, peakQueueBytes;
    private string? lastGap, lastGapPhase, lastGapDetail, lastBoundaryDetail, lastInvalidation;

    internal (long Generation, int Entries, int Clean, int Views, bool Journal) RebuildState =>
        (generation, index?.Entries.Length ?? 0, tracked?.Count ?? 0, directories.Count, watch?.HasJournal ?? false);

    internal Result Execute(Route route)
    {
        if (route.Args is ["start"])
            return Result.Text($"FastGit running (PID {Environment.ProcessId}).");
        if (route.Args is ["cache", "invalidate" or "rebuild"])
        {
            rebuild?.Cancel(route.Args[1] == "rebuild" ? "superseded" : "invalidate");
            lastTracked = null;
            Reset("cache cleared");
            if (route.Args[1] == "rebuild")
            {
                if (rebuild == null) return Result.Failure("no background service.");
                rebuild.Queue(root);
                return Result.Text("Background rebuild queued.");
            }
            return Result.Text("Cache cleared.");
        }
        return route.Args is ["stats" or "status" or "doctor", ..]
            ? Stats(route.Args.Contains("--json"))
            : Result.Failure("unknown service command.", 2);
    }

    private static string Source(CacheKind kind) => kind switch
    {
        CacheKind.Tracked => "tracked",
        CacheKind.Directory => "directory",
        _ => "index"
    };

    private void Record(int pid, CacheKind kind, TimeSpan elapsed, string reason,
        FillTiming timing = default, TimeSpan beforePublish = default, int? coldInFlight = null)
    {
        if (log == null) return;
        var entry = new ActivityEntry("cache", Source(kind), Math.Round(elapsed.TotalMilliseconds, 2), reason)
        {
            ClientPid = pid, IndexEntries = index?.Entries.Length, ColdInFlight = coldInFlight,
            RebuildId = RequestJob(pid),
            WorkerPid = rebuild?.Pid == pid ? pid : null,
            Journal = watch?.HasJournal, Generation = generation
        };
        if (reason == "slow request") entry.RequestTime();
        else entry.FillTime(timing, beforePublish);
        log(entry);
    }

    // A foreground Publish can itself discover a gap. Its rejected
    // ticket belongs to the transition, but never to the helper PID.
    private long? RequestJob(int pid) => rebuild is { Active: true } &&
        (rebuild.Pid == pid || rebuild.Job.Owner == pid) ? rebuild.ActiveId : null;

    private void Invalidation(string source, string reason, int entries, int dropped,
        int? paths = null, int? dirty = null, GapContext? gap = null, int? scopedParents = null,
        JournalFence.DeleteMetrics? deletes = null)
    {
        deletes ??= gap?.Deletes;
        log?.Invoke(new ActivityEntry(gap != null ? "gap" : "invalidate", source, 0, reason)
        {
            Journal = watch?.HasJournal, Generation = generation, ChangedPaths = paths,
            InvalidatedEntries = entries, DirtyViews = dirty, DroppedViews = dropped,
            ScopedParents = scopedParents,
            RebuildId = gap != null ? rebuild?.ActiveId : null,
            Gap = gap != null ? lastGap : null, GapDetail = gap != null ? lastGapDetail : null,
            BoundaryDetail = gap != null ? lastBoundaryDetail : null,
            DeleteStage = deletes?.Stage, DeleteFiles = deletes?.Files, DeletePending = deletes?.Pending,
            DeleteReused = deletes?.Reused, DeleteAttempts = deletes?.Attempts,
            DeleteRetainedBytes = deletes?.RetainedBytes, DeleteLookbackBytes = deletes?.LookbackBytes,
            DeleteReadBytes = deletes?.ReadBytes,
            GapPhase = gap != null ? lastGapPhase : null, ClientPid = gap?.ClientPid,
            MixedParents = gap?.MixedParents, UsnStart = gap?.UsnStart, UsnEnd = gap?.UsnEnd,
            UsnFirst = gap?.UsnFirst, UsnCursorAgeMs = gap?.UsnCursorAgeMs,
            QueuedWorktreePaths = gap?.QueuedWorktreePaths, QueuedIndexPaths = gap?.QueuedIndexPaths,
            UsnReadMs = gap?.Read?.ElapsedMs, UsnResolveMs = gap?.Read?.ResolveMs,
            UsnPages = gap?.Read?.Pages, UsnRecords = gap?.Read?.Records,
            UsnParents = gap?.Read?.Parents, UsnLookups = gap?.Read?.Lookups,
            UsnOutsideHits = gap?.Read?.OutsideHits, UsnBudgetMs = gap?.Read?.BudgetMs,
            UsnTimeoutStage = gap?.Read?.TimeoutStage?.ToString().ToLowerInvariant(),
            Gaps = gap != null ? 1 : null
        });
    }

    // Log the start of an unavailable period. A sustained fallback can
    // otherwise produce a diagnostic for every single Git invocation.
    [Flags]
    private enum Bypass { Tracked = 1, Directory = 2, Index = 4, Probe = 8, Preload = 16, Watch = 32 }
    private Bypass bypassed;
    private (string? Source, string? Reason) lastRejection;

    private void BypassOnce(Bypass flag, string source, string reason, int? pid = null,
        string? preloadDetail = null)
    {
        if ((bypassed & flag) != 0) return;
        bypassed |= flag;
        log?.Invoke(new ActivityEntry("bypass", source, 0, reason)
        {
            ClientPid = pid, Journal = watch?.HasJournal, Generation = generation,
            RebuildId = rebuild?.ActiveId,
            PreloadDetail = preloadDetail
        });
    }

    private void Rejected(int pid, string source, string reason, int? dropped,
        CacheFills.Ticket? pending, long publishing, FillTiming timing)
    {
        rejectedPublishes++;
        if (lastRejection == (source, reason)) return;
        lastRejection = (source, reason);
        if (log == null) return;
        double ms = pending == null ? 0 : Stopwatch.GetElapsedTime(pending.Start).TotalMilliseconds;
        var entry = new ActivityEntry("reject", source, Math.Round(ms, 2), reason)
        {
            ClientPid = pid, Journal = watch?.HasJournal, Generation = generation, DroppedViews = dropped,
            RebuildId = RequestJob(pid),
            WorkerPid = rebuild?.Pid == pid ? pid : null,
            ColdInFlight = pending?.ColdInFlight
        };
        if (pending != null)
            entry.FillTime(timing, Stopwatch.GetElapsedTime(pending.Start, publishing));
        log(entry);
    }

    private void RecordWatch(Observation current)
    {
        peakBatchBytes = Math.Max(peakBatchBytes, current.PeakBatchBytes);
        peakQueueBytes = Math.Max(peakQueueBytes, current.PeakQueueBytes);
        priorRecoveredDeletes += current.RecoveredDeletes;
        priorMemoryRecoveries += current.RecoveredDeletesFromMemory;
        priorOutsideParentHits += current.OutsideParentHits;
        priorMatchedWriteParents += current.MatchedWriteParents;
        priorTransientDirectories += current.TransientDirectories;
        priorNtfsUnlinks += current.NtfsUnlinks;
        priorNtfsUnlinksFromHistory += current.NtfsUnlinksFromHistory;
        priorJournalPagesPrefetched += current.JournalPagesPrefetched;
        priorJournalPagesReused += current.JournalPagesReused;
    }

    private Result Stats(bool json)
    {
        using var process = Process.GetCurrentProcess();
        var affinity = CpuAffinity.Current();
        var stats = new ServiceStats(true, Environment.ProcessId, root, Git.Executable,
            layout?.IndexPath, watch != null, watch?.HasJournal ?? false,
            trackedHits + directoryHits + indexHits, trackedMisses + directoryMisses + indexMisses,
            overflows, lastGap, lastInvalidation, process.TotalProcessorTime.TotalSeconds,
            process.WorkingSet64, process.PrivateMemorySize64, GC.GetTotalAllocatedBytes(), observedAt)
        {
            StartedAt = startedAt,
            SessionId = Service.SessionId,
            DaemonVersion = Program.Version,
            PriorityClass = process.PriorityClass.ToString(),
            ProcessorAffinity = affinity.Mask,
            EfficiencyCoresOnly = affinity.EfficiencyOnly,
            Generation = generation,
            BaselineStarts = baselineStarts,
            IdleTimeoutMs = this.IdleTimeoutMs,
            IdleEvictions = idleEvictions,
            IndexEntries = index?.Entries.Length ?? 0,
            CleanEntries = rebuild?.Active == true ? 0 : tracked?.Count ?? 0,
            TrackedHits = trackedHits,
            TrackedMisses = trackedMisses,
            TrackedPublishes = trackedPublishes,
            Rebuilding = rebuild?.Active ?? false,
            RebuildPid = rebuild?.Pid,
            RebuildsStarted = rebuild?.Started ?? 0,
            RebuildsCompleted = rebuild?.Completed ?? 0,
            RebuildsFailed = rebuild?.Failed ?? 0,
            RebuildBypasses = rebuild?.Bypasses ?? 0,
            LastRebuildMs = rebuild?.LastMs,
            DirectoryHits = directoryHits,
            DirectoryMisses = directoryMisses,
            DirectoryRefreshes = directoryRefreshes,
            DirectoryPublishes = directoryPublishes,
            DirectoryViews = rebuild?.Active == true ? 0 : directories.Count,
            DirectoryBytes = directories.Bytes,
            IndexHits = indexHits,
            IndexMisses = indexMisses,
            IndexTransitions = indexTransitions,
            RejectedPublishes = rejectedPublishes,
            WriterChecks = writerChecks,
            IndexPrefetches = indexPrefetches,
            BackgroundBatches = backgroundBatches,
            CoalescedEvents = coalescedEvents,
            RecoveredDeletes = priorRecoveredDeletes + (watch?.RecoveredDeletes ?? 0),
            RecoveredDeletesFromMemory = priorMemoryRecoveries +
                (watch?.RecoveredDeletesFromMemory ?? 0),
            CachedOutsideParents = watch?.CachedOutsideParents ?? 0,
            OutsideParentHits = priorOutsideParentHits + (watch?.OutsideParentHits ?? 0),
            MatchedWriteParents = priorMatchedWriteParents + (watch?.MatchedWriteParents ?? 0),
            TransientDirectories = priorTransientDirectories + (watch?.TransientDirectories ?? 0),
            NtfsUnlinks = priorNtfsUnlinks + (watch?.NtfsUnlinks ?? 0),
            NtfsUnlinksFromHistory = priorNtfsUnlinksFromHistory +
                (watch?.NtfsUnlinksFromHistory ?? 0),
            JournalPagesPrefetched = priorJournalPagesPrefetched +
                (watch?.JournalPagesPrefetched ?? 0),
            JournalPagesReused = priorJournalPagesReused + (watch?.JournalPagesReused ?? 0),
            DeferredProbes = deferredProbes,
            LastGapPhase = lastGapPhase,
            LastGapDetail = lastGapDetail,
            LastBoundaryDetail = lastBoundaryDetail,
            WatchBufferBytes = watch?.BufferBytes ?? 0,
            PeakBatchBytes = Math.Max(peakBatchBytes, watch?.PeakBatchBytes ?? 0),
            PeakQueueBytes = Math.Max(peakQueueBytes, watch?.PeakQueueBytes ?? 0)
        };
        if (json) return Result.Text(JsonSerializer.Serialize(stats, Reports.Default.ServiceStats));
        return StatsDisplay.Text(stats, full: true);
    }
}
