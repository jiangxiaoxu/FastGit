using static System.Buffers.Binary.BinaryPrimitives;
using static FastGit.IndexFixture;
using static FastGit.RepositoryFixture;

namespace FastGit;

[Collection("Volume journal")]
public sealed class RebuildProgressTests
{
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
