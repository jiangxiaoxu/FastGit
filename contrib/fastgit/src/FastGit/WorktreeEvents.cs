using System.ComponentModel;
using System.Diagnostics;

namespace FastGit;

internal sealed class ScanInterruption(string reason, bool gap = false,
    string? detail = null) : Exception(reason)
{
    public bool Gap { get; } = gap;
    public string? Detail { get; } = detail;
}

internal sealed partial class Repository
{
    private long backgroundBatches, backgroundStats, coalescedEvents;
    private long scanBatches, abortedScans;
    private long statScans, baselineStarts, sharedReads;
    private readonly DateTime startedAt = DateTime.UtcNow;

    // The service thread owns the handles. No worker can outlive a
    // replaced index or watch. Always ask again after a foreground call.
    public WaitHandle[]? WatchSignals =>
        watch is { CanCollect: true } ? watch.Signals : null;

    public void CollectNotifications()
    {
        if (watch == null) return;
        long start = Stopwatch.GetTimestamp();
        try
        {
            coalescedEvents += watch.Collect();
            warmJournal = true;
            backgroundBatches++;
        }
        catch (Exception e) when (e is IOException or Win32Exception or
            UnauthorizedAccessException)
        {
            // Abandon the baseline before accepting another query.
            const string reason = "background notification read failed";
            lastGap = reason;
            lastGapDetail = null;
            overflows++;
            Reset(reason);
            new ActivityEntry("gap", "watch", ActivityEntry.Since(start),
                reason) { Gap = reason, Gaps = 1 }.Save(root);
        }
    }

    // A large scan can run for seconds. Keep rearming completed watches
    // on their owning thread. The worker has sole use of the snapshot
    // and Git until joined. Only the foreground drain advances the USN
    // cursor or interprets queued notifications.
    private T ScanWithNotifications<T>(Func<CancellationToken, T> read,
        bool interruptible = false)
    {
        if (watch is not { CanCollect: true } current ||
            index is not { Entries.Length: > 4096 }) return read(default);
        using var stop = interruptible ? new CancellationTokenSource() : null;
        using var scan = Task.Run(() => read(stop?.Token ?? default));
        ScanInterruption? interruption = null;
        T result;
        try
        {
            var done = ((IAsyncResult)scan).AsyncWaitHandle;
            WaitHandle[] handles = [done, .. current.Signals];
            long nextCheck = Environment.TickCount64 + 1000;
            JournalFence.ScanProgress progress = default;
            while (current.CanCollect || stop != null)
            {
                int timeout = stop == null ? Timeout.Infinite :
                    (int)Math.Max(0, nextCheck - Environment.TickCount64);
                int ready = current.CanCollect ? WaitHandle.WaitAny(handles, timeout)
                    : done.WaitOne(timeout) ? 0 : WaitHandle.WaitTimeout;
                if (ready == 0) break;
                if (ready != WaitHandle.WaitTimeout)
                {
                    coalescedEvents += current.Collect();
                    scanBatches++;
                }
                if (stop == null || Environment.TickCount64 < nextCheck) continue;
                interruption = current.CheckScan(ref progress);
                if (interruption != null)
                {
                    stop.Cancel();
                    break;
                }
                nextCheck = Environment.TickCount64 + 1000;
            }
        }
        finally
        {
            // Never let a task outlive the watch or a reused index.
            try { result = scan.GetAwaiter().GetResult(); }
            catch (Exception e) when (interruption != null &&
                (CanReadBaseline(e) || e is OperationCanceledException cancelled &&
                    cancelled.CancellationToken == stop!.Token))
            {
                throw interruption;
            }
        }
        // The worker can finish a synchronous Git call just after the
        // baseline failed validation. Discard that result as well.
        if (interruption != null) throw interruption;
        return result;
    }

    private Dictionary<string, WorktreeFiles.Probe>? statPreviews;
    private int previewed;
    private bool warmJournal;

    private void ClearPreviews()
    {
        statPreviews = null;
        previewed = 0;
        warmJournal = false;
    }

    private bool CanInspect => watch != null &&
        previewed < watch.CollectedPaths.Length &&
        statPreviews is not { Count: >= 512 };

    // Work in small slices. The service checks for readers, writers,
    // shutdown and new notifications between consecutive slices.
    public bool CanWarm => CanWarmPaths || warmJournal;

    private bool CanWarmPaths =>
        index != null && records.Count != 0 && pending == null &&
        (CanInspect || index.Entries.Length > 4096 &&
            untracked is not { Ready: true });

    public void Warm()
    {
        if (!CanWarmPaths)
        {
            warmJournal = watch?.WarmJournal() == true;
            return;
        }
        if (CanInspect)
        {
            PreviewChanges();
            return;
        }
        untracked ??= new UntrackedPaths(Index, defer: true);
        untracked.Prepare(Index, 2048);
    }

    // Only inspect file metadata. No Git, content reads, filter
    // execution or changes to a published snapshot on the idle path.
    private void PreviewChanges()
    {
        var paths = watch!.CollectedPaths;
        int end = Math.Min(previewed + 32, paths.Length);
        int remaining = 4;
        while (previewed < end && remaining != 0 && CanInspect)
        {
            var item = paths[previewed++];
            if (item.Kind != ChangeKind.Modified ||
                statPreviews?.ContainsKey(item.Path) == true ||
                !Files.TryFind(item.Path, out var entry) ||
                !Files.IsRegular(entry)) continue;
            remaining--;
            try
            {
                var stat = Files.InspectStat(entry);
                statPreviews ??= new(StringComparer.Ordinal);
                statPreviews.Add(item.Path, stat);
                backgroundStats++;
            }
            catch (Exception e) when (e is IOException or
                UnauthorizedAccessException or NotSupportedException or
                ArgumentException or Win32Exception)
            {
                // The foreground still has the original notification.
            }
        }
    }

    // After the journal check, combine structural changes as well.
    // Retain the strongest evidence for each exact spelling. A rename
    // or replacement must never turn into an in-place content edit.
    private void Coalesce(List<PathChange> paths)
    {
        if (paths.Count < 2) return;
        var positions = new Dictionary<string, int>(StringComparer.Ordinal);
        int kept = 0;
        for (int i = 0; i < paths.Count; i++)
        {
            var item = paths[i];
            if (positions.TryAdd(item.Path, kept))
                paths[kept++] = item;
            else if (item.Kind != ChangeKind.Modified)
                paths[positions[item.Path]] = item;
        }
        int duplicates = paths.Count - kept;
        coalescedEvents += duplicates;
        paths.RemoveRange(kept, duplicates);
    }
}
