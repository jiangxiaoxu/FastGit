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
    public async Task AuthorizationEventsLeaveLostSamplesForTheNextOrdinaryRecord()
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failed = new ActivityEntry("foreground", "status", 10, "other") { SampleDrops = 3 };
        var ready = new ActivityEntry("usn", "watch", 0, "ready");
        var next = new ActivityEntry("service", "watch", 0, "stopped");
        using var writer = new ActivityWriter(entry =>
        {
            if (entry == failed) throw new IOException();
            if (entry == next) done.SetResult();
        });
        writer.Enqueue(failed);
        writer.Enqueue(ready);
        writer.Enqueue(next);
        await done.Task.WaitAsync(Timeout);
        Assert.Equal(1, ready.QueueDrops);
        Assert.Null(ready.SampleDrops);
        Assert.Null(next.QueueDrops);
        Assert.Equal(3, next.SampleDrops);
    }

    [Fact]
    public async Task FailedSavesAndOverflowsAreReportedOnceOnTheNextSuccessfulRecord()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var saved = new List<ActivityEntry>();
        var first = new ActivityEntry("cache", "tracked", 0, "cold fill") { SampleDrops = 3 };
        var second = new ActivityEntry("reject", "tracked", 0, "stale fill") { SampleDrops = 5 };
        var next = new ActivityEntry("invalidate", "watch", 0, "cache cleared");
        var last = new ActivityEntry("cache", "directory", 0, "cold fill");
        using var writer = new ActivityWriter(entry =>
        {
            if (entry == first)
            {
                entered.SetResult();
                release.Wait();
                throw new IOException();
            }
            if (entry == second) throw new IOException();
            saved.Add(entry);
            if (entry == last) drained.SetResult();
        }, capacity: 3);

        writer.Enqueue(first);
        try
        {
            await entered.Task.WaitAsync(Timeout);
            writer.Enqueue(second);
            writer.Enqueue(next);
            writer.Enqueue(last);
            writer.Enqueue(new ActivityEntry("reject", "publish", 0, "stale fill") { SampleDrops = 7 });
        }
        finally { release.Set(); }

        await drained.Task.WaitAsync(Timeout);
        Assert.Equal([next, last], saved);
        Assert.Equal(2, second.QueueDrops);
        Assert.Equal(3, next.QueueDrops);
        Assert.Equal(15, next.SampleDrops);
        Assert.Null(last.QueueDrops);
        Assert.Null(last.SampleDrops);
    }
}
