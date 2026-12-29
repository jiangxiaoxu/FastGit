using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using static System.Buffers.Binary.BinaryPrimitives;
using static FastGit.IndexFixture;
using static FastGit.RepositoryFixture;

namespace FastGit;

[Collection("Volume journal")]
public sealed partial class RebuildProgressTests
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

    internal static CacheRequest Offer(CacheRequest view, out byte[] records)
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

    private static TrackedHandoff? OpenSupplement(string name, CacheRequest request, long job, int pid) =>
        TrackedHandoff.Supplement(name, request.Handoff, job, pid, request.Version.Entries, client: true);

    [Theory]
    [InlineData("clean", 2, null)]
    [InlineData("recheck", 2, null)]
    [InlineData("write", 1, null)]
    [InlineData("borrowed", 1, null)]
    [InlineData("overlap", 2, null)]
    [InlineData("zero ID", 1, "invalid records")]
    [InlineData("empty", 1, "no records")]
    [InlineData("index", 2, null)]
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
            Assert.Null(OpenSupplement(name, reader, job.Job.Id, pid + 1));
            Assert.Null(OpenSupplement(name, reader, job.Job.Id + 1, pid));
            using var frame = OpenSupplement(name, reader, job.Job.Id, pid)!;
            byte[] missing = records[20..];
            Assert.False(frame.Stage(new byte[records.Length + 20]));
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
                if (change == "overlap") missing = records;
                if (change == "empty") missing = [];
                Assert.True(frame.Stage(missing));
                Assert.True(job.SupplementSignal!.WaitOne(0));
                job.Advance(repo);
                Assert.False(frame.Stage(missing));
                if (change == "index")
                    Assert.Null(repo.BorrowProgress(pid, reader with { Handoff = default }));
                Assert.True(job.Readable);
                Assert.False(job.Published);
                Assert.Null(job.Pid);
                Assert.Null(repo.WriterHints(view.IndexPath, pid));
                if (clean == 2 && change != "index")
                    Assert.Equal(new byte[] { 3 }, repo.BorrowProgress(pid, reader with { Handoff = default })!.Data);
                job.Cancel();
            }
            Assert.Null(job.SupplementSignal);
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
            const int capacity = 8;
            using var older = Borrow()!;
            for (int i = 0; i < capacity - 2; i++)
            {
                using var pending = Borrow()!;
                Assert.True(pending.Stage(records.AsSpan(20)));
            }
            repo.ApplyChanges(new(false, false, [new("b", ChangeKind.Modified)]));
            using var newer = Borrow()!;
            Assert.True(newer.Stage(records.AsSpan(20)));
            // Model an exit after committing the frame but before Set.
            // Even a read that finds every slot occupied can recover it.
            newer.Staged!.Reset();
            Assert.False(job.SupplementSignal!.WaitOne(0));
            Assert.Null(Borrow());
            Assert.True(job.SupplementSignal!.WaitOne(0));
            if (!together)
            {
                job.Advance(repo);
                Assert.Equal(2, repo.RebuildState.Clean);
                Assert.False(job.SupplementSignal!.WaitOne(0));
            }
            Assert.True(older.Stage(records.AsSpan(20)));
            job.Advance(repo);
            Assert.Equal(2, repo.RebuildState.Clean);
            Assert.Null(job.SupplementSignal);
            Assert.True(job.Readable);
            Assert.Null(repo.WriterHints(view.IndexPath, pid));
            job.Cancel();
            var done = events[^1];
            Assert.Equal(capacity + 1, done.ForegroundOffers);
            Assert.Equal(capacity, done.ForegroundBatches);
            Assert.Equal(1, done.ForegroundVerified);
            Assert.Equal(1, done.ForegroundRejected);
            Assert.Equal("capacity", done.ForegroundRejectReason);

            TrackedHandoff? Borrow(int command = 1)
            {
                var reader = owner with { Handoff = Guid.NewGuid(), Command = command };
                var result = repo.BorrowProgress(pid, reader)!;
                Assert.Equal(default, result.Token);
                Assert.Equal(new byte[] { 1 }, result.Data);
                return OpenSupplement(name, reader, job.Job.Id, pid);
            }
        }, twoEntries: true);

    internal static void StartPreview(Repository repo, Service.Rebuild job, CacheRequest owner, byte[] records)
    {
        Assert.Same(CacheReply.Rebuilding, repo.Begin(Environment.ProcessId, owner));
        using var trigger = TrackedHandoff.Open(owner, job.Job)!;
        job.WatchTrigger(repo, FileIdentity.At(owner.Root)!.Value);
        Assert.True(trigger.Stage(records.AsSpan(0, 20)));
        job.Advance(repo);
        Assert.True(job.Readable);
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
    public void WholeTreeRefreshRequiresEnoughMissingEntriesAndABoundedBitmap()
    {
        const int entries = 32768;
        var request = new CacheRequest("root", "git", "git", "index",
            new(default, 0, 0, 0, entries, 20), CacheKind.Tracked, new byte[CacheProtocol.KeySize])
            { Command = 1, Handoff = Guid.NewGuid() };
        request.Key[4] = 1;
        Assert.True(Repository.CanRefreshTracked(request, entries / 2));
        Assert.False(Repository.CanRefreshTracked(request, entries / 2 + 1));
        Assert.True(Repository.CanRefreshTracked(request, 0));
        Assert.False(Repository.CanRefreshTracked(request with { Handoff = default }, 1));
        Assert.False(Repository.CanRefreshTracked(request with { Command = 6 }, 1));
        Assert.False(Repository.CanRefreshTracked(request with { Kind = CacheKind.Directory }, 1));
        Assert.False(Repository.CanRefreshTracked(WithEntries(16384), 1));
        Assert.True(Repository.CanRefreshTracked(WithEntries(16384), 0));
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

    internal static CacheRequest NearCold(CacheRequest view, out byte[] records)
    {
        // At the 16K-miss boundary only two real files are needed.
        var bytes = Create(2, [Entry("a"), Entry("b"),
            .. Enumerable.Range(0, 16383).Select(i => Entry($"x{i:D5}"))], skipHash: true);
        File.WriteAllBytes(view.IndexPath, bytes);
        view = view with { Version = Metadata(view.IndexPath).WithData(GitIndex.Parse(bytes)) };
        var owner = Offer(view, out records);
        owner.Key[4] = owner.Key[8] = 1;
        owner.Key[10] = 2;
        return owner;
    }

    [Fact]
    public void LateReadPreservesTheOriginalWindowAndCannotBorrowFromAReplacement() =>
        WithIndex((_, view) =>
        {
            using var journal = JournalFence.TryOpen(view.Root);
            if (journal == null) return;
            var owner = NearCold(view, out var records);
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
            Assert.Equal(2, repo.RefreshTracked(pid, reader.Token)![0]);
            Assert.True(repo.Publish(pid, reader.Token, records[..20], []));
            Assert.Null(repo.RefreshTracked(pid, reader.Token));
            Assert.Equal(1, repo.RebuildState.Clean);

            File.Copy(view.IndexPath, view.IndexPath + ".lock");
            File.Move(view.IndexPath + ".lock", view.IndexPath, true);
            Assert.Null(repo.RefreshTracked(pid + 2, stale.Token));
            Assert.True(repo.Publish(pid + 2, stale.Token, records, []));
            Assert.Equal(1, repo.RebuildState.Clean);
            Assert.Equal(2, refreshed[0]);
        });

    [Fact]
    public void AdditionalWorkerHintMustFitBothTheBatchAndTheOriginalBitmapBudget()
    {
        const int entries = 520069;
        const int largestPair = CacheProtocol.ExtraLimit * 4;
        Assert.False(Service.Rebuild.CanSendProgressHint(0, entries, 0));
        Assert.True(Service.Rebuild.CanSendProgressHint(0, CacheProtocol.ExtraLimit * 8, 1));
        Assert.False(Service.Rebuild.CanSendProgressHint(0, CacheProtocol.ExtraLimit * 8 + 1, 1));
        Assert.False(Service.Rebuild.CanSendProgressHint(1, entries, 3250));
        Assert.True(Service.Rebuild.CanSendProgressHint(1, entries, 3251));
        Assert.True(Service.Rebuild.CanSendProgressHint(1, largestPair, 104858));
        Assert.False(Service.Rebuild.CanSendProgressHint(1, largestPair + 1, 104858));
        Assert.False(Service.Rebuild.CanSendProgressHint(2, entries, entries));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TwoWorkerHintsReflectRevocationsWithoutCertifyingAnEmptyBaseline(bool fsCache) =>
        WithIndex((_, view) =>
        {
            using var journal = JournalFence.TryOpen(view.Root);
            if (journal == null) return;
            int pid = Environment.ProcessId;
            string name = Guid.NewGuid().ToString("N");
            var bytes = Create(2, [Entry("a"), Entry("b"), Entry("c"), Entry("d"), Entry("e")], skipHash: true);
            File.WriteAllBytes(view.IndexPath, bytes);
            view = view with { Version = Metadata(view.IndexPath).WithData(GitIndex.Parse(bytes)) };
            var owner = Offer(view, out var records);
            var a = records[..20];
            var b = records[20..];
            var c = new byte[20];
            string path = Path.Combine(view.Root, "c");
            File.WriteAllText(path, "file");
            WriteInt32LittleEndian(c, 2);
            WriteUInt128LittleEndian(c.AsSpan(4), FileIdentity.At(path)!.Value.Id);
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
            Assert.True(repo.Publish(worker, token, a, [], progress: true));
            Assert.Null(repo.TakeProgressHints(worker, token));
            // Both contributions arrive before the next checkpoint.
            Contribute(1, b);
            Contribute(3, c);
            Assert.Null(repo.TakeProgressHints(pid, token));
            Assert.Null(repo.TakeProgressHints(worker, Guid.NewGuid()));
            Assert.False(job.TakeProgressHint(worker, token, owner.Version.Metadata));
            Assert.False(repo.Publish(worker, token, new byte[20], [], progress: true));
            Assert.True(repo.Publish(worker, token, a, [], progress: true));
            var first = repo.TakeProgressHints(worker, token);
            Assert.Equal(new byte[] { 7 }, first);
            Assert.Null(repo.TakeProgressHints(worker, token));

            // A worker repeating a borrowed slot cannot overwrite the
            // proof. Independent slots d and e can still collide with a
            // and b. Only a fresh reader can restore b after the collision.
            var collision = records.ToArray();
            WriteInt32LittleEndian(collision, 3);
            WriteInt32LittleEndian(collision.AsSpan(20), 4);
            Assert.True(repo.Publish(worker, token, collision, [], progress: true));
            Assert.Null(repo.TakeProgressHints(worker, token));
            Contribute(4, b);
            Assert.True(repo.Publish(worker, token, c, [], progress: true));
            var second = repo.TakeProgressHints(worker, token);
            Assert.Equal(new byte[] { 6 }, second);
            Assert.Equal(new byte[] { 7 }, first);

            // Withdrawing a preview cannot replenish this worker's budget.
            // A final collision can remove all proof without a path event.
            var otherCollision = c.ToArray();
            WriteInt32LittleEndian(otherCollision, 3);
            Assert.True(repo.Publish(worker, token, otherCollision, [], progress: true));
            job.WithdrawProgress();
            Assert.True(repo.Publish(worker, token, b, [], progress: true));
            Contribute(2, a);
            Assert.True(repo.Publish(worker, token, b, [], progress: true));
            Assert.Null(repo.TakeProgressHints(worker, token));
            Assert.Equal(new byte[] { 6 }, second);
            Assert.True(repo.Publish(worker, token, collision, [],
                new FillTiming(1, 0, fsCache ? FillMode.FsCache : FillMode.Direct, Checked: 2, ReusedChecks: 1)));
            job.Advance(repo);
            Assert.Equal(1, job.Completed);
            Assert.Equal(0, repo.RebuildState.Clean);
            Assert.Same(CacheReply.Rebuilding, repo.Begin(pid, owner));

            void Contribute(byte expected, byte[] record)
            {
                var reader = owner with { Handoff = Guid.NewGuid(), Key = owner.Key.ToArray() };
                reader.Key[8] = reader.Key[10] = 0;
                if (fsCache) reader.Key[11] = 1;
                Assert.Equal(new byte[] { expected }, repo.BorrowProgress(pid, reader)!.Data);
                int before = repo.RebuildState.Clean;
                using var frame = OpenSupplement(name, reader, job.Job.Id, pid)!;
                Assert.True(frame.Stage(record));
                job.Advance(repo);
                Assert.Equal(before + 1, repo.RebuildState.Clean);
            }
        });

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
            Assert.True(job.Readable);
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
            repo.RevokeObservation();
            Assert.False(job.Readable);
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
    public void ADeclinedHelperCannotEraseVerifiedOwnerStatsOnFailureOrTimeout(int exitCode, bool expired,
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

            Assert.False(job.Active);
            Assert.Equal(detail == "index unavailable" ? "cancelled" : "failed", events[^1].Reason);
            Assert.Equal(detail, events[^1].RebuildDetail);
            Assert.Equal(1, repo.RebuildState.Clean);
            Assert.Equal(0, repo.RebuildState.Views);
            Assert.False(repo.Publish(pid + 1, old, records, []));
            var current = Metadata(path).WithData(GitIndex.Read(path));
            // Only a was handed off. It moved from slot zero to one.
            var next = repo.Begin(pid, owner with { Version = current });
            Assert.Equal(new byte[] { 2 }, next!.Data);
            Assert.Equal("0\0b\0", repo.WriterHints(path, pid)?.Utf8);
        }, twoEntries: true);

    [Theory]
    [InlineData("insert", 1)]
    [InlineData("write", 0)]
    [InlineData("in place", 0)]
    [InlineData("unchanged", 2)]
    [InlineData("same file", 1)]
    [InlineData("unsupported", -1)]
    [InlineData("lost", -1)]
    [InlineData("move", -1)]
    public void RevalidationKeepsOnlyVerifiedPositionsInTheCurrentIndex(string change, int surviving) =>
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
            Assert.True(job.Readable);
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
            if (change == "in place")
            {
                using (var file = File.Open(Path.Combine(view.Root, "b"), FileMode.Open, FileAccess.Write))
                    file.Write("edit"u8);
                Assert.False(job.RootChanged);
            }
            if (change == "lost") repo.RevokeObservation();
            if (change == "move") Moving(job) = 1;
            Assert.Null(repo.WriterHints(view.IndexPath, pid));
            var observation = Watch(repo);
            bool valid = repo.ValidateRebuild();
            if (valid != (surviving >= 0))
            {
                var stats = RebuildTests.Stats(repo, view);
                Assert.Fail($"Unexpected validation result {valid}, root changed={job.RootChanged}, " +
                    $"original paths={observation?.StillWatchingOriginalPaths()}, watching={stats.Watching}, " +
                    $"gap={stats.LastGap} {stats.LastGapDetail} {stats.LastBoundaryDetail}, " +
                    $"invalidation={stats.LastInvalidation}, clean={stats.CleanEntries}");
            }
            job.Cancel("index unavailable");
            Assert.False(repo.Publish(pid + 1, old, records, []));
            Assert.False(repo.TryCheckpoint(pid + 1, old, records));
            if (surviving < 0)
            {
                // A failed read may retain the previous table internally.
                // Until revalidated it cannot narrow a writer's checks.
                Assert.Equal(change == "unsupported" ? "/\0" : null, repo.WriterHints(view.IndexPath, pid)?.Utf8);
                if (change != "unsupported")
                {
                    Assert.False(repo.RebuildState.Journal);
                    Assert.Equal(0, repo.RebuildState.Clean);
                }
                return;
            }
            Assert.Equal(surviving, repo.RebuildState.Clean);
            var current = Metadata(view.IndexPath).WithData(GitIndex.Read(view.IndexPath));
            var hit = repo.Begin(pid + 2, request with { Version = current });
            if (surviving == 0)
                Assert.Same(CacheReply.Rebuilding, hit);
            else
            {
                Assert.Equal(new byte[] { surviving == 2 ? (byte)3 : (byte)4 }, hit!.Data);
                Assert.Equal(surviving == 2 ? "" : "0\0a\0", repo.WriterHints(view.IndexPath, pid)?.Utf8);
            }
        }, twoEntries: true);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CreateHardLinkW(string link, string existing, nint security);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "fills")]
    private static extern ref CacheFills Fills(Repository repo);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "moving")]
    private static extern ref int Moving(Service.Rebuild job);

    // No Git installation or timer. The job owns a disposable child blocked
    // on its input pipe. Drive Begin and checkpoints here using its real PID.
    private static (int Pid, Guid Token) StartBlockedWorker(Repository repo, Service.Rebuild job,
        CacheRequest owner)
    {
        Assert.False(job.ScanningTracked);
        var child = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            "/d /q /c set /p held=") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true })!;
        Worker(job) = child;
        Assert.False(job.ScanningTracked);
        var scan = repo.Begin(child.Id, owner with { Handoff = default }, worker: true)!;
        Assert.False(scan.Hit);
        Assert.False(job.Readable);
        Assert.True(job.ScanningTracked);
        return (child.Id, scan.Token);
    }

    [Theory]
    [InlineData("late", 1)]
    [InlineData("alias", 1)]
    [InlineData("write", 2)]
    [InlineData("exit", 1)]
    [InlineData("published", 3)]
    [InlineData("evicted", 1)]
    [InlineData("lost", 0)]
    [InlineData("move", 0)]
    [InlineData("index", 1)]
    [InlineData("redirect", 0)]
    public void ADeadlineRetainsOnlyPreviouslyAcceptedLiveMatches(string change, int surviving) =>
        WithIndex((_, view) =>
        {
            using var journal = JournalFence.TryOpen(view.Root);
            if (journal == null) return;
            string marker = view.GitDir;
            if (change == "redirect")
            {
                string admin = Path.Combine(view.Root, "admin");
                Directory.Move(marker, admin);
                File.WriteAllText(marker, "gitdir: admin");
                string index = Path.Combine(admin, "index");
                view = view with { GitDir = admin, CommonDir = admin, IndexPath = index,
                    Version = Metadata(index).WithData(GitIndex.Read(index)) };
            }
            var owner = Offer(view, out var records);
            owner.Key[8] = 1;
            owner.Key[10] = 2;
            string name = Guid.NewGuid().ToString("N");
            int pid = Environment.ProcessId;
            var events = new List<ActivityEntry>();
            using var job = new Service.Rebuild(name, log: events.Add);
            using var repo = new Repository(view.Root, rebuild: job);
            var directory = repo.Begin(pid, view)!;
            Assert.True(repo.Publish(pid, directory.Token, [1], []));
            StartPreview(repo, job, owner, records);
            job.WithdrawProgress();
            repo.ApplyChanges(new(false, false, [new("a", ChangeKind.Modified)]));
            var (worker, token) = StartBlockedWorker(repo, job, owner);
            Assert.True(repo.Publish(worker, token, records[..20], [], progress: true));
            Assert.True(job.Readable);
            Assert.Null(repo.WriterHints(view.IndexPath, pid));
            var old = repo.BeginHandoff(pid + 1, owner, FileIdentity.At(view.Root)!.Value);
            Assert.NotEqual(default, old);
            if (change is "late" or "alias" or "write")
            {
                var reader = owner with { Handoff = Guid.NewGuid() };
                Assert.Equal(new byte[] { 1 }, repo.BorrowProgress(pid, reader)!.Data);
                using var frame = OpenSupplement(name, reader, job.Job.Id, pid)!;
                if (change == "late")
                {
                    // The job has expired but the younger ticket is live.
                    Deadline(job) = 0;
                    Assert.True(Fills(repo).Owns(worker, token));
                    Assert.Null(repo.BorrowProgress(pid, reader with { Handoff = default }));
                    Assert.False(repo.Publish(worker, token, records[20..], [], progress: true));
                    Assert.True(frame.Stage(records.AsSpan(20)));
                }
                else
                {
                    Assert.True(frame.Stage(records.AsSpan(20)));
                    job.Advance(repo);
                    Assert.True(repo.Publish(worker, token, records[..20], [], progress: true));
                    Assert.Equal(new byte[] { 3 }, repo.TakeProgressHints(worker, token));
                    // A hint already sent to the worker cannot restore a
                    // match invalidated through a different name.
                    if (change == "alias")
                    {
                        string alias = view.Root + ".alias";
                        Assert.NotEqual(0, CreateHardLinkW(alias, Path.Combine(view.Root, "b"), 0));
                        try { File.AppendAllText(alias, "edited"); }
                        finally { File.Delete(alias); }
                    }
                    else File.AppendAllText(Path.Combine(view.Root, "a"), "edited");
                }
            }
            if (change == "index")
            {
                File.Copy(view.IndexPath, view.IndexPath + ".lock");
                File.Move(view.IndexPath + ".lock", view.IndexPath, true);
            }
            if (change == "redirect") File.WriteAllText(marker, "gitdir: other");
            if (change == "lost") Lost(Worktree(Watch(repo)!)) = true;
            if (change == "move") Moving(job) = 1;
            if (change == "evicted") Assert.True(Fills(repo).Cancel(worker, token));
            if (change == "published")
            {
                Assert.True(repo.Publish(worker, token, records, []));
                Assert.False(job.ScanningTracked);
            }
            if (change == "exit")
            {
                Worker(job)!.StandardInput.Close();
                Assert.True(Worker(job)!.WaitForExit(3000));
            }
            Deadline(job) = 0;
            job.Advance(repo);
            Assert.False(job.Active);
            Assert.False(Service.Rebuild.HasProgress(name));
            var done = events[^1];
            Assert.Equal(change == "move" ? "cancelled" : "failed", done.Reason);
            Assert.Equal(change == "move" ? "root changed" : "worker timeout", done.RebuildDetail);
            Assert.Equal(0, job.Completed);
            int known = System.Numerics.BitOperations.PopCount((uint)surviving);
            Assert.Equal(surviving == 0 ? 0 : 1, repo.RebuildState.Views);
            Assert.Equal(known, repo.RebuildState.Clean);
            Assert.False(repo.Publish(worker, token, records, []));
            Assert.False(repo.Publish(pid + 1, old, records, []));
            Assert.False(repo.TryCheckpoint(pid + 1, old, records));
            Assert.Equal(0, repo.ImportHandoff(pid + 1, old, owner, records));
            if (surviving == 0)
            {
                Assert.Null(done.CleanEntries);
                Assert.Null(repo.WriterHints(view.IndexPath, pid));
                return;
            }
            Assert.Equal(known, done.CleanEntries);
            Assert.Equal(1, done.DirectoryViews);
            Assert.Equal(change is "write" or "alias" ? 1 : 0, done.ForegroundVerified);
            Assert.Equal(change == "late" ? 1 : 0, done.ForegroundRejected);
            Assert.Null(repo.Begin(worker, view with { Key = [.. view.Key, .. token.ToByteArray()] }));
            var current = Metadata(view.IndexPath).WithData(GitIndex.Read(view.IndexPath));
            var next = repo.Begin(pid, owner with { Version = current })!;
            Assert.Equal(ForegroundSamples.Phase.Recovery, next.Job.Phase);
            Assert.Equal(new byte[] { (byte)surviving }, next.Data);
            Assert.Equal(surviving switch { 1 => "b\0", 2 => "a\0", _ => "" },
                repo.WriterHints(view.IndexPath, pid)?.Utf8);
        }, twoEntries: true);

    [Theory]
    [InlineData("collect")]
    [InlineData("probe")]
    [InlineData("progress")]
    [InlineData("final")]
    public void AHelperCarriesOnlyIdenticalSlotsAcrossAnIndexUpdate(string first) =>
        WithIndex((_, view) =>
        {
            using var journal = JournalFence.TryOpen(view.Root);
            if (journal == null) return;
            int pid = Environment.ProcessId;
            var owner = Offer(view, out var records) with { Handoff = default };
            owner.Key[10] = 2;
            using var job = new Service.Rebuild(Guid.NewGuid().ToString("N"));
            using var repo = new Repository(view.Root, rebuild: job);
            Assert.Same(CacheReply.Rebuilding, repo.Begin(pid, owner));
            job.WatchTrigger(repo, FileIdentity.At(view.Root)!.Value);
            var (worker, token) = StartBlockedWorker(repo, job, owner);
            if (first == "probe")
            {
                // A pending preview must retain its original change cursor
                // even when the first replacement is seen on a short probe.
                Assert.True(repo.Publish(worker, token, records[..20], [], progress: true));
                repo.ApplyChanges(new(false, false, [new("b", ChangeKind.Modified)]));
            }
            var a = Entry("a");
            a[40] ^= 1;
            var current = Replace(a);
            if (first == "collect")
            {
                Assert.True(SpinWait.SpinUntil(() =>
                {
                    repo.CollectNotifications();
                    return job.WorkerIndexChanged;
                }, TimeSpan.FromSeconds(3)));
            }
            if (first == "probe")
            {
                Assert.Null(repo.BorrowProgress(pid, current));
                Assert.False(job.Readable);
            }
            if (first != "final")
            {
                Assert.True(repo.Publish(worker, token, records, [], progress: true));
                Assert.True(job.WorkerIndexChanged);
                Assert.True(job.ScanningTracked);
                Assert.Null(repo.BorrowProgress(pid, owner));
                CheckMatches();
                // Returning to the old bytes does not lift the veto.
                current = Replace(Entry("a"));
                Assert.True(repo.Publish(worker, token, records, [], progress: true));
                CheckMatches();
            }
            Assert.True(repo.Publish(worker, token, records, []));
            Assert.True(job.WorkerIndexChanged);
            Assert.True(job.Published);
            Assert.False(job.Accepts(worker, view with { Version = current.Version }));
            CheckMatches();
            Assert.Null(repo.WriterHints(view.IndexPath, pid));
            job.Cancel();
            Assert.Equal(first == "probe" ? "/\0" : "a\0", repo.WriterHints(view.IndexPath, pid)?.Utf8);

            void CheckMatches()
            {
                var reply = repo.BorrowProgress(pid, current);
                if (first == "probe")
                {
                    Assert.Equal(0, repo.RebuildState.Clean);
                    Assert.Null(reply);
                }
                else Assert.Equal(new byte[] { 2 }, reply!.Data);
            }

            CacheRequest Replace(byte[] entry)
            {
                var bytes = Create(2, [entry, Entry("b")]);
                File.WriteAllBytes(view.IndexPath + ".lock", bytes);
                File.Move(view.IndexPath + ".lock", view.IndexPath, true);
                return owner with { Version = Metadata(view.IndexPath).WithData(GitIndex.Parse(bytes)) };
            }
        }, twoEntries: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void StructuralChangeBeforeTheFirstCheckpointStopsOnlyTheOriginalScan(bool evicted) =>
        WithIndex((_, view) =>
        {
            using var journal = JournalFence.TryOpen(view.Root);
            if (journal == null) return;
            var owner = Offer(view, out var records);
            var events = new List<ActivityEntry>();
            using var job = new Service.Rebuild(Guid.NewGuid().ToString("N"), log: events.Add);
            using var repo = new Repository(view.Root, rebuild: job);
            // The trigger passed no frame, so this job has never had a
            // readable owner or worker preview.
            owner = owner with { Handoff = default };
            Assert.Same(CacheReply.Rebuilding, repo.Begin(Environment.ProcessId, owner));
            var (worker, token) = StartBlockedWorker(repo, job, owner);
            File.WriteAllBytes(view.IndexPath + ".lock", Create(2, [Entry("a"), Entry("c")]));
            Assert.True(repo.WatchSignals![0].WaitOne(TimeSpan.FromSeconds(3)));
            repo.CollectNotifications();
            Assert.True(job.ScanningTracked);
            if (evicted) Assert.True(Fills(repo).Cancel(worker, token));
            File.Move(view.IndexPath + ".lock", view.IndexPath, true);
            Assert.True(SpinWait.SpinUntil(() =>
            {
                repo.CollectNotifications();
                return !job.ScanningTracked;
            }, TimeSpan.FromSeconds(3)));
            Assert.True(Worker(job)!.WaitForExit(3000));
            job.Advance(repo);
            Assert.Equal("cancelled", events[^1].Reason);
            Assert.Equal(evicted ? "ticket invalidated" : "index unavailable", events[^1].RebuildDetail);
            Assert.Null(events[^1].FirstVerifiedMs);
            Assert.False(repo.Publish(worker, token, records, []));
        }, twoEntries: true);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void AStructuralChangeRetiresTheWorkerTicketWithoutLosingVerifiedMatches(bool supplement, bool evicted) =>
        WithIndex((_, view) =>
        {
            using var journal = JournalFence.TryOpen(view.Root);
            if (journal == null) return;
            int pid = Environment.ProcessId;
            string name = Guid.NewGuid().ToString("N");
            var events = new List<ActivityEntry>();
            var owner = Offer(view, out var records);
            using var job = new Service.Rebuild(name, log: events.Add);
            using var repo = new Repository(view.Root, rebuild: job);
            StartPreview(repo, job, owner, records);
            job.WithdrawProgress();
            repo.ApplyChanges(new(false, false, [new("a", ChangeKind.Modified)]));
            var (worker, token) = StartBlockedWorker(repo, job, owner);
            Assert.True(repo.Publish(worker, token, records[..20], [], progress: true));
            var reader = owner with { Handoff = Guid.NewGuid() };
            if (supplement)
            {
                Assert.Equal(new byte[] { 1 }, repo.BorrowProgress(pid, reader)!.Data);
                using var frame = OpenSupplement(name, reader, job.Job.Id, pid)!;
                Assert.True(frame.Stage(records.AsSpan(20)));
            }
            // Losing the ticket before the index check is different from
            // RejectIndex retiring a live ticket during that check.
            if (evicted) Assert.True(Fills(repo).Cancel(worker, token));
            File.WriteAllBytes(view.IndexPath + ".lock", Create(2, [Entry("a"), Entry("c")]));
            File.Move(view.IndexPath + ".lock", view.IndexPath, true);
            var current = Metadata(view.IndexPath).WithData(GitIndex.Read(view.IndexPath));
            if (supplement) job.Advance(repo);
            else
            {
                Assert.Null(repo.BorrowProgress(pid, reader with { Version = current }));
                if (!evicted)
                {
                    Assert.True(job.ScanningTracked);
                    Assert.False(repo.Publish(worker, token, records, [], progress: true));
                }
            }
            Assert.True(Worker(job)!.WaitForExit(3000));
            job.Advance(repo);
            Assert.Equal(evicted ? "ticket invalidated" : "index unavailable", events[^1].RebuildDetail);
            Assert.Equal(1, repo.RebuildState.Clean);
            Assert.False(repo.Publish(worker, token, records, []));
            Assert.Equal(new byte[] { 1 }, repo.Begin(pid, reader with { Version = current })!.Data);
        }, twoEntries: true);
}
