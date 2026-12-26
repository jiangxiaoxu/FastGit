using System.Threading.Channels;

namespace FastGit;

// The service and its optional USN authorization thread share a worktree.
// Only the consumer serializes events, takes the quota mutex or touches the
// log directory. No file handles survive a write.
internal sealed class ActivityWriter : IDisposable
{
    private readonly Channel<ActivityEntry> queue;
    private readonly Task worker;
    private long drops, sampleDrops;

    internal ActivityWriter(Action<ActivityEntry> save, int capacity = 128)
    {
        queue = Channel.CreateBounded<ActivityEntry>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });
        worker = Drain(save);
    }

    internal void Enqueue(ActivityEntry entry)
    {
        // TryWrite reports a full queue without waiting for the consumer.
        if (!queue.Writer.TryWrite(entry)) RecordLoss(entry, 1);
    }

    private void RecordLoss(ActivityEntry entry, long lost)
    {
        Interlocked.Add(ref drops, lost);
        if (entry.SampleDrops is > 0) Interlocked.Add(ref sampleDrops, entry.SampleDrops.Value);
    }

    private async Task Drain(Action<ActivityEntry> save)
    {
        await foreach (var entry in queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            long skipped = Interlocked.Exchange(ref drops, 0);
            entry.QueueDrops = skipped == 0 ? null : skipped;
            // USN authorization events cannot carry foreground sample fields.
            long samples = entry.Kind == "usn" ? 0 : Interlocked.Exchange(ref sampleDrops, 0);
            if (samples > 0) entry.SampleDrops = (entry.SampleDrops ?? 0) + samples;
            try { save(entry); }
            catch (Exception)
            {
                // The failed line never reported its drops. Keep those, the
                // line itself and any new drops since we started writing.
                RecordLoss(entry, skipped + 1);
            }
        }
    }

    public void Dispose()
    {
        queue.Writer.TryComplete();
        // This is the daemon exit path, after the last reply. A busy disk
        // must not prevent a stop or an installation from retiring us.
        worker.Wait(50);
    }
}
