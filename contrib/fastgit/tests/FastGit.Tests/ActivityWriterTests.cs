namespace FastGit;

public sealed class ActivityWriterTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task ABlockedSinkCannotHoldUpRequestsOrDaemonExit()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var saved = new List<ActivityEntry>();
        var first = new ActivityEntry("invalidate", "watch", 0, "worktree change");
        var second = new ActivityEntry("reject", "tracked", 0, "stale fill");
        var writer = new ActivityWriter(entry =>
        {
            saved.Add(entry);
            if (entry == first)
            {
                entered.SetResult();
                release.Wait();
            }
            else drained.SetResult();
        }, capacity: 1);

        try
        {
            var producer = Task.Run(() => writer.Enqueue(first));
            await entered.Task.WaitAsync(Timeout);
            await producer.WaitAsync(Timeout);
            await Task.Run(() =>
            {
                writer.Enqueue(second);
                for (int i = 0; i < 10_000; i++)
                    writer.Enqueue(new ActivityEntry("reject", "publish", 0, "stale fill"));
                writer.Dispose();
            }).WaitAsync(Timeout);
            Assert.False(drained.Task.IsCompleted);
        }
        finally { release.Set(); }

        await drained.Task.WaitAsync(Timeout);
        Assert.Equal([first, second], saved);
        Assert.Null(first.QueueDrops);
        Assert.Equal(10_000, second.QueueDrops);
    }

    [Fact]
    public async Task AFailedSaveDoesNotStopTheNextRecord()
    {
        var saved = new TaskCompletionSource<ActivityEntry>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new ActivityEntry("cache", "tracked", 0, "cold fill");
        var next = new ActivityEntry("invalidate", "watch", 0, "cache cleared");
        using var writer = new ActivityWriter(entry =>
        {
            if (entry == first) throw new IOException();
            saved.SetResult(entry);
        });
        writer.Enqueue(first);
        writer.Enqueue(next);
        Assert.Same(next, await saved.Task.WaitAsync(Timeout));
    }
}
