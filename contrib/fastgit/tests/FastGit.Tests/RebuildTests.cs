using System.Text.Json;

namespace FastGit;

[Collection("Volume journal")]
public sealed class RebuildTests
{
    private static CacheRequest Tracked(CacheRequest view)
    {
        byte[] key = new byte[CacheProtocol.KeySize];
        key[0] = 2;
        key[4] = key[8] = 1;
        key[10] = 2;
        return view with { Kind = CacheKind.Tracked, Key = key };
    }

    private static ServiceStats Stats(Repository repo, CacheRequest view) =>
        JsonSerializer.Deserialize(repo.Execute(new(view.Root, ["stats", "--json"])).Output,
            Reports.Default.ServiceStats)!;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IntermediateBatchesRetainEveryChangeFromTheOriginalTicket(bool hit)
    {
        var cache = new TrackedCache(GitIndex.Parse(IndexFixture.Create(2,
            [IndexFixture.Entry("one"), IndexFixture.Entry("two")])));
        var fills = new CacheFills(historyBudget: 2048);
        var token = fills.Begin(15, CacheKind.Tracked, "key", hit);
        fills.Observe(1u);
        var first = new PathChange("one", ChangeKind.Modified);
        var next = new PathChange("two", ChangeKind.Removed);
        fills.Observe([first]);
        Assert.Null(fills.TakePublication(2, token, true, cache, out _));
        Assert.NotNull(fills.TakePublication(15, token, true, cache, out var before));
        Assert.True(before.Files.SetEquals([1u]));
        Assert.Equal(new byte[] { 1 }, before.Blocked);
        fills.Observe(2u);
        fills.Observe([next]);
        Assert.NotNull(fills.TakePublication(15, token, true, cache, out var after));
        Assert.True(after.Files.SetEquals([1u, 2u]));
        Assert.Equal(new byte[] { 3 }, after.Blocked);
        Assert.Same(before.Blocked, after.Blocked);
        Assert.Same(before.Files, after.Files);
        fills.Observe(3u);
        Assert.NotNull(fills.TakePublication(15, token, false, cache, out var final));
        Assert.True(final.Files.SetEquals([1u, 2u, 3u]));
        Assert.Equal(new byte[] { 3 }, final.Blocked);
        Assert.True(final.HasPaths);
        Assert.Null(fills.TakePublication(15, token, true, cache, out _));

        token = fills.Begin(15, CacheKind.Tracked, "key", hit);
        fills.Observe(1u);
        Assert.NotNull(fills.TakePublication(15, token, true, cache, out var fresh));
        Assert.False(fresh.HasPaths);
        fills.Observe([new(new string('a', 1024), ChangeKind.Modified)]);
        Assert.Null(fills.TakePublication(15, token, true, cache, out _));
        Assert.Null(fills.TakePublication(15, token, false, cache, out _));
    }

    [Fact]
    public void APreviewCannotOutliveTheOriginalHistoryOrIndex()
    {
        var cache = new TrackedCache(GitIndex.Parse(IndexFixture.Create(2, [IndexFixture.Entry("one")])));
        var fills = new CacheFills(historyBudget: 2048);
        var old = fills.Begin(1, CacheKind.Tracked, "stat", false);
        fills.Observe([new(new string('a', 500), ChangeKind.Added)]);
        Assert.NotNull(fills.TakePublication(1, old, true, cache, out var unknown));
        Assert.True(unknown.HasPaths);
        Assert.Equal(new byte[] { 0 }, unknown.Blocked);
        var fresh = fills.Begin(2, CacheKind.Tracked, "stat", false);
        fills.Observe(7u);
        Assert.NotNull(fills.TakePublication(1, old, true, cache, out _));
        // The cursor advanced into the new batch but the old start must
        // still lose the entire ticket when the first batch is evicted.
        fills.Observe([new(new string('b', 400), ChangeKind.Removed)]);
        Assert.Null(fills.TakePublication(1, old, false, cache, out _));
        Assert.NotNull(fills.TakePublication(2, fresh, true, cache, out var retained));
        Assert.True(retained.Files.SetEquals([7u]));
        fills.Clear();
        cache.Transition(GitIndex.Parse(IndexFixture.Create(2, [IndexFixture.Entry("other")])), ["one", "other"]);
        Assert.Null(fills.TakePublication(2, fresh, false, cache, out _));
        var replacement = fills.Begin(2, CacheKind.Tracked, "stat", false);
        Assert.NotNull(fills.TakePublication(2, replacement, true, cache, out var empty));
        Assert.Empty(empty.Files);
        Assert.False(empty.HasPaths);
        fills.Begin(3, CacheKind.Directory, "dir", false, started: System.Diagnostics.Stopwatch.GetTimestamp() +
            System.Diagnostics.Stopwatch.Frequency * (CacheFills.LifetimeMs / 1000 + 1));
        Assert.Null(fills.TakePublication(2, replacement, false, cache, out _));
    }

