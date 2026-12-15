using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FastGit;

internal sealed partial class Repository
{
    // A single request can replace the watch after a successful drain.
    private long RecoveredDeletes => priorRecoveredDeletes + (watch?.RecoveredDeletes ?? 0);

    // Take cheap counter snapshots on the service thread. Ordinary
    // fast hits without a monitoring incident never touch the log.
    internal Result? QueryWithActivity(Route route, bool compatible,
        bool sameEnvironment, NamedPipeServerStream pipe)
    {
        long start = Stopwatch.GetTimestamp();
        var cpu = Environment.CpuUsage.TotalTime;
        long calls = git.Calls, first = baselineStarts;
        long full = fullScans, native = nativeScans;
        long incremental = incrementalScans, gaps = overflows;
        long writes = indexWrites, declined = forwarded;
        long failures = failedDiscoveries;
        long ignored = ignoredWrites, recovered = journalWrites;
        long deletes = RecoveredDeletes;
        long batches = scanBatches, aborted = abortedScans;
        long imports = importedTrees;
        int? buffer = watch?.BufferBytes;
        double tree = treeScanSeconds, child = git.ElapsedSeconds;

        var reply = compatible ? Execute(route, sameEnvironment) :
            EnvironmentFallback();
        double ms = ActivityEntry.Since(start);
        long recoveredDeletes = RecoveredDeletes - deletes;
        bool error = reply != null &&
            ActivityEntry.IsError(route.Operation, reply.Code);
        if (ms < ActivityEntry.SlowMs && declined == forwarded &&
            full == fullScans && first == baselineStarts &&
            gaps == overflows && failures == failedDiscoveries &&
            recoveredDeletes <= 0 && !error && reply != null)
            return reply;

        try
        {
            int? caller = GetNamedPipeClientProcessId(pipe.SafePipeHandle,
                out int id) != 0 ? id : null;
            string? gap = overflows == gaps ? null :
                ActivityEntry.SafeReason(lastGap);
            // A background watch failure can discard a warm baseline
            // before the next query starts. Keep that reset's cause.
            string? invalidation = baselineStarts == first ||
                baselineStarts == 1 ? null :
                ActivityEntry.SafeReason(lastInvalidation);
            string? blocker = invalidation != null &&
                Observation.IsRenewalBlocker(lastRenewalBlocker)
                ? lastRenewalBlocker : null;
            string? fallback = forwarded != declined ?
                ActivityEntry.SafeReason(lastFallback) :
                reply == null ? "native route" : null;
            string? scan = failedDiscoveries == failures ? null :
                ActivityEntry.SafeReason(scanFallback);
            bool cold = first == 0 && baselineStarts != 0;
            var kind = fallback != null ? "fallback" :
                gap != null ? "gap" : baselineStarts != first ? "baseline" :
                fullScans != full || scan != null ? "scan" :
                error ? "error" :
                recoveredDeletes > 0 && ms < ActivityEntry.SlowMs ? "recovery" : "slow";
            string reason = fallback ?? gap ?? invalidation ?? scan ??
                (cold ? "cold start" : kind == "slow" ? "slow request" :
                kind == "error" ? "command failed" :
                kind == "recovery" ? "USN delete history verified" : "cache miss");
            new ActivityEntry(kind, ActivityEntry.SafeCommand(route.Command),
                ms, reason)
            {
                ClientPid = caller,
                Terminal = route.Terminal,
                Context = !compatible ? "incompatible" :
                    sameEnvironment ? "original" : "shared",
                CpuMs = (Environment.CpuUsage.TotalTime - cpu)
                    .TotalMilliseconds,
                GitMs = Math.Round((git.ElapsedSeconds - child) * 1000, 2),
                TreeMs = Math.Round((treeScanSeconds - tree) * 1000, 2),
                IndexEntries = index?.Entries.Length,
                Directories = treeScanSeconds > tree ? scannedDirectories :
                    null,
                GitCalls = git.Calls - calls,
                BaselineStarts = baselineStarts - first,
                NativeScans = nativeScans - native,
                FullScans = fullScans - full,
                IncrementalScans = incrementalScans - incremental,
                IgnoredWrites = ignoredWrites - ignored,
                JournalWrites = journalWrites - recovered,
                RecoveredDeletes = recoveredDeletes > 0 ? recoveredDeletes : null,
                ImportedTrees = importedTrees - imports,
                ScanBatches = scanBatches - batches,
                AbortedScans = abortedScans != aborted ? abortedScans - aborted : null,
                WatchBufferBytes = watch?.BufferBytes ?? buffer,
                PeakBatchBytes = peakBatchBytes,
                PeakQueueBytes = peakQueueBytes,
                IndexWrites = indexWrites - writes,
                Forwarded = forwarded - declined,
                Gaps = overflows - gaps,
                Journal = watch?.HasJournal,
                Gap = gap,
                GapDetail = gap == null ? null : ActivityEntry.SafeGapDetail(lastGapDetail),
                RenewalBlocker = blocker,
                RenewalDetail = ActivityEntry.SafeRenewalDetail(blocker, lastRenewalDetail),
                Invalidation = invalidation,
                ScanFallback = scan
            }.Save(root);
        }
        catch (Exception) { } // A completed request is never replayed.
        return reply;
    }

    [LibraryImport("kernel32.dll")]
    private static partial int GetNamedPipeClientProcessId(
        SafePipeHandle pipe, out int pid);
}
