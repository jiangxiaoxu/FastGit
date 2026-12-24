using System.Diagnostics;
using System.Runtime.CompilerServices;
using static System.Buffers.Binary.BinaryPrimitives;
using static FastGit.IndexFixture;
using static FastGit.RepositoryFixture;

namespace FastGit;

[Collection("Volume journal")]
public sealed class RebuildProgressTests
{
    [Fact]
    public void ProgressAcknowledgementsOnlyCarryAnExactBoundedBitmap()
    {
        var ack = new CacheHeader(0, 2);
        Assert.True(default(CacheHeader).ValidProgressReply(9));
        Assert.True(ack.ValidProgressReply(9));
        Assert.True(ack.ValidProgressReply(16));
        Assert.False(ack.ValidProgressReply(8));
        Assert.False(ack.ValidProgressReply(17));
        Assert.False((ack with { Code = 1 }).ValidProgressReply(9));
        Assert.False((ack with { Extra = 1 }).ValidProgressReply(9));
        Assert.False((ack with { Token = Guid.NewGuid() }).ValidProgressReply(9));
        Assert.False((ack with { Hit = true }).ValidProgressReply(9));
        Assert.False((ack with { Refs = true }).ValidProgressReply(9));
        Assert.False((ack with { Hit = true, Sample = true }).ValidProgressReply(9));
        const int limit = CacheProtocol.ExtraLimit;
        Assert.True(new CacheHeader(0, limit).ValidProgressReply(limit * 8));
        Assert.False(new CacheHeader(0, limit + 1).ValidProgressReply(limit * 8 + 1));
        Assert.Equal(0, CacheProtocol.HintBitmapSize(int.MaxValue));
        Assert.True(CacheProtocol.ValidHintBitmap([], 9));
        Assert.True(CacheProtocol.ValidHintBitmap([255, 1], 9));
        Assert.True(CacheProtocol.ValidHintBitmap([255, 255], 16));
        Assert.False(CacheProtocol.ValidHintBitmap([255, 2], 9));
        Assert.False(CacheProtocol.ValidHintBitmap([255], 9));
    }

    private static CacheRequest Offer(CacheRequest view, out byte[] records)
    {
        records = new byte[40];
        for (int i = 0; i < 2; i++)
        {
            string path = Path.Combine(view.Root, i == 0 ? "a" : "b");
            File.WriteAllText(path, "file");
            WriteInt32LittleEndian(records.AsSpan(20 * i), i);
            WriteUInt128LittleEndian(records.AsSpan(20 * i + 4), FileIdentity.At(path)!.Value.Id);
        }
        view.Key[0] = 2;
        return view with { Kind = CacheKind.Tracked, Command = 1, Handoff = Guid.NewGuid() };
    }