    [Fact]
    public void ProgressRequiresTheWorkerAndNeverSuppliesAPublicationTicket() =>
        RepositoryFixture.WithIndex((repo, view) =>
        {
            var query = Tracked(view) with { Command = 1 };
            var encoded = CacheProtocol.Encode(query);
            Assert.Equal((int)CacheKind.Tracked, System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(encoded));
            Assert.Equal(0, query.Key[^1]);
            var parsed = CacheProtocol.Decode(encoded);
            Assert.Equal(1, parsed.Command);
            Assert.Equal(query.Key, parsed.Key);
            encoded[^1] = 10;
            Assert.Throws<InvalidDataException>(() => CacheProtocol.Decode(encoded));
            var batch = new CacheHeader((int)ServiceCommand.RebuildProgress, 20, Token: Guid.NewGuid());
            Assert.True(batch.ValidRequest());
            Assert.False((batch with { Token = default }).ValidRequest());
            Assert.False((batch with { Extra = 1 }).ValidRequest());
            Assert.False((batch with { Length = 0 }).ValidRequest());
            Assert.False((batch with { Length = 19 }).ValidRequest());
            Assert.False((batch with { Length = 5 * 1024 * 1024 }).ValidRequest());
            var read = new CacheHeader((int)ServiceCommand.RebuildRead, encoded.Length);
            Assert.True(read.ValidRequest());
            Assert.False((read with { Token = batch.Token }).ValidRequest());
            var bitmap = new CacheHeader(0, Length: 1, Hit: true, Sample: true);
            Assert.False(bitmap.ValidReply(query));
            Assert.True(bitmap.ValidReply(query, progress: true));
            Assert.False((bitmap with { Sample = false }).ValidReply(query, progress: true));
            Assert.False((bitmap with { Token = batch.Token }).ValidReply(query, progress: true));
            Assert.False((bitmap with { Extra = 1 }).ValidReply(query, progress: true));
            Assert.False((bitmap with { Length = 2 }).ValidReply(query, progress: true));
            Assert.False(bitmap.ValidReply(view, progress: true));
            Assert.Null(repo.BorrowProgress(1, query));
            var regular = repo.Begin(1, query);
            if (regular == null) return;
            Assert.False(repo.Publish(1, regular.Token, new byte[20], [], progress: true));
            using var incomplete = new MemoryStream(new byte[19]);
            Assert.Throws<EndOfStreamException>(() => Service.ReceivePublish(repo, 1, incomplete,
                batch with { Token = regular.Token }, default));
            Assert.True(repo.Publish(1, regular.Token, new byte[20], []));
            Assert.Null(repo.BorrowProgress(1, query));
        });

