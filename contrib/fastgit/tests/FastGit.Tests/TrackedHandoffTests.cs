using System.Runtime.InteropServices;
using System.Text.Json;
using static System.Buffers.Binary.BinaryPrimitives;
using static FastGit.IndexFixture;

namespace FastGit;

[Collection("Volume journal")]
public sealed class TrackedHandoffTests
{
    private static CacheRequest Offer(CacheRequest view)
    {
        byte[] key = new byte[CacheProtocol.KeySize];
        key[0] = 2;
        key[4] = key[8] = key[10] = 1;
        return view with { Kind = CacheKind.Tracked, Key = key, Command = 1, Handoff = Guid.NewGuid() };
    }

    [Fact]
    public void TransferNamesNeverEnterTheStatKeyOrWorkerPlan() =>
        RepositoryFixture.WithIndex((_, view) =>
        {
            var offer = Offer(view);
            var decoded = CacheProtocol.Decode(CacheProtocol.Encode(offer));
            Assert.Equal(offer.Handoff, decoded.Handoff);
            Assert.Equal(offer.Command, decoded.Command);
            Assert.Equal(offer.Key, decoded.Key);
            var worker = decoded with { Handoff = default, Command = 0 };
            Assert.Equal(view with { Kind = CacheKind.Tracked, Key = decoded.Key }, worker);
            Assert.Throws<InvalidDataException>(() => CacheProtocol.Encode(view with { Handoff = offer.Handoff }));
            offer.Key[12] = 1;
            Assert.Throws<InvalidDataException>(() => CacheProtocol.Encode(offer));
        });

    [Fact]
    public void BothSidesMayArriveFirstButOnlyOneCompleteFrameCanPass()
    {
        if (!OperatingSystem.IsWindows()) return;
        var job = ForegroundSamples.Tag.Job(7, Environment.ProcessId, "cold start");
        var nonce = Guid.NewGuid();
        using var client = TrackedHandoff.Open(nonce, job, 2)!;
        using var daemon = TrackedHandoff.Open(nonce, job, 2)!;
        byte[] data = new byte[40];
        data[4] = 7;
        Assert.False(client.Stage(data));
        Assert.Null(daemon.Read(out _));
        Assert.True(daemon.Arm());
        Assert.False(daemon.Arm());
        Assert.False(client.Stage([]));
        Assert.False(client.Stage(data.AsSpan(0, 39)));
        Assert.False(client.Stage(new byte[60]));
        Assert.Null(daemon.Read(out _));
        using var other = TrackedHandoff.Open(nonce, job with { Owner = job.Owner + 1 }, 2)!;
        Assert.False(other.Stage(data));
        Assert.True(client.Stage(data));
        Assert.False(client.Stage(data));
        Assert.False(daemon.Arm());
        var snapshot = daemon.Read(out _);
        Assert.Equal(data, snapshot);
        data[4]++;
        Assert.Equal(7, snapshot![4]);
        using var next = TrackedHandoff.Open(nonce, job with { Id = job.Id + 1 }, 2)!;
        Assert.Null(next.Read(out _));
        Assert.True(next.Arm());
        using var late = TrackedHandoff.Open(nonce, job with { Id = job.Id + 1 }, 2)!;
        Assert.True(late.Stage(data));
        Assert.Equal(data, next.Read(out _));
    }

    private static CacheRequest SessionRequest(DirectoryInfo temp)
    {
        string root = temp.CreateSubdirectory("worktree").FullName;
        string git = Path.Combine(root, ".git");
        return Offer(new(root, git, git, Path.Combine(git, "index"),
            new(default, 1, 2, 128, 1, 20), CacheKind.Tracked, []));
    }

