using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FastGit;

internal sealed record ServiceStats(bool Running, int Pid, string Root, string Git, string? IndexPath,
    bool Watching, bool Journal, long Hits, long Misses, long FullScans,
    long NativeScans, long IncrementalScans, long IndexTransitions,
    long WriterChecks, long IndexPrefetches, long Overflows, long IndexWrites,
    int ScannedDirectories, int UntrackedCandidates, string? ScanFallback,
    long Generation, long Forwarded, string? LastFallback, string? LastGap,
    string? LastInvalidation, long GitCalls, double GitCpuSeconds,
    double DaemonCpuSeconds, long WorkingSetBytes, long PrivateBytes, long AllocatedBytes,
    DateTime? ObservedAt, DateTime? VerifiedAt)
{
    public DateTime StartedAt { get; init; }
    public string? DaemonVersion { get; init; }
    public string PriorityClass { get; init; } = "";
    public string? ProcessorAffinity { get; init; }
    public bool? EfficiencyCoresOnly { get; init; }
    public long BaselineStarts { get; init; }
    public int? IdleTimeoutMs { get; init; }
    public long? IdleEvictions { get; init; }
    public int? CachedReplies { get; init; }
    public long? CachedReplyBytes { get; init; }
    public long? ReplyEvictions { get; init; }
    public long BackgroundBatches { get; init; }
    public long BackgroundStats { get; init; }
    public long CoalescedEvents { get; init; }
    public long IgnoredWrites { get; init; }
    public long JournalWrites { get; init; }
    public long? RecoveredDeletes { get; init; }
    public long? RecoveredDeletesFromMemory { get; init; }
    public int? CachedOutsideParents { get; init; }
    public long? OutsideParentHits { get; init; }
    public long? TransientDirectories { get; init; }
    public long? NtfsUnlinks { get; init; }
    public long? NtfsUnlinksFromHistory { get; init; }
    public long? JournalPagesPrefetched { get; init; }
    public long? JournalPagesReused { get; init; }
    public long ImportedTrees { get; init; }
    public long ScanBatches { get; init; }
    public long? AbortedScans { get; init; }
    public int? CandidateLimit { get; init; }
    public int? MetadataCandidateLimit { get; init; }
    public long? FailedDiscoveries { get; init; }
    public string? LastGapDetail { get; init; }
    public string? RenewalBlocker { get; init; }
    public string? RenewalDetail { get; init; }
    public string? LastRenewalBlocker { get; init; }
    public string? LastRenewalDetail { get; init; }
    public int WatchBufferBytes { get; init; }
    public int PeakBatchBytes { get; init; }
    public int PeakQueueBytes { get; init; }
    public long StatScans { get; init; }
    public long UntrackedScans { get; init; }
    public long SharedReads { get; init; }
    public double GitElapsedSeconds { get; init; }
    public double IgnoreSeconds { get; init; }
    public double TreeScanSeconds { get; init; }
}
internal sealed record IndexReport(int Version, string Hash, bool ChecksumPresent, int Entries, string[] Extensions);

internal sealed record Capabilities(string Platform, string Fallback, string[] Candidates, string[] Self);

[JsonSerializable(typeof(Capabilities))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ServiceStats))]
[JsonSerializable(typeof(IndexReport))]
[JsonSerializable(typeof(ActivityReport))]
internal sealed partial class Reports : JsonSerializerContext;

internal sealed partial class Repository
{
    // The service can decline a request before Execute reaches Query.
    // Count it like any other fallback and never log environment values.
    public Result? EnvironmentFallback(
        string reason = "Git environment changed") =>
        Fallback($"{reason}. Run '{Help.Command} restart'.");

    // Executing a local query can fetch objects or invoke a submodule's
    // arbitrary filters. Cache-only gitlink hits never pass this gate.
    private bool CanShareStatusEnvironment() =>
        !layout.HasPromisor &&
        (watch!.IndexStamp == default || !Index.HasGitlinks);

    // Even index-only queries can enter Incremental or Advance while
    // refreshing an existing worktree view. A listing alone cannot.
    private bool MayReconcileWorktree => records.Count != 0 || refresh != null;