    [Fact]
    public void OneColdReaderSchedulesWorkAndAllOtherRequestsStayNative() =>
        RepositoryFixture.WithIndex((_, view) =>
        {
            var tracked = Tracked(view) with { Command = 1 };
            string name = Service.Id(view.Root, FileIdentity.At(view.Root)!.Value);
            var events = new List<ActivityEntry>();
            using var job = new Service.Rebuild(name, log: events.Add);
            using var repo = new Repository(view.Root, rebuild: job);
            int owner = Environment.ProcessId;
            Assert.False(Service.Rebuild.Busy(name));
            Assert.Same(CacheReply.Rebuilding, repo.Begin(owner, tracked));
            Assert.True(job.Active);
            Assert.False(job.Signal!.WaitOne(0));
            Assert.Null(job.Pid); // The caller still owns the foreground scan.
            Assert.True(Service.Rebuild.Busy(name));
            Assert.False(Service.Rebuild.HasProgress(name));
            Assert.Null(repo.BorrowProgress(owner + 1, tracked));
            var queuedEvent = Assert.Single(events);
            Assert.Equal("tracked", queuedEvent.TriggerKind);
            Assert.Equal("status", queuedEvent.TriggerCommand);
            Assert.Equal("all", queuedEvent.TriggerPlan);
            Assert.Null(queuedEvent.OwnerExitCode);
            Assert.Null(queuedEvent.WorkerExitCode);
            var seed = view with { Kind = CacheKind.Seed, Key = [] };
            var lookup = view with
            {
                Kind = CacheKind.Lookup, Version = view.Version.Metadata, Key = [0, (byte)'a']
            };
            foreach (var request in new[] { tracked, view, lookup, seed })
                Assert.Same(CacheReply.Rebuilding, repo.Begin(owner + 1, request));
            Assert.Null(repo.Begin(owner, tracked, worker: true));
            Assert.Null(repo.Begin(owner + 1, view, worker: true));
            Assert.Null(repo.WriterHints(view.IndexPath, owner));
            Assert.False(repo.Publish(owner, Guid.NewGuid(), [1], []));
            repo.Prefetch();
            var queued = Stats(repo, view);
            Assert.True(queued.Rebuilding);
            Assert.Equal(1, queued.RebuildsStarted);
            Assert.Equal(5, queued.RebuildBypasses);
            Assert.Equal(0, queued.Hits + queued.Misses);
            Assert.False(queued.Watching);
            Assert.Null(queued.IndexPath);

            repo.Execute(new(view.Root, ["cache", "invalidate"]));
            Assert.False(job.Active);
            Assert.False(Service.Rebuild.Busy(name));
            Assert.Null(job.Signal);
            Assert.Null(events[^1].FirstVerifiedMs);
            Assert.Null(events[^1].ProgressBatches);
            Assert.Equal(1, job.Failed);
            Assert.Same(CacheReply.Rebuilding, repo.Begin(owner, tracked));
            Assert.Equal(2, job.Started);
        });

    [Fact]
    public void GapRecordsTheCurrentReaderIndependentlyOfTheSavedPlan() =>
        RepositoryFixture.WithIndex((_, view) =>
        {
            var events = new List<ActivityEntry>();
            using var job = new Service.Rebuild(Guid.NewGuid().ToString("N"), log: events.Add);
            var plan = Tracked(view) with { Command = 1 };
            Check(plan with { Command = 3 }, "diff");
            Check(view with { Kind = CacheKind.Seed, Key = [] }, "ls-files");
            Check(view, null);
            Check(null, null);

            void Check(CacheRequest? reader, string? name)
            {
                events.Clear();
                job.QueueGap(reader == null ? 0 : Environment.ProcessId, plan, reader);
                Assert.Equal("queued", Assert.Single(events).Reason);
                job.Cancel();
                Assert.Equal("cancelled", events[^1].Reason);
                Assert.All(events, row =>
                {
                    Assert.Equal("monitoring gap", row.Trigger);
                    Assert.Equal("tracked", row.TriggerKind);
                    Assert.Equal("all", row.TriggerPlan);
                    Assert.Equal(name, row.TriggerCommand);
                });
            }
        });