    [Theory]
    [InlineData("clean", 2, null)]
    [InlineData("recheck", 2, null)]
    [InlineData("write", 1, null)]
    [InlineData("borrowed", 1, "invalid records")]
    [InlineData("zero ID", 1, "invalid records")]
    [InlineData("empty", 1, "no records")]
    [InlineData("index", 1, "index unavailable")]
    [InlineData("cancel", 0, "rebuild ended")]
    public void SupplementsReturnOnlyIndependentChecksToTheIssuingPreview(string change, int clean,
        string? reason) => WithIndex((_, view) =>
        {
            using var journal = JournalFence.TryOpen(view.Root);
            if (journal == null) return;
            string name = Guid.NewGuid().ToString("N");
            int pid = Environment.ProcessId;
            var events = new List<ActivityEntry>();
            var owner = Offer(view, out var records);
            using var job = new Service.Rebuild(name, log: events.Add);
            using var repo = new Repository(view.Root, rebuild: job);
            StartPreview(repo, job, owner, records);

            var reader = owner with { Handoff = Guid.NewGuid(), Command = 3 };
            var preview = repo.BorrowProgress(pid, reader)!;
            Assert.Equal(new byte[] { 1 }, preview.Data);
            Assert.Equal(default, preview.Token);
            Assert.Null(TrackedHandoff.Supplement(name, reader.Handoff, job.Job.Id, pid + 1, 1, client: true));
            Assert.Null(TrackedHandoff.Supplement(name, reader.Handoff, job.Job.Id + 1, pid, 1, client: true));
            using var frame = TrackedHandoff.Supplement(name, reader.Handoff, job.Job.Id, pid, 1, client: true)!;
            byte[] missing = records[20..];
            Assert.False(frame.Stage(records)); // Only one position was missing.
            Assert.False(frame.Stage(missing, [1, 0, 0, 0, 7]));
            Assert.False(repo.Publish(pid, frame.Id, missing, []));
            if (change == "cancel")
            {
                repo.Execute(new(view.Root, ["cache", "invalidate"]));
                Assert.False(frame.Stage(missing));
            }
            else
            {
                if (change == "write") File.WriteAllText(Path.Combine(view.Root, "b"), "edited");
                if (change == "recheck")
                {
                    // ReFS recovered a subtree boundary but requires the
                    // index to be verified again. Borrowing stays passive.
                    repo.ApplyChanges(new(true, true, []));
                    Assert.Null(repo.BorrowProgress(pid, reader with { Handoff = default }));
                }
                if (change == "index")
                {
                    File.Copy(view.IndexPath, view.IndexPath + ".lock");
                    File.Move(view.IndexPath + ".lock", view.IndexPath, true);
                }
                if (change == "zero ID") missing.AsSpan(4).Clear();
                if (change == "borrowed") missing = records[..20];
                if (change == "empty") missing = [];
                Assert.True(frame.Stage(missing));
                Assert.True(job.HandoffSignal!.WaitOne(0));
                job.Advance(repo);
                Assert.False(frame.Stage(missing));
                Assert.Equal(change != "index", job.OwnerPreview);
                Assert.False(job.Published);
                Assert.Null(job.Pid);
                Assert.Null(repo.WriterHints(view.IndexPath, pid));
                if (change is "clean" or "recheck")
                    Assert.Equal(new byte[] { 3 }, repo.BorrowProgress(pid, reader with { Handoff = default })!.Data);
                job.Cancel();
            }
            Assert.Null(job.HandoffSignal);
            Assert.Equal(clean, repo.RebuildState.Clean);
            Assert.Equal(0, repo.RebuildState.Views);
            var done = events[^1];
            Assert.Equal(1, done.ForegroundOffers);
            Assert.Equal(reason == null ? 1 : 0, done.ForegroundBatches);
            Assert.Equal(clean == 2 ? 1 : 0, done.ForegroundVerified);
            Assert.Equal(reason == null ? 0 : 1, done.ForegroundRejected);
            Assert.Equal(reason, done.ForegroundRejectReason);
            Assert.Equal(0, done.WorkerVerified);
        }, twoEntries: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OverlappingReadersKeepSeparateHistoriesAndShareOneWakeup(bool together) =>
        WithIndex((_, view) =>
        {
            using var journal = JournalFence.TryOpen(view.Root);
            if (journal == null) return;
            string name = Guid.NewGuid().ToString("N");
            int pid = Environment.ProcessId;
            var events = new List<ActivityEntry>();
            var owner = Offer(view, out var records);
            using var job = new Service.Rebuild(name, log: events.Add);
            using var repo = new Repository(view.Root, rebuild: job);
            StartPreview(repo, job, owner, records);
            Assert.Null(Borrow(command: 6)); // update-index is never a contributor.
            using var older = Borrow()!;
            repo.ApplyChanges(new(false, false, [new("b", ChangeKind.Modified)]));
            using var newer = Borrow()!;
            Assert.True(newer.Stage(records.AsSpan(20)));
            // Model an exit after committing the frame but before Set.
            // Even a read that finds both slots occupied can recover it.
            newer.Staged!.Reset();
            Assert.False(job.HandoffSignal!.WaitOne(0));
            Assert.Null(Borrow());
            Assert.True(job.HandoffSignal!.WaitOne(0));
            if (!together)
            {
                job.Advance(repo);
                Assert.Equal(2, repo.RebuildState.Clean);
                Assert.False(job.HandoffSignal!.WaitOne(0));
            }
            Assert.True(older.Stage(records.AsSpan(20)));
            job.Advance(repo);
            Assert.Equal(2, repo.RebuildState.Clean);
            Assert.Null(job.HandoffSignal);
            Assert.True(job.OwnerPreview);
            Assert.Null(repo.WriterHints(view.IndexPath, pid));
            job.Cancel();
            var done = events[^1];
            Assert.Equal(3, done.ForegroundOffers);
            Assert.Equal(2, done.ForegroundBatches);
            Assert.Equal(1, done.ForegroundVerified);
            Assert.Equal(1, done.ForegroundRejected);
            Assert.Equal("capacity", done.ForegroundRejectReason);

            TrackedHandoff? Borrow(int command = 1)
            {
                var reader = owner with { Handoff = Guid.NewGuid(), Command = command };
                var result = repo.BorrowProgress(pid, reader)!;
                Assert.Equal(default, result.Token);
                Assert.Equal(new byte[] { 1 }, result.Data);
                return TrackedHandoff.Supplement(name, reader.Handoff, job.Job.Id, pid, 1, client: true);
            }
        }, twoEntries: true);

    private static void StartPreview(Repository repo, Service.Rebuild job, CacheRequest owner, byte[] records)
    {
        Assert.Same(CacheReply.Rebuilding, repo.Begin(Environment.ProcessId, owner));
        using var trigger = TrackedHandoff.Open(owner, job.Job)!;
        job.WatchTrigger(repo, FileIdentity.At(owner.Root)!.Value);
        Assert.True(trigger.Stage(records.AsSpan(0, 20)));
        job.Advance(repo);
        Assert.True(job.OwnerPreview);
        Assert.Equal(1, repo.RebuildState.Clean);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "worker")]
    private static extern ref Process? Worker(Service.Rebuild job);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "watch")]
    private static extern ref Observation? Watch(Repository repo);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "worktree")]
    private static extern ref DirectoryWatch Worktree(Observation watch);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_lost")]
    private static extern ref bool Lost(DirectoryWatch watch);

    [Theory]
    [InlineData("tracked", true)]
    [InlineData("uncached", false)]
    [InlineData("digest", false)]
    [InlineData("replacement", false)]
    [InlineData("redirected", false)]
    [InlineData("unreadable", false)]
    [InlineData("directory", false)]
    public void AGapCanOnlyRequestRechecksOfIdsWithdrawnFromItsTrigger(string change, bool recheck) =>
        WithIndex((_, view) =>
        {
            using var journal = JournalFence.TryOpen(view.Root);
            if (journal == null) return;
            int pid = Environment.ProcessId;
            string marker = view.GitDir;
            if (change is "redirected" or "unreadable")
            {
                string admin = Path.Combine(view.Root, "admin");
                Directory.Move(marker, admin);
                File.WriteAllText(marker, "gitdir: admin");
                string path = Path.Combine(admin, "index");
                view = view with { GitDir = admin, CommonDir = admin, IndexPath = path,
                    Version = Metadata(path).WithData(GitIndex.Read(path)) };
            }
            var owner = Offer(view, out var records);
            using var job = new Service.Rebuild(Guid.NewGuid().ToString("N"));
            using var repo = new Repository(view.Root, rebuild: job);
            StartPreview(repo, job, owner, records);
            job.Cancel();
            var prior = repo.Begin(pid, owner)!;
            Assert.Equal(new byte[] { 1 }, prior.Data);

            // Force a lost directory notification after real USN writes.
            // Only a was verified. The write to b cannot supply a bit.
            File.AppendAllText(Path.Combine(view.Root, "b"), "edited");
            if (change != "uncached") File.AppendAllText(Path.Combine(view.Root, "a"), "edited");
            if (change == "redirected") File.WriteAllText(marker, "gitdir: other");
            if (change == "unreadable") File.WriteAllText(marker, "gitdir: \0");
            if (change == "replacement")
            {
                File.Copy(view.IndexPath, view.IndexPath + ".lock");
                File.Move(view.IndexPath + ".lock", view.IndexPath, true);
            }
            var reader = owner with { Handoff = Guid.NewGuid() };
            if (change == "digest")
                reader = reader with { Version = reader.Version with { DigestLow = reader.Version.DigestLow ^ 1u } };
            if (change == "directory") reader = view;
            Lost(Worktree(Watch(repo)!)) = true;
            var reply = repo.Begin(pid, reader)!;
            Assert.Equal(CacheHeader.Rebuilding, reply.Code);
            Assert.Equal(recheck ? new byte[] { 1 } : Array.Empty<byte>(), reply.Data);
            Assert.False(reply.Hit);
            Assert.Equal(default, reply.Token);
            Assert.Equal(pid, job.Job.Owner);
            Assert.Equal(0, repo.RebuildState.Clean);
            Assert.False(job.Readable);
            Assert.False(repo.Publish(pid, prior.Token, records, []));
            Assert.Same(CacheReply.Rebuilding, repo.Begin(pid, owner));
            Assert.Same(CacheReply.Rebuilding, repo.Begin(pid + 1, owner));
            Assert.Equal(4, job.Bypasses);
        }, twoEntries: true);

    [Fact]
    public void LateReadsRequireABoundedWholeTreePartialHit()
    {
        const int entries = 32768;
        var request = new CacheRequest("root", "git", "git", "index",
            new(default, 0, 0, 0, entries, 20), CacheKind.Tracked, new byte[CacheProtocol.KeySize])
            { Command = 1, Handoff = Guid.NewGuid() };
        request.Key[4] = 1;
        Assert.True(Repository.CanRefreshTracked(request, entries / 16));
        Assert.False(Repository.CanRefreshTracked(request, entries / 16 + 1));
        Assert.False(Repository.CanRefreshTracked(request, 0));
        Assert.False(Repository.CanRefreshTracked(request with { Handoff = default }, 1));
        Assert.False(Repository.CanRefreshTracked(request with { Command = 6 }, 1));
        Assert.False(Repository.CanRefreshTracked(request with { Kind = CacheKind.Directory }, 1));
        Assert.False(Repository.CanRefreshTracked(WithEntries(16384), 1));
        Assert.True(Repository.CanRefreshTracked(WithEntries(16385), 1));
        Assert.False(Repository.CanRefreshTracked(WithEntries(int.MaxValue), 1));
        request.Key[11] = 1;
        Assert.False(Repository.CanRefreshTracked(request, 1));
        request.Key[11] = 0;
        request.Key[9] = 1;
        Assert.False(Repository.CanRefreshTracked(request, 1));

        var probe = new CacheHeader((int)ServiceCommand.TrackedRefresh, Token: Guid.NewGuid());
        Assert.True(probe.ValidRequest());
        Assert.False((probe with { Token = default }).ValidRequest());
        Assert.False((probe with { Length = 1 }).ValidRequest());
        Assert.False((probe with { Extra = 1 }).ValidRequest());
        var reply = new CacheHeader(0, entries / 8, Hit: true);
        Assert.True(reply.ValidTrackedRefresh(entries));
        Assert.False(reply.ValidProgressReply(entries));
        Assert.False(reply.ValidReply(request));
        Assert.False(reply.ValidTrackedRefresh(entries + 1));
        Assert.False((reply with { Hit = false }).ValidTrackedRefresh(entries));
        Assert.False((reply with { Token = probe.Token }).ValidTrackedRefresh(entries));
        Assert.False((reply with { Extra = 1 }).ValidTrackedRefresh(entries));
        Assert.False((reply with { Refs = true }).ValidTrackedRefresh(entries));
        Assert.False((reply with { Sample = true }).ValidTrackedRefresh(entries));
        Assert.False(new CacheHeader(0, Hit: true).ValidTrackedRefresh(int.MaxValue));

        CacheRequest WithEntries(int count) => request with { Version = request.Version with { Entries = count } };
    }

    [Fact]
    public void LateReadPreservesTheOriginalObservationWindowAndCannotCrossAnIndexChange() =>
        WithIndex((_, view) =>
        {
            using var journal = JournalFence.TryOpen(view.Root);
            if (journal == null) return;
            // At the 16K-miss boundary only two real files are needed.
            var bytes = Create(2, [Entry("a"), Entry("b"),
                .. Enumerable.Range(0, 16383).Select(i => Entry($"x{i:D5}"))], skipHash: true);
            File.WriteAllBytes(view.IndexPath, bytes);
            view = view with { Version = Metadata(view.IndexPath).WithData(GitIndex.Parse(bytes)) };
            var owner = Offer(view, out var records);
            owner.Key[4] = owner.Key[8] = 1;
            owner.Key[10] = 2;
            using var job = new Service.Rebuild(Guid.NewGuid().ToString("N"));
            using var repo = new Repository(view.Root, rebuild: job);
            StartPreview(repo, job, owner, records);
            job.Cancel();

            int pid = Environment.ProcessId;
            var reader = repo.Begin(pid, owner)!;
            var peer = repo.Begin(pid + 1, owner with { Handoff = Guid.NewGuid() })!;
            var stale = repo.Begin(pid + 2, owner with { Handoff = Guid.NewGuid() })!;
            var scoped = repo.Begin(pid + 3, owner with { Handoff = default })!;
            Assert.Null(repo.RefreshTracked(pid + 3, scoped.Token));
            Assert.Null(repo.RefreshTracked(pid + 1, reader.Token));
            Assert.Null(repo.RefreshTracked(pid, Guid.NewGuid()));

            // Only the peer has published b. An earlier write to a still
            // has to block its reintroduction by the original reader.
            repo.ApplyChanges(new(false, false, [new("a", ChangeKind.Modified)]));
            Assert.True(repo.Publish(pid + 1, peer.Token, records[20..], []));
            Assert.Null(repo.RefreshTracked(pid + 1, peer.Token));
            var refreshed = repo.RefreshTracked(pid, reader.Token)!;
            Assert.Equal(1, reader.Data[0]);
            Assert.Equal(2, refreshed[0]);
            Assert.Null(repo.RefreshTracked(pid, reader.Token));
            Assert.True(repo.Publish(pid, reader.Token, records[..20], []));
            Assert.Equal(1, repo.RebuildState.Clean);

            File.Copy(view.IndexPath, view.IndexPath + ".lock");
            File.Move(view.IndexPath + ".lock", view.IndexPath, true);
            Assert.Null(repo.RefreshTracked(pid + 2, stale.Token));
            Assert.False(repo.Publish(pid + 2, stale.Token, records, []));
            Assert.Equal(2, refreshed[0]);
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AWorkerCanSkipOnlyOnceWithoutCertifyingAnEmptyBaseline(bool fsCache) =>
        WithIndex((_, view) =>
        {
            using var journal = JournalFence.TryOpen(view.Root);
            if (journal == null) return;
            int pid = Environment.ProcessId;
            string name = Guid.NewGuid().ToString("N");
            var owner = Offer(view, out var records);
            if (fsCache)
            {
                owner.Key[4] = 1;
                owner.Key[8] = 1;
                owner.Key[10] = 2;
            }
            using var job = new Service.Rebuild(name);
            using var repo = new Repository(view.Root, rebuild: job);
            StartPreview(repo, job, owner, records);
            job.WithdrawProgress();
            repo.ApplyChanges(new(false, false, [new("a", ChangeKind.Modified)]));

            // Use a distinct, already exited PID. Drive the actual worker
            // checkpoints in process without launching a Git installation.
            using var child = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                "/d /c exit 0") { UseShellExecute = false, CreateNoWindow = true })!;
            child.WaitForExit();
            Worker(job) = child;
            int worker = child.Id;
            var scan = repo.Begin(worker, owner with { Handoff = default }, worker: true)!;
            Assert.False(scan.Hit);
            var token = scan.Token;
            Assert.NotEqual(default, token);
            Contribute();
            Assert.Null(repo.TakeProgressHints(pid, token));
            Assert.Null(repo.TakeProgressHints(worker, Guid.NewGuid()));
            Assert.False(job.TakeProgressHint(worker, token, owner.Version.Metadata));
            Assert.False(repo.Publish(worker, token, new byte[20], [], progress: true));
            Assert.True(repo.Publish(worker, token, records[..20], [], progress: true));
            var hints = repo.TakeProgressHints(worker, token);
            Assert.Equal(new byte[] { 3 }, hints);
            Assert.Null(repo.TakeProgressHints(worker, token));

            // A later record for slot 0 collides with the ID accepted
            // for slot 1. Neither slot may survive, even without a path
            // event. No later contribution gets a second scheduling map.
            var collision = records[20..];
            WriteInt32LittleEndian(collision, 0);
            Assert.True(repo.Publish(worker, token, collision, [], progress: true));
            Assert.Equal(0, repo.RebuildState.Clean);
            Assert.Equal(new byte[] { 3 }, hints);
            Contribute();
            Assert.True(repo.Publish(worker, token, records[..20], [], progress: true));
            Assert.Null(repo.TakeProgressHints(worker, token));
            Assert.True(repo.Publish(worker, token, collision, [],
                new FillTiming(1, 0, fsCache ? FillMode.FsCache : FillMode.Direct, Checked: 1, ReusedChecks: 1)));
            job.Advance(repo);
            Assert.Equal(1, job.Completed);
            Assert.Equal(0, repo.RebuildState.Clean);
            Assert.Same(CacheReply.Rebuilding, repo.Begin(pid, owner));

            void Contribute()
            {
                Assert.True(repo.Publish(worker, token, records[..20], [], progress: true));
                Assert.Null(repo.TakeProgressHints(worker, token));
                var reader = owner with { Handoff = Guid.NewGuid(), Key = owner.Key.ToArray() };
                reader.Key[8] = reader.Key[10] = 0;
                if (fsCache) reader.Key[11] = 1;
                Assert.Equal(new byte[] { 1 }, repo.BorrowProgress(pid, reader)!.Data);
                using var frame = TrackedHandoff.Supplement(name, reader.Handoff, job.Job.Id, pid, 1, client: true)!;
                Assert.True(frame.Stage(records.AsSpan(20)));
                job.Advance(repo);
                Assert.Equal(2, repo.RebuildState.Clean);
            }
        }, twoEntries: true);

    [Theory]
    [InlineData("normal")]
    [InlineData("write")]
    [InlineData("replace")]
    [InlineData("cancel")]
    public void OneCompleteFrameCanBeBorrowedBeforeOwnerExit(string change) =>
        WithIndex((existing, view) =>
        {
            using var journal = JournalFence.TryOpen(view.Root);
            if (journal == null) return;
            int pid = Environment.ProcessId;
            string name = Guid.NewGuid().ToString("N");
            var request = Offer(view, out var records);
            using var job = new Service.Rebuild(name);
            using var repo = new Repository(view.Root, rebuild: job);
            Assert.Same(CacheReply.Rebuilding, repo.Begin(pid, request));
            using var client = TrackedHandoff.Open(request, job.Job)!;
            job.WatchTrigger(repo, FileIdentity.At(view.Root)!.Value);
            Assert.False(job.HandoffSignal!.WaitOne(0));
            job.Advance(repo);
            Assert.False(job.Readable);
            Assert.Null(job.Pid);
            Assert.True(client.Stage(records));
            Assert.True(job.HandoffSignal!.WaitOne(0));
            if (change == "cancel")
            {
                repo.Execute(new(view.Root, ["cache", "invalidate"]));
                job.Advance(repo);
                Assert.Null(job.HandoffSignal);
                Assert.False(job.Readable);
                Assert.Equal(0, repo.RebuildState.Clean);
                return;
            }
            if (change == "write") File.WriteAllText(Path.Combine(view.Root, "a"), "edited");
            job.Advance(repo);
            Assert.True(job.OwnerPreview);
            Assert.True(Service.Rebuild.HasProgress(name));
            Assert.True(Service.Rebuild.Busy(name));
            Assert.Null(job.HandoffSignal);
            Assert.Null(client.Read(out _));
            Assert.False(job.Signal!.WaitOne(0));
            Assert.Null(job.Pid);
            Assert.False(job.Published);
            Assert.Null(repo.WriterHints(view.IndexPath, pid + 1));
            Assert.Same(CacheReply.Rebuilding, repo.Begin(pid + 1, view));
            var reader = request with { Handoff = default };
            Assert.Null(repo.BorrowProgress(pid + 1, reader with { Version = reader.Version.Metadata }));
            var hit = repo.BorrowProgress(pid + 1, reader);
            Assert.NotNull(hit);
            Assert.Equal(default, hit.Token);
            Assert.Equal(new byte[] { change == "write" ? (byte)2 : (byte)3 }, hit.Data);
            if (change == "replace")
            {
                File.Copy(view.IndexPath, view.IndexPath + ".lock");
                File.Move(view.IndexPath + ".lock", view.IndexPath, true);
                var next = Metadata(view.IndexPath).WithData(GitIndex.Read(view.IndexPath));
                Assert.Null(repo.BorrowProgress(pid + 1, reader with { Version = next }));
                Assert.False(job.Readable);
                Assert.True(job.Active);
                Assert.Null(job.Pid);
            }
            repo.RejectRebuild();
            Assert.False(job.OwnerPreview);
            Assert.Null(repo.BorrowProgress(pid + 1, reader));
        }, twoEntries: true);

    [Fact]
    public void ListingFramesStillWaitForExitAndCanOnlyBeClaimedOnce()
    {
        if (!OperatingSystem.IsWindows()) return;
        var job = ForegroundSamples.Tag.Job(1, Environment.ProcessId, "cold start");
        using var client = TrackedHandoff.Open(Guid.NewGuid(), job, 2, listings: true)!;
        using var server = TrackedHandoff.Open(client.Id, job, 2, listings: true)!;
        Assert.Null(server.Staged);
        Assert.True(server.Arm());
        Assert.True(client.Stage(new byte[20], [1, 0, 0, 0, 7]));
        Assert.NotNull(server.Read(out var pages));
        Assert.Equal(5, pages.Length);
        Assert.Null(client.Read(out _));
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "deadline")]
    private static extern ref long Deadline(Service.Rebuild job);

    [Theory]
    [InlineData(1, false, "index unavailable")]
    [InlineData(2, false, "worker failed")]
    [InlineData(1, true, "worker timeout")]
    public void ADeclinedHelperCanRetainOnlyAcceptedOwnerStatsAfterItsNormalExit(int exitCode, bool expired,
        string detail) =>
        WithIndex((_, view) =>
        {
            using var journal = JournalFence.TryOpen(view.Root);
            if (journal == null) return;
            int pid = Environment.ProcessId;
            var owner = Offer(view, out var records);
            var events = new List<ActivityEntry>();
            using var job = new Service.Rebuild(Guid.NewGuid().ToString("N"), log: events.Add);
            using var repo = new Repository(view.Root, rebuild: job);
            StartPreview(repo, job, owner, records);
            var old = repo.BeginHandoff(pid + 1, owner, FileIdentity.At(view.Root)!.Value);
            Assert.NotEqual(default, old);
            job.WithdrawProgress();

            // Git read the old index before the replacement. A declined
            // rebuild normally exits 1 without ever obtaining a ticket.
            using var child = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
                $"/d /c exit {exitCode}") { UseShellExecute = false, CreateNoWindow = true })!;
            child.WaitForExit();
            Worker(job) = child;
            var helper = owner with { Handoff = default };
            var path = view.IndexPath;
            File.WriteAllBytes(path + ".lock", Create(2, [Entry("0"), Entry("a"), Entry("b")], skipHash: true));
            File.Move(path + ".lock", path, true);
            Assert.Null(repo.Begin(child.Id, helper, worker: true));
            Assert.Equal(default, job.TrackedToken);
            Assert.False(job.Accepts(child.Id, helper));
            Assert.Null(repo.WriterHints(path, pid));
            Assert.False(job.Readable);
            if (expired) Deadline(job) = 0;
            job.Advance(repo);

            bool retain = detail == "index unavailable";
            Assert.False(job.Active);
            Assert.Equal(retain ? "cancelled" : "failed", events[^1].Reason);
            Assert.Equal(detail, events[^1].RebuildDetail);
            Assert.Equal(retain ? 1 : 0, repo.RebuildState.Clean);
            Assert.Equal(0, repo.RebuildState.Views);
            Assert.False(repo.Publish(pid + 1, old, records, []));
            if (!retain) return;
            var current = Metadata(path).WithData(GitIndex.Read(path));
            // Only a was handed off. It moved from slot zero to one.
            var next = repo.Begin(pid, owner with { Version = current });
            Assert.Equal(new byte[] { 2 }, next!.Data);
            Assert.Equal("0\0b\0", repo.WriterHints(path, pid)?.Utf8);
        }, twoEntries: true);

    [Theory]
    [InlineData("insert", false, true)]
    [InlineData("write", false, false)]
    [InlineData("unchanged", false, false)]
    [InlineData("same file", false, true)]
    [InlineData("same file", true, false)]
    [InlineData("unsupported", true, false)]
    [InlineData("lost", true, false)]
    public void OnlyVerifiedPositionsSurviveAnIndexReplacement(string change, bool requireNewFile, bool retain) =>
        WithIndex((_, view) =>
        {
            using var journal = JournalFence.TryOpen(view.Root);
            if (journal == null) return;
            int pid = Environment.ProcessId;
            var request = Offer(view, out var records);
            var root = FileIdentity.At(view.Root)!.Value;
            using var job = new Service.Rebuild(Guid.NewGuid().ToString("N"));
            using var repo = new Repository(view.Root, rebuild: job);
            Assert.Same(CacheReply.Rebuilding, repo.Begin(pid, request));
            job.WatchTrigger(repo, root);
            // Supply verified progress under the live watch without a
            // helper process. A second outstanding ticket must expire.
            using var client = TrackedHandoff.Open(request, job.Job)!;
            Assert.True(client.Stage(records));
            job.Advance(repo);
            Assert.True(job.OwnerPreview);
            var old = repo.BeginHandoff(pid + 1, request, root);
            Assert.NotEqual(default, old);
            Assert.Equal(2, repo.RebuildState.Clean);
            if (change != "unchanged")
            {
                byte[] next = Create(change == "unsupported" ? 5 : 2,
                    [Entry("0"), Entry("a", mode: 0x81ed), Entry("b")], skipHash: true);
                if (change == "same file") File.WriteAllBytes(view.IndexPath, next);
                else
                {
                    File.WriteAllBytes(view.IndexPath + ".lock", next);
                    File.Move(view.IndexPath + ".lock", view.IndexPath, true);
                }
            }
            if (change == "write") File.WriteAllText(Path.Combine(view.Root, "b"), "edited");
            if (change == "lost") repo.RejectRebuild();
            Assert.Null(repo.WriterHints(view.IndexPath, pid));
            Assert.Equal(retain, repo.RetainRebuildProgress(requireNewFile));
            if (!retain) return;
            Assert.Equal(1, repo.RebuildState.Clean);
            job.Cancel("index unavailable");
            Assert.False(repo.Publish(pid + 1, old, records, []));
            var current = Metadata(view.IndexPath).WithData(GitIndex.Read(view.IndexPath));
            var hit = repo.Begin(pid + 2, request with { Version = current });
            Assert.Equal(new byte[] { 4 }, hit!.Data);
            Assert.Equal("0\0a\0", repo.WriterHints(view.IndexPath, pid)?.Utf8);
        }, twoEntries: true);
}