    private Result Self(string[] args, bool sameEnvironment,
        bool retry = true)
    {
        static Result NoSnapshot() => Result.Failure(
            "worktree snapshots require USN journal access on this volume.");
        if (args is ["stats" or "status", ..]) return Stats(args.Contains("--json"));
        if (args is ["start"])
            return Result.Text(
                $"FastGit running (PID {Environment.ProcessId}).");
        if (args is ["snapshot"])
        {
            if (watch is { CanRetainWorktree: false }) return NoSnapshot();
            if (layout is null || !records.TryGetValue(layout.Untracked, out var last))
                return Result.Failure("no default snapshot. " +
                    $"Run '{Help.Command} cache rebuild'.");
            return Result.Ok(last.Render(StatusFormat.V2, true, layout.QuotePath));
        }
        if (args is ["cache", "invalidate"])
        {
            Reset();
            return Result.Text("Cache cleared.");
        }
        bool checksWorktree = args is ["verify", ..] or
            ["cache", "rebuild"] or ["check", "--", _] or ["index", "plan"];
        Result RequireOriginal() => Result.Failure(
            (args is ["verify", ..] ? "verification" : "inspection") +
            $" requires the original environment. Run '{Help.Command} restart'.");
        static Result FilterChanged() => Result.Failure(
            $"filter environment changed. Run '{Help.Command} restart'.");
        if (!sameEnvironment && watch != null && !layout.HasChanged)
        {
            if (layout.NeedsExactEnvironment &&
                (args[0] != "doctor" || MayReconcileWorktree))
                return FilterChanged();
            if (layout.HasPromisor && (checksWorktree || MayReconcileWorktree) ||
                checksWorktree && HasCurrentGitlinks)
                return RequireOriginal();
        }
        if (args is ["cache", "rebuild"]) Reset();
        EnsureFresh();
        if (!sameEnvironment && layout.NeedsExactEnvironment &&
            args[0] != "doctor")
            return FilterChanged();
        if (!sameEnvironment && checksWorktree && !CanShareStatusEnvironment())
            return RequireOriginal();
        var result = args switch
        {
            ["doctor", ..] => Stats(args.Contains("--json")),
            ["cache", "rebuild"] => watch!.CanRetainWorktree ? Rebuild() : NoSnapshot(),
            ["check", "--", var file] => CheckFile(file),
            ["index", "inspect", ..] => Inspect(args.Contains("--json")),
            ["index", "verify"] => Verify(false, false),
            ["index", "plan"] => Plan(),
            ["verify", ..] => Verify(true, args.Contains("--full")),
            _ => Result.Failure("unknown service command.", 2)
        };
        if (watch != null && DrainChanges() is { Any: true } changes)
        {
            DiscardUnverifiedWorktree();
            bool keep = CanReconcile(changes);
            if (keep) pending = changes;
            else Reset(changes.Reason);
            if (retry && (keep || changes.Lost &&
                changes.Paths.Count == 0 && !changes.Metadata))
                return Self(args, sameEnvironment, false);
            return Result.Failure("worktree changed during inspection. Try again.");
        }
        if (result.Code == 0 && args is ["verify", ..] or ["index", "verify"])
            verifiedAt = DateTime.UtcNow;
        return result;
    }

    private Result CheckFile(string file)
    {
        string full = Path.GetFullPath(file, root);
        string path = Path.GetRelativePath(root, full).Replace('\\', '/');
        if (path is "." or ".." || path.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(path) ||
            path.Split('/').Contains(".git", StringComparer.OrdinalIgnoreCase) || path.Contains(':'))
            return Result.Failure("specify a single worktree file.", 2);
        var probe = PathProbe.Read(full);
        bool tracked = Files.TryFind(path, out var e);
        string indexState = tracked ? Convert.ToHexStringLower(Index.ObjectId(e)) : "no stage-zero entry";
        string[] args = ["--literal-pathspecs", "status", "--porcelain=v1", "-uall", "--", path];
        var native = git.Read(args);
        var disk = git.Worktree(args);
        if (native.Code != 0 || disk.Code != 0 || native.Error.Length != 0 || disk.Error.Length != 0)
            return Result.Failure("cannot complete both Git checks.");
        string open = probe.IsDirectory ? "directory" :
            probe.Opened ? $"present ({probe.Bytes} bytes)" : "missing";
        string listing = probe.IsDirectory ? "directory" :
            probe.Listed ? "present" : "missing";
        bool reportedMissing = disk.Output.Length > 1 && disk.Output[1] == 'D';
        bool fileConflict = tracked && e.Mode is 0x81a4 or 0x81ed && !e.SkipWorktree && !e.AssumeValid &&
            probe.Opened == reportedMissing;
        bool disagree = fileConflict ||
            !native.Output.AsSpan().SequenceEqual(disk.Output) ||
            (probe.Opened || probe.IsDirectory) != probe.Listed;
        return Result.Text($"""
            Worktree: {root}
            Path: {GitPath.Quote(path, false)}
            Index: {indexState}
            Direct open: {open}
            Directory listing: {listing}
            Configured Git: {Display(native)}
            Uncached Git: {Display(disk)}
            Comparison: {(disagree ? "disagreement" : "consistent")}
            """, disagree ? 1 : 0);

        static string Display(Result r) => r.Output.Length == 0 ? "(no change reported)" : r.Utf8.TrimEnd('\n');
    }