    [Theory]
    [InlineData(11, false)]
    [InlineData(11, true)]
    [InlineData(22, true)]
    [InlineData(0, false)]
    public void SessionFramesKeepTheNativeGateAndShareOnlyTheLocalWakeup(int owner, bool listings)
    {
        if (!OperatingSystem.IsWindows()) return;
        var temp = Directory.CreateTempSubdirectory("fastgit-frame-");
        try
        {
            const int pid = 11;
            bool supplement = owner != pid;
            string name = Guid.NewGuid().ToString("N");
            var job = ForegroundSamples.Tag.Job(7, owner, "cold start");
            var request = SessionRequest(temp);
            if (listings) request.Key[8] = request.Key[10] = 0;
            using var local = supplement ? TrackedHandoff.PrepareSupplement(name, request, job.Id, pid)! :
                TrackedHandoff.Open(request, job)!;
            using var daemon = TrackedHandoff.Offer(name, request, job, pid, out var offer, temp.FullName)!;
            Assert.NotEqual(request.Handoff, offer.Nonce);
            if (supplement) Assert.True(daemon.Arm());
            using var client = TrackedHandoff.Accept(name, request, job, pid, offer, temp.FullName)!;
            Assert.Equal(request.Handoff, client.Id);
            Assert.Equal(supplement, client.IsSupplement);
            byte[] records = new byte[20];
            records[4] = 17;
            if (!supplement)
            {
                Assert.True(client.Waiting);
                Assert.False(client.Stage(records));
                Assert.True(daemon.Arm());
            }
            daemon.Notify();
            daemon.SetPeers(true);
            Assert.Equal(1, Marshal.ReadInt32(client.Gate));
            Assert.Equal(1, Marshal.ReadInt32(client.Gate, 4));
            Assert.Equal(1, Marshal.ReadInt32(client.Gate, 8));
            Assert.True(local.Waiting);
            Assert.False(client.Stage(new byte[40]));
            byte[] pages = [1, 0, 0, 0, 0, 0, (byte)'x', (byte)'/', 0, 0];
            if (supplement) Assert.False(client.Stage(records, pages));
            if (!listings || supplement) pages = [];
            Assert.True(client.Stage(records, pages));
            if (pages.Length == 0)
            {
                Assert.True(daemon.Staged!.WaitOne(0));
                Assert.True(local.Staged!.WaitOne(0));
            }
            else Assert.Null(daemon.Staged);
            Assert.Equal(records, daemon.Read(out var raw));
            Assert.True(raw.SequenceEqual(pages));
            Assert.Null(daemon.Read(out _));
            Assert.Null(TrackedHandoff.Accept(name, request, job, pid, offer, temp.FullName));
        }
        finally { temp.Delete(true); }
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(true, 1 << 20)]
    [InlineData(false, 0)]
    public void FailedSessionIoDiscardsTheEntireFrame(bool writing, int prefix)
    {
        if (!OperatingSystem.IsWindows()) return;
        var temp = Directory.CreateTempSubdirectory("fastgit-frame-io-");
        try
        {
            const int pid = 11;
            string name = Guid.NewGuid().ToString("N");
            var job = ForegroundSamples.Tag.Job(7, pid, "cold start");
            var request = SessionRequest(temp);
            if (prefix != 0) request = request with { Version = request.Version with { Entries = 1 + prefix / 128 } };
            request.Key[8] = request.Key[10] = 0;
            using var daemon = TrackedHandoff.Offer(name, request, job, pid, out var offer, temp.FullName)!;
            using var client = TrackedHandoff.Accept(name, request, job, pid, offer, temp.FullName)!;
            Assert.True(daemon.Arm());
            byte[] records = new byte[20];
            byte[] pages = new byte[prefix + 10];
            pages[0] = 1;
            if (!writing) Assert.True(client.Stage(records, pages));

            // Fail after the records and, optionally, a complete page batch.
            string path = Assert.Single(temp.EnumerateFiles("*", SearchOption.AllDirectories)).FullName;
            using (var blocker = new FileStream(path, FileMode.Open, FileAccess.ReadWrite,
                FileShare.ReadWrite | FileShare.Delete))
            {
                long start = Environment.SystemPageSize + records.Length;
                blocker.Lock(start + prefix, pages.Length - prefix);
                if (writing) Assert.False(client.Stage(records, pages));
                if (prefix != 0)
                {
                    blocker.Position = start;
                    Assert.Equal(1, blocker.ReadByte());
                }
                Assert.Equal(!writing, daemon.Ready);
                Assert.Null(daemon.Read(out var raw));
                Assert.True(raw.IsEmpty);
            }
            Assert.False(client.Stage(records, pages));
            Assert.False(daemon.Arm());
            Assert.Null(daemon.Read(out _));
        }
        finally { temp.Delete(true); }
    }