    [Fact]
    public void ColdStartReservesOneSlotUntilTheDaemonTakesOver() =>
        RepositoryFixture.WithIndex((unused, view) =>
        {
            string name = Service.Id(view.Root, FileIdentity.At(view.Root)!.Value);
            using var first = Service.Rebuild.Reserve(name, out bool created);
            Assert.True(created);
            using var second = Service.Rebuild.Reserve(name, out bool duplicate);
            Assert.False(duplicate);
            Assert.False(second.WaitOne(0));
            using var job = new Service.Rebuild(name, DateTime.UtcNow.ToFileTimeUtc());
            Assert.True(Service.Rebuild.Busy(name));
            using var repo = new Repository(view.Root, rebuild: job);
            var tracked = Tracked(view);
            byte[] data = CacheProtocol.Encode(tracked);
            byte[] build = Enumerable.Range(1, CacheHeader.BuildSize).Select(i => (byte)i).ToArray();
            byte[] frame = [.. new byte[CacheHeader.Size], .. build, .. data];
            new CacheHeader((int)ServiceCommand.Begin, data.Length).Write(frame);
            string start = Service.EncodeInitial(name, Environment.ProcessId, frame, out var tag);
            Assert.Null(Service.DecodeInitial(start, name + "other", build, out _));
            Assert.Null(Service.DecodeInitial(start, name, new byte[build.Length], out _));
            Assert.Null(Service.DecodeInitial(start + "!", name, build, out _));
            Assert.Null(Service.DecodeInitial(Service.EncodeInitial(name, 0, frame, out _), name, build, out _));
            Assert.Null(Service.DecodeInitial(Service.EncodeInitial(name, 1, frame[..^1], out _), name, build, out _));
            var request = Service.DecodeInitial(start, name, build, out var owner);
            Assert.NotNull(request);
            Assert.Equal(tracked.Key, request.Key);
            Assert.Equal(tracked with { Key = request.Key }, request);
            Assert.Equal(Environment.ProcessId, owner.Pid);
            Assert.True(owner.IssuedAt > 0);
            Assert.Equal(ForegroundSamples.IdAt(DateTime.FromFileTimeUtc(owner.IssuedAt)), tag.Id);
            Assert.Equal(owner.Pid, tag.Owner);
            Assert.Same(CacheReply.Rebuilding, repo.Begin(owner.Pid, request));
            Assert.False(first.WaitOne(0));
            Assert.False(job.Signal!.WaitOne(0));
            job.Cancel();
            Assert.True(first.WaitOne(0));
            Assert.True(second.WaitOne(0));
            frame[0] = (byte)ServiceCommand.Publish;
            Assert.Null(Service.DecodeInitial(Service.EncodeInitial(name, owner.Pid, frame, out _), name, build, out _));
        });

