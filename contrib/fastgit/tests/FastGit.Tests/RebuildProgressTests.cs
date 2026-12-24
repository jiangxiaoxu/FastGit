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
        Assert.Equal(0, CacheProtocol.ProgressHintSize(int.MaxValue));
        Assert.True(CacheProtocol.ValidProgressHints([], 9));
        Assert.True(CacheProtocol.ValidProgressHints([255, 1], 9));
        Assert.True(CacheProtocol.ValidProgressHints([255, 255], 16));
        Assert.False(CacheProtocol.ValidProgressHints([255, 2], 9));
        Assert.False(CacheProtocol.ValidProgressHints([255], 9));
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

    [Fact]
    public void AWorkerCanSkipOnlyOnceWithoutCertifyingAnEmptyBaseline() =>
        WithIndex((_, view) =>
        {
            using var journal = JournalFence.TryOpen(view.Root);
            if (journal == null) return;
            int pid = Environment.ProcessId;
            string name = Guid.NewGuid().ToString("N");
            var owner = Offer(view, out var records);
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
                new FillTiming(1, 0, FillMode.Direct, Checked: 1, ReusedChecks: 1)));
            job.Advance(repo);
            Assert.Equal(1, job.Completed);
            Assert.Equal(0, repo.RebuildState.Clean);
            Assert.Same(CacheReply.Rebuilding, repo.Begin(pid, owner));

            void Contribute()
            {
                Assert.True(repo.Publish(worker, token, records[..20], [], progress: true));
                Assert.Null(repo.TakeProgressHints(worker, token));
                var reader = owner with { Handoff = Guid.NewGuid() };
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

    [Theory]
    [InlineData("insert", true)]
    [InlineData("write", false)]
    [InlineData("unchanged", false)]
    [InlineData("unsupported", false)]
    [InlineData("lost", false)]
    public void OnlyVerifiedPositionsSurviveAnIndexReplacement(string change, bool retain) =>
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
                File.WriteAllBytes(view.IndexPath + ".lock", next);
                File.Move(view.IndexPath + ".lock", view.IndexPath, true);
            }
            if (change == "write") File.WriteAllText(Path.Combine(view.Root, "b"), "edited");
            if (change == "lost") repo.RejectRebuild();
            Assert.Null(repo.WriterHints(view.IndexPath, pid));
            Assert.Equal(retain, repo.RetainRebuildProgress());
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