    [Fact]
    public void SessionOffersRejectMismatchedBindingsEvenWhenALocalFrameIsArmed()
    {
        if (!OperatingSystem.IsWindows()) return;
        var temp = Directory.CreateTempSubdirectory("fastgit-binding-");
        try
        {
            const int pid = 11;
            string name = Guid.NewGuid().ToString("N");
            var job = ForegroundSamples.Tag.Job(7, 0, "manual");
            var request = SessionRequest(temp);
            using var local = TrackedHandoff.PrepareSupplement(name, request, job.Id, pid)!;
            Assert.True(local.Arm());
            using var daemon = TrackedHandoff.Offer(name, request, job, pid, out var offer, temp.FullName)!;
            Assert.True(daemon.Arm());
            Assert.Null(TrackedHandoff.Accept(name, request, job, pid, default, temp.FullName));
            Assert.Null(TrackedHandoff.Accept(name, request, job, pid + 1, offer, temp.FullName));
            Assert.Null(TrackedHandoff.Accept(name, request, job with { Id = 8 }, pid, offer, temp.FullName));
            Assert.Null(TrackedHandoff.Accept(name, request, job with { Owner = pid }, pid, offer, temp.FullName));
            Assert.Null(TrackedHandoff.Accept(name, request with { Handoff = Guid.NewGuid() },
                job, pid, offer, temp.FullName));
            Assert.Null(TrackedHandoff.Accept(name, request, job, pid,
                offer with { Identity = offer.Identity with { Id = offer.Identity.Id + 1 } }, temp.FullName));
            daemon.Revoke();
            Assert.Null(TrackedHandoff.Accept(name, request, job, pid, offer, temp.FullName));
            Assert.True(local.Observing);
        }
        finally { temp.Delete(true); }
    }

    [Theory]
    [InlineData(0, 256, true)]
    [InlineData(20, 236, true)]
    [InlineData(20, 237, false)]
    [InlineData(40, 216, true)]
    [InlineData(40, 4, false)]
    public void PagesUseOnlyTheSpaceLeftByActualStats(int tracked, int bytes, bool accepted)
    {
        if (!OperatingSystem.IsWindows()) return;
        var job = ForegroundSamples.Tag.Job(1, Environment.ProcessId, "cold start");
        using var transfer = TrackedHandoff.Open(Guid.NewGuid(), job, 2, listings: true)!;
        var records = new byte[tracked];
        var pages = new byte[bytes];
        pages[0] = 1;
        Assert.True(transfer.Arm());
        Assert.False(transfer.Stage(new byte[60], pages));
        Assert.True(transfer.Stage(records, pages));
        Assert.Equal(records, transfer.Read(out var raw));
        Assert.Equal(accepted ? bytes : 0, raw.Length);
        if (accepted) Assert.True(raw.SequenceEqual(pages));
    }

    [Theory]
    [InlineData("remembered")]
    [InlineData("reused pid")]
    [InlineData("index")]
    [InlineData("root")]
    public void IneligibleReadersNeverArmTheMapping(string change) =>
        RepositoryFixture.WithIndex((_, view) =>
        {
            var offer = Offer(view);
            if (change == "index")
                offer = offer with { Version = offer.Version with { DigestLow = offer.Version.DigestLow ^ 1 } };
            var root = FileIdentity.At(view.Root)!.Value;
            if (change == "root") root = root with { Id = root.Id + 1 };
            using var job = new Service.Rebuild(Guid.NewGuid().ToString("N"),
                change == "reused pid" ? DateTime.UnixEpoch.ToFileTimeUtc() : 0);
            using var repo = new Repository(view.Root, rebuild: job);
            if (change == "remembered")
                job.QueueGap(Environment.ProcessId, offer, offer with { });
            else
                Assert.Same(CacheReply.Rebuilding, repo.Begin(Environment.ProcessId, offer));
            using var client = TrackedHandoff.Open(offer, job.Job)!;
            job.WatchTrigger(repo, root);
            Assert.False(client.Stage(new byte[20]));
            Assert.False(job.Published);
            Assert.False(job.Readable);
        });