    private Result Rebuild()
    {
        _ = Records(layout.Untracked);
        return Result.Text("Snapshot rebuilt.");
    }

    private Result Stats(bool json)
    {
        using var process = Process.GetCurrentProcess();
        var affinity = CpuAffinity.Current();
        var stats = new ServiceStats(true, Environment.ProcessId, root, Git.Executable, layout?.IndexPath,
            watch != null, watch?.HasJournal ?? false, hits, misses,
            fullScans, nativeScans, incrementalScans, indexTransitions,
            writerChecks, indexPrefetches, overflows, indexWrites,
            scannedDirectories, untrackedCandidates, scanFallback, generation,
            forwarded, lastFallback, lastGap, lastInvalidation,
            git.Calls, git.CpuSeconds,
            process.TotalProcessorTime.TotalSeconds, process.WorkingSet64,
            process.PrivateMemorySize64, GC.GetTotalAllocatedBytes(),
            observedAt, verifiedAt)
        {
            StartedAt = startedAt,
            DaemonVersion = Program.Version,
            PriorityClass = process.PriorityClass.ToString(),
            ProcessorAffinity = affinity.Mask,
            EfficiencyCoresOnly = affinity.EfficiencyOnly,
            BaselineStarts = baselineStarts,
            IdleTimeoutMs = this.IdleTimeoutMs,
            IdleEvictions = idleEvictions,
            CachedReplies = exact.Count + listings.Count,
            CachedReplyBytes = exact.Bytes + listings.Bytes,
            ReplyEvictions = exact.Evictions + listings.Evictions,
            BackgroundBatches = backgroundBatches,
            BackgroundStats = backgroundStats,
            CoalescedEvents = coalescedEvents,
            IgnoredWrites = ignoredWrites,
            JournalWrites = journalWrites,
            RecoveredDeletes = this.RecoveredDeletes,
            RecoveredDeletesFromMemory = priorMemoryRecoveries +
                (watch?.RecoveredDeletesFromMemory ?? 0),
            CachedOutsideParents = watch?.CachedOutsideParents ?? 0,
            OutsideParentHits = priorOutsideParentHits + (watch?.OutsideParentHits ?? 0),
            TransientDirectories = priorTransientDirectories + (watch?.TransientDirectories ?? 0),
            NtfsUnlinks = priorNtfsUnlinks + (watch?.NtfsUnlinks ?? 0),
            NtfsUnlinksFromHistory = priorNtfsUnlinksFromHistory +
                (watch?.NtfsUnlinksFromHistory ?? 0),
            JournalPagesPrefetched = priorJournalPagesPrefetched +
                (watch?.JournalPagesPrefetched ?? 0),
            JournalPagesReused = priorJournalPagesReused + (watch?.JournalPagesReused ?? 0),
            ImportedTrees = importedTrees,
            ScanBatches = scanBatches,
            AbortedScans = abortedScans,
            CandidateLimit = index == null ? null : StatScan.CandidateLimit(index.Entries.Length),
            MetadataCandidateLimit = index == null ? null : StatScan.MetadataLimit(index.Entries.Length),
            FailedDiscoveries = failedDiscoveries,
            LastGapDetail = lastGapDetail,
            RenewalBlocker = watch?.RenewalBlocker,
            RenewalDetail = ActivityEntry.SafeRenewalDetail(
                watch?.RenewalBlocker, watch?.RenewalDetail),
            LastRenewalBlocker = lastRenewalBlocker,
            LastRenewalDetail = lastRenewalDetail,
            WatchBufferBytes = watch?.BufferBytes ?? 0,
            PeakBatchBytes = Math.Max(peakBatchBytes,
                watch?.PeakBatchBytes ?? 0),
            PeakQueueBytes = Math.Max(peakQueueBytes,
                watch?.PeakQueueBytes ?? 0),
            StatScans = statScans,
            UntrackedScans = git.UntrackedScans,
            SharedReads = sharedReads,
            GitElapsedSeconds = git.ElapsedSeconds,
            IgnoreSeconds = git.IgnoreSeconds,
            TreeScanSeconds = treeScanSeconds
        };
        if (json) return Result.Text(JsonSerializer.Serialize(stats, Reports.Default.ServiceStats));
        return StatsDisplay.Text(stats, full: true);
    }

