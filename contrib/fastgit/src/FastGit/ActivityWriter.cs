using System.Threading.Channels;

namespace FastGit;

// One producer per worktree. Only the consumer serializes events, takes the
// quota mutex or touches the log directory. No file handles survive a write.
internal sealed class ActivityWriter : IDisposable
{
    private readonly Channel<ActivityEntry> queue;
    private readonly Task worker;
    private long drops;

    internal ActivityWriter(Action<ActivityEntry> save, int capacity = 128)
    {
        queue = Channel.CreateBounded<ActivityEntry>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            SingleWriter = true,
            AllowSynchronousContinuations = false
        });
        worker = Drain(save);
    }

    internal void Enqueue(ActivityEntry entry)
    {
        // TryWrite reports a full queue without waiting for the consumer.
        if (!queue.Writer.TryWrite(entry)) Interlocked.Increment(ref drops);
    }

    private async Task Drain(Action<ActivityEntry> save)
    {
        await foreach (var entry in queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            long skipped = Interlocked.Exchange(ref drops, 0);
            if (skipped != 0) entry.QueueDrops = skipped;
            try { save(entry); }
            catch (Exception) { } // A failed diagnostic must not stop the next one.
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