    [Theory]
    [InlineData("unchanged", 2)]
    [InlineData("write", 1)]
    [InlineData("replace index", 1)]
    [InlineData("malformed", 0)]
    [InlineData("cancel", 0)]
    [InlineData("rules", 2)]
    [InlineData("pages only", 0)]
    [InlineData("worker directory", 2)]
    public void ImportUsesTheOriginalObservationWindowAndPersistedIndex(string change, int expected) =>
        RepositoryFixture.WithIndex((_, view) =>
        {
            using var journal = JournalFence.TryOpen(view.Root);
            if (journal == null) return;
            int pid = Environment.ProcessId;
            byte[] data = new byte[40];
            for (int i = 0; i < 2; i++)
            {
                string path = Path.Combine(view.Root, i == 0 ? "a" : "b");
                File.WriteAllText(path, "file");
                WriteInt32LittleEndian(data.AsSpan(20 * i), i);
                WriteUInt128LittleEndian(data.AsSpan(20 * i + 4), FileIdentity.At(path)!.Value.Id);
            }
            if (change == "malformed") WriteInt32LittleEndian(data.AsSpan(20), 0);
            var root = FileIdentity.At(view.Root)!.Value;
            var offer = Offer(view);
            if (change != "worker directory") offer.Key[8] = offer.Key[10] = 0;
            if (change == "pages only") data = [];
            using var job = new Service.Rebuild(Guid.NewGuid().ToString("N"));
            using var repo = new Repository(view.Root, rebuild: job);
            Assert.Same(CacheReply.Rebuilding, repo.Begin(pid, offer));
            using var client = TrackedHandoff.Open(offer, job.Job)!;
            byte[] raw = [1, 0, 0, 0, 0, 0, (byte)'x', (byte)'/', 0, 0];
            Assert.False(client.Stage(data, raw));
            job.WatchTrigger(repo, root);
            // Keep the live process as owner. Exercise the same import
            // with an independent ticket instead of starting a helper.
            var ticket = repo.BeginHandoff(pid, offer, root);
            Assert.NotEqual(default, ticket);
            Assert.True(client.Stage(data, raw));
            Assert.False(repo.Publish(pid, ticket, data, []));
            Assert.False(repo.Publish(pid, offer.Handoff, data, []));
            Assert.Null(repo.WriterHints(view.IndexPath, pid));
            if (change == "write")
                repo.ApplyChanges(new(false, false, [new("a", ChangeKind.Modified)]));
            if (change == "rules")
                repo.ApplyChanges(new(false, true, []));
            if (change == "replace index")
            {
                byte[] next = Create(2, [Entry("a", mode: 0x81ed), Entry("b")], skipHash: true);
                File.WriteAllBytes(view.IndexPath + ".lock", next);
                File.Move(view.IndexPath + ".lock", view.IndexPath, true);
            }
            var records = client.Read(out var pages);
            Assert.NotNull(records);
            if (change == "cancel") repo.Execute(new(view.Root, ["cache", "invalidate"]));
            Assert.Equal(expected, repo.ImportHandoff(pid, ticket, offer, records, pages));
            Assert.Equal(0, repo.ImportHandoff(pid, ticket, offer, data));
            Assert.Equal(expected, repo.RebuildState.Clean);
            Assert.Equal(0, repo.RebuildState.Views);
            Assert.Equal(change is "unchanged" or "write" or "pages only", DirectoryBytes() != 0);
            Assert.False(job.Published);
            Assert.False(job.Readable);
            // Probe without offering another frame. Verified entries are
            // available even while the owner is alive and has not signalled.
            var reader = offer with { Handoff = default };
            if (change == "replace index")
            {
                Assert.Null(repo.BorrowProgress(pid + 1, reader));
                var current = RepositoryFixture.Metadata(view.IndexPath).WithData(GitIndex.Read(view.IndexPath));
                reader = reader with { Version = current };
            }
            var preview = repo.BorrowProgress(pid + 1, reader);
            if (expected == 0) Assert.Null(preview);
            else
            {
                Assert.NotNull(preview);
                Assert.Equal(new byte[] { expected == 2 ? (byte)3 : (byte)2 }, preview.Data);
            }
            if (job.Active)
            {
                view.Key[0] = 0x80;
                Assert.Same(CacheReply.Rebuilding, repo.Begin(pid + 1, view));
                repo.RevokeObservation();
                Assert.Equal(0, DirectoryBytes());
                Assert.Null(repo.BorrowProgress(pid + 1, reader));
            }

            long DirectoryBytes() => JsonSerializer.Deserialize(
                repo.Execute(new(view.Root, ["stats", "--json"])).Output,
                Reports.Default.ServiceStats)!.DirectoryBytes;
        }, twoEntries: true);
}