    private Result Inspect(bool json)
    {
        var info = new IndexReport(Index.Version, Index.HashLength == 20 ? "sha1" : "sha256", Index.ChecksumPresent,
            Index.Entries.Length, Index.Extensions.Select(e => e.Signature).ToArray());
        if (json) return Result.Text(JsonSerializer.Serialize(info, Reports.Default.IndexReport));
        return Result.Text($"""
            Index: {layout.IndexPath}
            Version: {info.Version}
            Entries: {info.Entries}
            Hash: {info.Hash}
            Checksum: {(info.ChecksumPresent ? "verified" : "skipped by Git")}
            Extensions: {string.Join(", ", info.Extensions)}
            """);
    }

    private Result Plan()
    {
        try
        {
            var plan = Files.Prepare();
            return Result.Text($"Stat refresh eligible. Updates: {plan.Updates.Length}, dirty: {plan.DirtyCount}. No index written.");
        }
        catch (NotSupportedException e)
        {
            return Result.Text($"Git delegation required: {e.Message}. No index written.");
        }
    }

    private static string DescribeDifference(byte[] disk, byte[] configured)
    {
        static string[] Lines(byte[] bytes) => System.Text.Encoding.UTF8.GetString(
            StatusRecords.Parse(bytes).Render(StatusFormat.V1, false, false)).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var observed = Lines(disk);
        var normal = Lines(configured);
        var lines = new List<string> { "Warning: configured Git status disagrees with the disk check." };
        lines.AddRange(observed.Except(normal).Take(10).Select(x => $"Disk only: {x}"));
        lines.AddRange(normal.Except(observed).Take(10).Select(x => $"Configured Git only: {x}"));
        return "\n" + string.Join('\n', lines);
    }

    private Result Verify(bool status, bool full)
    {
        byte[] expected = LsFiles.Render(Index, ["--stage", "-z"])!;
        var reference = git.Read("ls-files", "--stage", "-z");
        if (reference.Code != 0 || reference.Error.Length != 0 || !expected.AsSpan().SequenceEqual(reference.Output))
            return Mismatch("index");
        string note = "";
        if (status)
        {
            string mode = full ? "all" : layout.Untracked;
            var snapshot = Records(mode, strict: true);
            snapshot.ConfirmDeletions(root);
            var cached = snapshot.Render(StatusFormat.V2, true, layout.QuotePath);
            var official = git.Worktree("status", "--porcelain=v2", "-z",
                "--no-show-stash", $"--untracked-files={mode}");
            if (official.Code != 0 || official.Error.Length != 0 || !cached.AsSpan().SequenceEqual(official.Output))
                return Mismatch("status");
            if (full)
            {
                var configured = git.Read("status", "--porcelain=v2", "-z",
                    "--no-show-stash", "--untracked-files=all");
                if (configured.Code != 0 || configured.Error.Length > 0)
                    return Result.Failure("configured Git failed while checking the disk result.");
                if (!cached.AsSpan().SequenceEqual(configured.Output))
                    note = DescribeDifference(cached, configured.Output);
            }
        }
        return Result.Text($"Verified {Index.Entries.Length} index entries" + (status ? $" and {(full ? "all" : layout.Untracked)} status against uncached Git." : ".") + note);

        Result Mismatch(string target)
        {
            Reset();
            return Result.Failure($"Git {target} comparison failed. Cache cleared.");
        }
    }
}
