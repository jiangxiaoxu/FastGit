using static FastGit.JournalFence;

namespace FastGit;

internal sealed partial class JournalFence
{
    internal readonly record struct DeleteMetrics(int Files, int Pending, int Reused, int Attempts,
        long RetainedBytes, long LookbackBytes, long ReadBytes, string Stage);

    internal DeleteMetrics? LastDeletes { get; private set; }
    // Only a successful drain of both notification queues can claim an
    // index recovery. Keep the original stage for a later gap in this batch.
    private DeleteMetrics? confirmedIndex;
    internal DeleteMetrics? CompletedDeletes => confirmedIndex ?? LastDeletes;

    // A mixed deletion or an unresolvable parent can stop a drain before
    // ConfirmDeletes. Distinguish this from a failed or exhausted replay.
    private void RecordDeleteBatch(DeferredDeletes? deletes, DeferredDeletes? pending,
        Watermark start, Watermark end)
    {
        if (LastDeletes == null && deletes is { Count: > 0 })
            LastDeletes = new DeleteRead(deletes.Count, pending?.Count ?? 0, start.Next, end).Result;
    }

    internal sealed class DeleteRead(int files, int pending, long start, Watermark end)
    {
        private long lookback;
        private int attempts;
        internal int Reused;
        internal long Bytes;
        internal string Stage = "capture";
        internal string? IndexStage;

        internal void Begin(long first)
        {
            lookback = Math.Max(lookback, start - first);
            attempts++;
        }

        internal DeleteMetrics Result => new(files, pending, Reused, attempts,
            end.Next - end.First, lookback, Bytes, Stage);
    }
}

internal sealed partial class DeferredDeletes
{
    internal const int Recent = 512 * 1024, Earlier = 4 * 1024 * 1024;

    // Require the same prefix as the first complete replay would read.
    // Choose one window for the whole group. A younger ID may have been
    // used before CREATE inside the window needed by an older file.
    internal bool RestoreWindow(DeferredDeletes pending, long start,
        Watermark end, int maxHistory)
    {
        long earliest = long.MaxValue;
        foreach (var id in files.Keys)
        {
            if (!pending.files.TryGetValue(id, out var saved) || !saved.Complete)
                return false;
            earliest = Math.Min(earliest, saved.Born);
        }
        var uncropped = end with { First = 0 };
        int distance = ReplayStart(start, uncropped, Recent) <= earliest ? Recent :
            ReplayStart(start, uncropped, Earlier) <= earliest ? Earlier : maxHistory;
        return Restore(pending, start, end, distance);
    }
}
