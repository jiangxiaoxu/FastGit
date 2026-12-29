using static FastGit.TemporaryService;

namespace FastGit;

[Collection("Volume journal")]
public sealed class TemporaryServiceTests
{
    private const string Temp = @"D:\scratch", Root = @"D:\scratch\tool\repo";
    private static readonly Task Listening = new TaskCompletionSource().Task;

    [Fact]
    public void OnlyStrictDescendantsOfConfiguredTemporaryDirectoriesQualify()
    {
        Assert.NotNull(Create(Root, null, null, null, "relative", "d:/Scratch/"));
        Assert.NotNull(Create(Root, null, null, @"D:\other\..\scratch"));
        Assert.Null(Create(Root, null, null));
        Assert.Null(Create(Root, null, null, @"D:\", "D:scratch", "D:\\scratch\0"));
        Assert.Null(Create(Temp + "\\", null, null, Temp));
        Assert.Null(Create(Temp + @"-work\repo", null, null, Temp));
        Assert.Null(Create(Temp + @"\..\work\repo", null, null, Temp));
        Assert.Null(Create(Root, null, Temp, Temp));
        Assert.Null(Create(Root, null, @"D:\scratch\home", Temp));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("1500")]
    [InlineData("invalid")]
    [InlineData("")]
    public void ExplicitCachePolicyKeepsTheProcess(string value) =>
        Assert.Null(Create(Root, value, null, Temp));

    private static TemporaryService Started()
    {
        var policy = Create(Root, null, null, Temp)!;
        policy.Request(ServiceCommand.Begin, 0);
        return policy;
    }

    [Fact]
    public void ExplicitStartOrRebuildPinsAnAlreadyRunningService()
    {
        foreach (var command in new[] { ServiceCommand.Start, ServiceCommand.Rebuild })
        {
            using var policy = Started();
            policy.Request(command, 1);
            policy.Request(ServiceCommand.Begin, 2);
            Assert.False(policy.CheckIdle(2 * IdleMs, 1, false, Listening, []));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(64)]
    public void RequestsExtendTheDeadlineButStatsDoNot(int entries)
    {
        using var policy = Started();
        Assert.True(IdleMs > CacheFills.LifetimeMs);
        Assert.False(policy.CheckIdle(IdleMs - 1, entries, false, Listening, []));
        policy.Request(ServiceCommand.Publish, IdleMs - 1);
        policy.Request(ServiceCommand.Stats, IdleMs + 1);
        Assert.False(policy.CheckIdle(2 * IdleMs - 2, entries, false, Listening, []));
        Assert.True(policy.CheckIdle(2 * IdleMs - 1, entries, false, Listening, [Task.CompletedTask]));
        // No tight loop if the on-disk index could not be confirmed.
        Assert.False(policy.CheckIdle(2 * IdleMs, entries, false, Listening, []));
        Assert.True(policy.CheckIdle(3 * IdleMs, entries, false, Listening, []));
    }

    [Fact]
    public void ObservingALargeIndexPermanentlyProtectsTheService()
    {
        using var policy = Started();
        Assert.False(policy.CheckIdle(1, 65, false, Task.CompletedTask, []));
        policy.Request(ServiceCommand.Begin, 2);
        Assert.False(policy.CheckIdle(2 * IdleMs, 1, false, Listening, []));
    }

    [Fact]
    public void RebuildsTransfersAndArrivingClientsBlockExit()
    {
        using var policy = Started();
        Assert.False(policy.CheckIdle(IdleMs, 1, true, Listening, []));
        Assert.False(policy.CheckIdle(2 * IdleMs, 1, false, Listening, [Listening]));
        Assert.False(policy.CheckIdle(3 * IdleMs, 1, false, Task.CompletedTask, []));
        Assert.True(policy.CheckIdle(3 * IdleMs, 1, false, Listening, []));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AConnectionThatWinsTheCancellationRaceMustBeServed(bool accepted)
    {
        string name = $"fastgit-test-{Guid.NewGuid():N}";
        using var listening = new CancellationTokenSource();
        var connection = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool visible = false;
        using var registration = listening.Token.Register(() =>
        {
            visible = Retiring(name);
            if (accepted) connection.SetResult();
            else connection.SetCanceled();
        });
        using (var policy = Started())
        {
            Assert.True(policy.CheckIdle(IdleMs, 1, false, Listening, []));
            Assert.False(policy.CancelAccept(name, Task.CompletedTask, listening));
            Assert.False(listening.IsCancellationRequested);
            Assert.False(Retiring(name));
            policy.Request(ServiceCommand.Stats, IdleMs);
            Assert.True(policy.CheckIdle(IdleMs, 1, false, Listening, []));
            Assert.Equal(!accepted, policy.CancelAccept(name, connection.Task, listening));
            Assert.True(visible);
            Assert.Equal(!accepted, Retiring(name));
            Assert.False(Retiring(name + "-other"));
            if (accepted)
            {
                policy.Request(ServiceCommand.Stats, IdleMs);
                Assert.True(policy.CheckIdle(IdleMs, 1, false, Listening, []));
            }
        }
        Assert.False(Retiring(name));
    }

    [Fact]
    public void SlowClientsNoticeRetirementEvenAfterSeveralConnectionTimeouts()
    {
        foreach (var command in new[] { ServiceCommand.Begin, ServiceCommand.Publish, ServiceCommand.Stats,
                     ServiceCommand.Stop, ServiceCommand.Start, ServiceCommand.Rebuild })
        {
            string name = $"fastgit-test-{Guid.NewGuid():N}";
            using var running = new Mutex(false, name, Service.UserScope);
            var waits = new List<int>();
            Assert.False(Service.WaitForExisting(name, command, long.MaxValue, wait =>
            {
                waits.Add(wait);
                Assert.InRange(waits.Count, 1, 4);
                if (waits.Count == 4) running.Dispose();
                throw new TimeoutException();
            }));
            Assert.Equal([100, 200, 250, 250], waits);
        }
    }

    [Fact]
    public void OnlyPassiveManagementCanJoinAPendingStartupWithoutAMutex()
    {
        string name = $"fastgit-test-{Guid.NewGuid():N}";
        using var pending = Service.Rebuild.Reserve(name, out _);
        foreach (var command in new[] { ServiceCommand.Stats, ServiceCommand.Stop })
            Assert.True(Service.WaitForExisting(name, command, long.MaxValue, _ => { }));
        Assert.False(Service.WaitForExisting(name, ServiceCommand.Begin, long.MaxValue,
            _ => Assert.Fail("A foreground reader must not wait for a startup.")));
        Assert.Throws<TimeoutException>(() => Service.WaitForExisting(name, ServiceCommand.Stats,
            Environment.TickCount64, _ => Assert.Fail("An expired budget permits no further connection.")));
        pending.Set();
        Assert.False(Service.WaitForExisting(name, ServiceCommand.Stop, long.MaxValue,
            _ => Assert.Fail("The service has gone.")));
    }

    [Fact]
    public void IdleInspectionNeverPublishesAReplacementOrInvalidatesTickets() =>
        RepositoryFixture.WithIndex((repo, view) =>
        {
            Assert.Null(repo.IdleIndexEntries());
            var ticket = repo.Begin(1, view)!;
            Assert.Equal(1, repo.IdleIndexEntries());
            using (File.Open(view.IndexPath, FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.Null(repo.IdleIndexEntries());
            Assert.True(repo.Publish(1, ticket.Token, [1], []));
            repo.ApplyChanges(new(true, false, []));
            Assert.Equal(1, repo.IdleIndexEntries());
            Assert.NotNull(repo.Begin(2, view));
            Replace(view.IndexPath, IndexFixture.Create(2, [IndexFixture.Entry("a"), IndexFixture.Entry("b")]));
            Assert.Equal(2, repo.IdleIndexEntries());
            Assert.Equal(1, repo.RebuildState.Entries);
            repo.Execute(new(view.Root, ["cache", "invalidate"]));
            Assert.Equal(2, repo.IdleIndexEntries());
            Assert.Equal(0, repo.RebuildState.Entries);
            File.Move(view.IndexPath, view.IndexPath + ".bak");
            Assert.Null(repo.IdleIndexEntries());
        });

    [Fact]
    public void ReplacementsMustBeSmallCompleteAndSupported() =>
        RepositoryFixture.WithIndex((repo, view) =>
        {
            Assert.NotNull(repo.Begin(1, view));
            var entries = Enumerable.Range(0, 65).Select(i => IndexFixture.Entry($"f{i:D2}")).ToArray();
            Replace(view.IndexPath, IndexFixture.Create(2, entries[..64]));
            Assert.Equal(64, repo.IdleIndexEntries());
            Replace(view.IndexPath, IndexFixture.Create(2, entries));
            Assert.Null(repo.IdleIndexEntries());
            Replace(view.IndexPath, IndexFixture.Create(2, [], extensions: IndexFixture.Extension("link", [])));
            Assert.Null(repo.IdleIndexEntries());
            Replace(view.IndexPath, IndexFixture.Create(2, [], extensions:
                IndexFixture.Extension("TEST", new byte[64 * 1024])));
            Assert.Null(repo.IdleIndexEntries());
            var damaged = IndexFixture.Create(2, []);
            damaged[^1] ^= 1;
            Replace(view.IndexPath, damaged);
            Assert.Null(repo.IdleIndexEntries());
        });

    private static void Replace(string path, byte[] bytes)
    {
        File.WriteAllBytes(path + ".lock", bytes);
        File.Move(path + ".lock", path, overwrite: true);
    }
}