    [Fact]
    public void AColdListingHandsOffOnlyItsIndex()
    {
        RepositoryFixture.WithIndex((_, view) =>
        {
            string name = Service.Id(view.Root, FileIdentity.At(view.Root)!.Value);
            var seed = view with { Kind = CacheKind.Seed, Key = [] };
            byte[] data = CacheProtocol.Encode(seed);
            byte[] build = new byte[CacheHeader.BuildSize];
            byte[] frame = [.. new byte[CacheHeader.Size], .. build, .. data];
            new CacheHeader((int)ServiceCommand.Begin, data.Length).Write(frame);
            string start = Service.EncodeInitial(name, Environment.ProcessId, frame, out var tag);
            var query = Service.DecodeInitial(start, name, build, out var owner);
            Assert.Equal(CacheKind.Seed, query!.Kind);
            Assert.Equal(Environment.ProcessId, tag.Owner);
            using var job = new Service.Rebuild(name, owner.IssuedAt);
            using var repo = new Repository(view.Root, rebuild: job);
            Assert.Same(CacheReply.Rebuilding, repo.Begin(owner.Pid, query));
            Assert.False(job.Signal!.WaitOne(0));
            Assert.False(Stats(repo, view).Watching);
            Assert.Null(repo.Begin(owner.Pid, query with { }, worker: true));
            Assert.Same(CacheReply.Rebuilding, repo.Begin(owner.Pid + 1, Tracked(view)));
            job.Cancel();
            Assert.False(Service.Rebuild.Busy(name));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BackgroundIndexSeedValidatesTheQueuedVersionWithoutAHelper(bool replace) =>
        RepositoryFixture.WithIndex((_, view) =>
        {
            string name = Service.Id(view.Root, FileIdentity.At(view.Root)!.Value);
            var events = new List<ActivityEntry>();
            // A startup frame older than this process cannot hold the job.
            using var job = new Service.Rebuild(name, DateTime.UnixEpoch.ToFileTimeUtc(), events.Add);
            using var repo = new Repository(view.Root, rebuild: job);
            var seed = view with { Kind = CacheKind.Seed, Key = [], Command = 2 };
            Assert.Same(CacheReply.Rebuilding, repo.Begin(Environment.ProcessId, seed));
            Assert.True(job.Signal!.WaitOne(0));
            if (replace)
            {
                File.Copy(view.IndexPath, view.IndexPath + ".new");
                File.Move(view.IndexPath + ".new", view.IndexPath, true);
            }
            job.Advance(repo);
            var done = Stats(repo, view);
            Assert.False(job.Active);
            Assert.False(Service.Rebuild.Busy(name));
            Assert.All(events, e =>
            {
                Assert.Null(e.WorkerPid);
                Assert.Null(e.WorkerExitCode);
                Assert.Null(e.OwnerExitCode);
                Assert.Equal("seed", e.TriggerKind);
                Assert.Equal("ls-files", e.TriggerCommand);
                Assert.Equal("index only", e.TriggerPlan);
            });
            Assert.Equal(["queued", "started", replace ? "failed" : "completed"], events.Select(e => e.Reason));
            Assert.Equal(0, done.CleanEntries + done.DirectoryViews);
            Assert.Equal(0, done.TrackedPublishes + done.DirectoryPublishes);
            Assert.Equal(!replace, done.Watching);
            if (replace)
            {
                Assert.Equal(1, job.Failed);
                Assert.Equal(0, done.IndexEntries);
            }
            else
            {
                Assert.Equal("index only", events[^1].RebuildDetail);
                Assert.Equal(1, done.IndexEntries);
                Assert.Equal(1, done.IndexMisses);
                Assert.True(repo.Begin(Environment.ProcessId, seed)!.Hit);
            }
        });

    [Fact]
    public void AProcessCreatedAfterTheHandoffCannotDelayAColdStart() =>
        RepositoryFixture.WithIndex((_, view) =>
        {
            string name = Service.Id(view.Root, FileIdentity.At(view.Root)!.Value);
            using var job = new Service.Rebuild(name, DateTime.UnixEpoch.ToFileTimeUtc());
            job.Queue(Environment.ProcessId, Tracked(view));
            Assert.True(job.Signal!.WaitOne(0));
        });

    [Fact]
    public void ManualRebuildQueuesImmediatelyWithoutAStatusProcess() =>
        RepositoryFixture.WithIndex((_, view) =>
        {
            string name = Service.Id(view.Root, FileIdentity.At(view.Root)!.Value);
            using var job = new Service.Rebuild(name);
            using var repo = new Repository(view.Root, rebuild: job);
            var request = new Route(view.Root, ["cache", "rebuild"]);
            Assert.True(new CacheHeader((int)ServiceCommand.Rebuild).ValidRequest());
            Assert.False(new CacheHeader((int)ServiceCommand.Rebuild, 1).ValidRequest());
            Assert.Equal(0, repo.Execute(request).Code);
            Assert.True(Service.Rebuild.Busy(name));
            Assert.True(job.Signal!.WaitOne(0));
            Assert.Null(job.Pid);
            Assert.Null(repo.Begin(Environment.ProcessId, Tracked(view), worker: true));
            var stats = Stats(repo, view);
            Assert.Equal(1, stats.RebuildsStarted);
            Assert.Equal(0, stats.RebuildBypasses);
            Assert.Equal(0, stats.BaselineStarts);
            Assert.Same(CacheReply.Rebuilding, repo.Begin(Environment.ProcessId, view));
            Assert.Equal(0, repo.Execute(request).Code);
            Assert.Equal(2, job.Started);
            Assert.Equal(1, job.Failed);
            Assert.True(job.Active);
            Assert.Equal(0, repo.Execute(new(view.Root, ["cache", "invalidate"])).Code);
            Assert.False(Service.Rebuild.Busy(name));
            Assert.False(job.Active);
        });

    [Fact]
    public void AnOldPublicationCannotCrossTheRebuildBarrier() =>
        RepositoryFixture.WithIndex((_, view) =>
        {
            using var journal = JournalFence.TryOpen(view.Root);
            if (journal == null) return;
            string name = Service.Id(view.Root, FileIdentity.At(view.Root)!.Value);
            using var job = new Service.Rebuild(name);
            using var repo = new Repository(view.Root, rebuild: job);
            var ticket = repo.Begin(1, view)!;
            Assert.NotEqual(Guid.Empty, ticket.Token);
            Assert.Same(CacheReply.Rebuilding, repo.Begin(Environment.ProcessId, Tracked(view)));
            Assert.False(repo.Publish(1, ticket.Token, [1], []));
            Assert.False(repo.Begin(1, view, worker: true)?.Hit == true);
            repo.Execute(new(view.Root, ["cache", "invalidate"]));
            Assert.False(repo.Publish(1, ticket.Token, [2], []));
            Assert.False(repo.Begin(1, view)!.Hit);
        });

    [Fact]
    public void BusySignalAvoidsConnectingEvenForWritersAndLatePublishers() =>
        RepositoryFixture.WithIndex((_, view) =>
        {
            string? previous = Git.InstallRoot;
            try
            {
                Git.InstallRoot = view.Root;
                string name = Service.Id(view.Root, FileIdentity.At(view.Root)!.Value);
                using var samples = ForegroundSamples.Open(name, create: true);
                using var job = new Service.Rebuild(name, samples: samples);
                var query = Tracked(view);
                job.Queue(Environment.ProcessId, query);
                var reply = Service.Begin(query, out var endpoint)!;
                Assert.Equal(CacheHeader.Rebuilding, reply.Code);
                Assert.Empty(reply.Data);
                Assert.Equal(job.Job, reply.Job);
                Assert.Equal(ForegroundSamples.Phase.Bypass, reply.Job.Phase);
                Assert.Equal(FileIdentity.At(view.Root)!.Value.Volume, endpoint.Volume);
                Assert.False(Service.Publish(view.Root, Guid.NewGuid(), new byte[1], default, default,
                    worker: false, out var tag));
                Assert.Null(Service.RefreshTracked(view.Root, Guid.NewGuid(), query.Version.Entries, early: false));
                Assert.Equal(job.Job, tag);
                byte[] hints = new byte[2];
                Assert.Null(Service.WriterHints(view.Root, view.IndexPath, hints));
                Assert.Equal("/\0"u8.ToArray(), hints);
                Assert.Equal(0, job.Bypasses); // No IPC, no counter on the server.
                job.Cancel();
                Assert.True(Service.Rebuild.Wait(name, Environment.ProcessId));
            }
            finally { Git.InstallRoot = previous; }
        });

    [Fact]
    public void NoBypassReplyCanSupplyEvidenceOrAPublicationToken() =>
        RepositoryFixture.WithIndex((_, view) =>
        {
            var tracked = Tracked(view);
            foreach (int code in new[] { CacheHeader.Rebuilding, CacheHeader.IndexOnly })
            {
                var reply = new CacheHeader(code);
                Assert.True(reply.ValidReply(tracked));
                Assert.Equal(code == CacheHeader.Rebuilding, reply.ValidReply(view));
                Assert.False((reply with { Hit = true }).ValidReply(tracked));
                Assert.False((reply with { Refs = true }).ValidReply(tracked));
                var bitmap = reply with { Length = 1 };
                Assert.Equal(code == CacheHeader.Rebuilding, bitmap.ValidReply(tracked));
                Assert.False(bitmap.ValidReply(view));
                Assert.False(bitmap.ValidReply(tracked, progress: true));
                Assert.False((bitmap with { Length = 2 }).ValidReply(tracked));
                Assert.False((bitmap with { Token = Guid.NewGuid() }).ValidReply(tracked));
                Assert.False((bitmap with { Hit = true }).ValidReply(tracked));
                Assert.False((bitmap with { Refs = true }).ValidReply(tracked));
                Assert.False((bitmap with { Sample = true }).ValidReply(tracked));
                Assert.False((bitmap with { Extra = 1 }).ValidReply(tracked));
                Assert.False((reply with { Extra = 1 }).ValidReply(tracked));
                Assert.False((reply with { Token = Guid.NewGuid() }).ValidReply(tracked));
            }
            int pid = Environment.ProcessId;
            ulong volume = tracked.Version.Id.Volume;
            var trigger = ForegroundSamples.Tag.Job(1, pid, "monitoring gap") with
                { Phase = ForegroundSamples.Phase.Trigger };
            Assert.True(CacheProtocol.ValidRecheck(tracked, [1], trigger, pid, volume));
            Assert.False(CacheProtocol.ValidRecheck(tracked, [2], trigger, pid, volume));
            Assert.False(CacheProtocol.ValidRecheck(tracked, [1, 0], trigger, pid, volume));
            Assert.False(CacheProtocol.ValidRecheck(view, [1], trigger, pid, volume));
            Assert.False(CacheProtocol.ValidRecheck(tracked, [1], trigger, pid + 1, volume));
            Assert.False(CacheProtocol.ValidRecheck(tracked, [1], trigger, pid, volume ^ 1));
            Assert.False(CacheProtocol.ValidRecheck(tracked, [1], trigger with { Id = 0 }, pid, volume));
            Assert.False(CacheProtocol.ValidRecheck(tracked, [1],
                trigger with { Phase = ForegroundSamples.Phase.Bypass }, pid, volume));
            var header = new CacheHeader((int)ServiceCommand.RebuildBegin, CacheProtocol.Encode(tracked).Length);
            Assert.True(header.ValidRequest());
            Assert.False((header with { Token = Guid.NewGuid() }).ValidRequest());
            Assert.False((header with { Extra = 1 }).ValidRequest());
            Assert.False((header with { Length = 0 }).ValidRequest());
        });

    [Fact]
    public void RebuildIsARestrictedReadWithoutCallerTraceOrRepositoryOverrides()
    {
        string? previous = Git.InstallRoot;
        try
        {
            Git.InstallRoot = Path.GetFullPath("install");
            string root = Path.GetFullPath("worktree");
            var start = Service.Rebuild.StartInfo(root);
            Assert.Equal(Path.Combine(Git.InstallRoot, "ucrt64", "bin", "git.exe"), start.FileName);
            Assert.Equal("--fastgit-rebuild", Assert.Single(start.ArgumentList));
            Assert.False(start.UseShellExecute);
            Assert.True(start.CreateNoWindow && start.RedirectStandardInput &&
                start.RedirectStandardOutput && start.RedirectStandardError);
            Assert.Equal(Environment.SystemDirectory, start.WorkingDirectory);
            Assert.Equal(root, start.Environment["FASTGIT_REBUILD_ROOT"]);
            var env = start.Environment;
            foreach (string key in new[] { "GIT_INDEX_FILE", "GIT_DIR", "GIT_WORK_TREE",
                "GIT_COMMON_DIR", "GIT_CONFIG_PARAMETERS", "GIT_TRACE", "GIT_TRACE2_PARENT_SID",
                "FASTGIT_BYPASS", "GIT_TEST_PRELOAD_INDEX" })
                Assert.False(env.ContainsKey(key));
            foreach (string key in new[] { "GIT_TRACE2", "GIT_TRACE2_EVENT", "GIT_TRACE2_PERF",
                "GIT_OPTIONAL_LOCKS", "GIT_TERMINAL_PROMPT" })
                Assert.Equal("0", env[key]);
            Assert.Equal("1", env["GIT_NO_LAZY_FETCH"]);
            Assert.Equal("core.fsmonitor", env["GIT_CONFIG_KEY_0"]);
            Assert.Equal("false", env["GIT_CONFIG_VALUE_0"]);
            Assert.Equal("core.useBuiltinFSMonitor", env["GIT_CONFIG_KEY_1"]);
            Assert.Equal("false", env["GIT_CONFIG_VALUE_1"]);
        }
        finally { Git.InstallRoot = previous; }
    }

    [Fact]
    public void DirectoryRenameCanReleaseOpenChildrenBeforeWindowsRetries()
    {
        if (!OperatingSystem.IsWindows()) return;
        var temp = Directory.CreateTempSubdirectory("fastgit-root-");
        try
        {
            string root = temp.CreateSubdirectory("worktree").FullName;
            string target = Path.Combine(temp.FullName, "moved");
            var identity = FileIdentity.VersionAt(root, directory: true)!.Value;
            using var child = File.OpenHandle(Path.Combine(root, "child"), FileMode.CreateNew,
                FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            using var lease = ReadLease.TryWatchRoot(root, identity.Id, child.Dispose);
            if (lease == null) return; // Not all volumes grant directory oplocks.
            Assert.False(child.IsClosed);
            Directory.Move(root, target);
            Assert.True(child.IsClosed);
            Assert.Equal(identity.Id, FileIdentity.At(target));
            Assert.False(lease.Valid);
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public void InterruptedPublicationRetiresOnlyItsOwnersTicket() =>
        RepositoryFixture.WithIndex((repo, view) =>
        {
            var first = repo.Begin(1, view);
            if (first == null) return;
            var header = new CacheHeader((int)ServiceCommand.Publish, 1, Token: first.Token);
            using var pipe = new MemoryStream(new byte[FillTiming.Size]);
            Assert.Throws<EndOfStreamException>(() => Service.ReceivePublish(repo, 2, pipe, header, default));
            Assert.True(repo.Publish(1, first.Token, [7], []));
            var second = repo.Begin(3, view)!;
            pipe.Position = 0;
            Assert.Throws<EndOfStreamException>(() =>
                Service.ReceivePublish(repo, 3, pipe, header with { Token = second.Token }, default));
            Assert.False(repo.Publish(3, second.Token, [8], []));
            Assert.Equal(new byte[] { 7 }, repo.Begin(4, view)!.Data);
        });
}
