using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using static System.Buffers.Binary.BinaryPrimitives;
using static FastGit.IndexFixture;
using static FastGit.RebuildProgressTests;
using static FastGit.RepositoryFixture;

namespace FastGit;

[Collection("Volume journal")]
public sealed partial class TrackedCheckpointTests
{
    [Fact]
    public void OnlyTwoOriginalBitmapsAreRetainedUntilTheTicketsRetire()
    {
        var fills = new CacheFills();
        var bitmap = new byte[CacheProtocol.ExtraLimit];
        Guid Begin() => fills.Begin(1, CacheKind.Tracked, "key", true, refresh: bitmap);
        var first = Begin();
        var ticket = fills.Pending(1, first)!;
        Assert.Same(bitmap, ticket.Initial);
        Assert.Same(bitmap, fills.Pending(1, Begin())!.Initial);
        Assert.True(ticket.TakeRefresh(early: false));
        Assert.Null(ticket.Initial);
        Assert.False(ticket.TakeRefresh(early: true));
        var third = fills.Pending(1, Begin())!;
        Assert.Null(third.Initial);
        Assert.False(third.TakeRefresh(early: true));
        Assert.True(third.TakeRefresh(early: false));
        Assert.False(third.TakeRefresh(early: false));
        Assert.True(fills.Cancel(1, first));
        var next = Begin();
        Assert.Same(bitmap, fills.Pending(1, next)!.Initial);

        long later = Stopwatch.GetTimestamp() + Stopwatch.Frequency * (CacheFills.LifetimeMs / 1000 + 1);
        var replacement = fills.Begin(2, CacheKind.Tracked, "key", true, started: later, refresh: bitmap);
        Assert.False(fills.Owns(1, next));
        Assert.Same(bitmap, fills.Pending(2, replacement)!.Initial);
    }

    [Fact]
    public void TheHistoryLimitIsRelativeToEachBeginAndDoesNotTruncatePublication()
    {
        var fills = new CacheFills();
        var first = fills.Begin(1, CacheKind.Tracked, "key", true, refresh: [1]);
        fills.Observe(7u);
        var second = fills.Begin(2, CacheKind.Tracked, "key", true, refresh: [1]);
        // Two batch headers of 256 bytes and 26,208 charged IDs fill 2 MiB.
        for (int i = 1; i < 26208; i++) fills.Observe(8u);
        Assert.True(fills.CheckpointChanges(1, first)!.SetEquals([7u, 8u]));
        fills.Observe(9u);
        Assert.Null(fills.CheckpointChanges(1, first));
        Assert.True(fills.CheckpointChanges(2, second)!.SetEquals([8u, 9u]));
        fills.Observe([new("unrelated", ChangeKind.Modified)]);
        Assert.Null(fills.CheckpointChanges(2, second));
        Assert.NotNull(fills.Take(1, first, out var ids, out var paths));
        Assert.True(ids.SetEquals([7u, 8u, 9u]));
        Assert.Equal("unrelated", Assert.Single(paths).Path);
    }

    [Fact]
    public void PositiveFramesRequireAnExistingPathTableAndAnUnborrowedLegalSlot()
    {
        var cache = new TrackedCache(GitIndex.Parse(Create(2,
            [Entry("a"), Entry("b"), Entry("c"), Entry("d", assumeValid: true)])));
        static byte[] Record(int pos, uint id)
        {
            var record = new byte[20];
            WriteInt32LittleEndian(record, pos);
            WriteUInt128LittleEndian(record.AsSpan(4), id);
            return record;
        }

        bool Apply(byte[] data) => cache.Apply(data, [], progress: true, borrowed: [1]);
        var b = Record(1, 2);
        Assert.False(Apply(b));
        Assert.True(cache.Apply(Record(0, 1), [], singleLink: false));
        Assert.False(Apply(Record(0, 4)));
        Assert.False(Apply([.. b, .. Record(2, 0)]));
        Assert.False(Apply([.. b, .. b]));
        Assert.False(Apply([.. Record(2, 3), .. b]));
        Assert.False(Apply([.. b, .. Record(3, 4)]));
        Assert.False(Apply([.. b, .. Record(4, 5)]));
        Assert.Equal(1, cache.Bitmap()[0]);
        Assert.True(Apply([.. b, .. Record(2, 2)]));
        Assert.Equal(1, cache.Bitmap()[0]);
        Assert.True(cache.Apply([.. b, .. Record(2, 3)], [2u], progress: true, borrowed: [1]));
        Assert.Equal(5, cache.Bitmap()[0]);
        Assert.False(cache.CanMatchWrites);
    }

    private static void WithReaders(Action<Repository, CacheRequest, byte[], CacheReply, CacheReply> run) =>
        WithIndex((_, view) =>
        {
            using var journal = JournalFence.TryOpen(view.Root);
            if (journal == null) return;
            var owner = NearCold(view, out var records);
            using var job = new Service.Rebuild(Guid.NewGuid().ToString("N"));
            using var repo = new Repository(view.Root, rebuild: job);
            StartPreview(repo, job, owner, records);
            job.Cancel();
            var first = repo.Begin(1, owner)!;
            var peer = repo.Begin(2, owner with { Handoff = Guid.NewGuid() })!;
            run(repo, owner, records[20..], first, peer);
        });

    [Fact]
    public void EarlyReadsAndCheckpointsAreIndependentAndOnlyNetGainsWakePeers() =>
        WithReaders((repo, owner, data, first, peer) =>
        {
            Assert.False(repo.TryCheckpoint(2, first.Token, data));
            Assert.False(repo.TryCheckpoint(1, Guid.NewGuid(), data));
            Assert.False(repo.TryCheckpoint(1, first.Token, []));
            Assert.False(repo.TryCheckpoint(1, first.Token, data[..19]));
            Assert.Equal(1, repo.RefreshTracked(1, first.Token, early: true)![0]);
            Assert.True(repo.TryCheckpoint(1, first.Token, data));
            Assert.False(repo.TryCheckpoint(1, first.Token, data));
            var early = repo.RefreshTracked(2, peer.Token, early: true)!;
            Assert.Equal(3, early[0]);
            Assert.Equal(1, peer.Data[0]);
            Assert.Null(repo.RefreshTracked(2, peer.Token, early: true));
            Assert.False(repo.TryCheckpoint(2, peer.Token, data));
            Assert.True(repo.Publish(1, first.Token, data, []));
            Assert.Equal(3, repo.RefreshTracked(2, peer.Token, early: false)![0]);
            Assert.Null(repo.RefreshTracked(2, peer.Token, early: false));
            // A final negative check must still be applied after an early hit.
            var revoke = new byte[peer.Data.Length];
            revoke[0] = 2;
            Assert.True(repo.Publish(2, peer.Token, [], revoke));
            Assert.Equal(1, repo.RebuildState.Clean);
            Assert.Equal(3, early[0]);
        });

    [Fact]
    public void PathsBlockOnlyTheEarlyBatchAndTheThirdReaderKeepsItsFinalRead() =>
        WithReaders((repo, owner, data, first, peer) =>
        {
            var third = repo.Begin(3, owner with { Handoff = Guid.NewGuid() })!;
            Assert.False(repo.TryCheckpoint(3, third.Token, data));
            Assert.Null(repo.RefreshTracked(3, third.Token, early: true));
            repo.ApplyChanges(new(false, false, [new("other", ChangeKind.Added)]));
            Assert.False(repo.TryCheckpoint(1, first.Token, data));
            Assert.Equal(1, repo.RefreshTracked(2, peer.Token, early: true)![0]);
            Assert.True(repo.Publish(1, first.Token, data, []));
            Assert.Equal(3, repo.RefreshTracked(2, peer.Token, early: false)![0]);
            Assert.Equal(3, repo.RefreshTracked(3, third.Token, early: false)![0]);
        });

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CreateHardLinkW(string link, string existing, nint security);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnOutsideWriteDrainedByAnotherReaderBlocksOldChecks(bool afterCheckpoint) =>
        WithReaders((repo, owner, data, first, peer) =>
        {
            if (afterCheckpoint)
            {
                Assert.True(repo.TryCheckpoint(1, first.Token, data));
                Assert.Equal(3, repo.RefreshTracked(2, peer.Token, early: true)![0]);
            }
            string alias = owner.Root + ".alias";
            Assert.NotEqual(0, CreateHardLinkW(alias, Path.Combine(owner.Root, "b"), 0));
            try
            {
                File.WriteAllText(alias, "edited");
                var other = repo.Begin(3, owner with { Handoff = default })!;
                Assert.Equal(1, other.Data[0]);
                if (!afterCheckpoint) Assert.False(repo.TryCheckpoint(1, first.Token, data));
                Assert.Equal(1, repo.RefreshTracked(2, peer.Token, early: false)![0]);
                Assert.True(repo.Publish(1, first.Token, data, []));
                Assert.Equal(1, repo.RebuildState.Clean);
            }
            finally { File.Delete(alias); }
        });

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "watch")]
    private static extern ref Observation? Watch(Repository repo);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "journal")]
    private static extern ref JournalFence? Journal(Observation watch);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "lastRead")]
    private static extern ref DrainResult LastRead(JournalFence journal);

    [Fact]
    public void ADeferredFinalProbeRetiresEarlyWorkWhileADeferredEarlyReadKeepsTheFinalProbe() =>
        WithReaders((repo, owner, data, first, peer) =>
        {
            LastRead(Journal(Watch(repo)!)!) = DrainResult.Deferred;
            Assert.Null(repo.RefreshTracked(1, first.Token, early: false));
            Assert.Null(repo.RefreshTracked(2, peer.Token, early: true));
            Assert.NotNull(repo.Begin(3, owner with { Handoff = default }));
            Assert.Null(repo.RefreshTracked(1, first.Token, early: true));
            Assert.False(repo.TryCheckpoint(1, first.Token, data));
            Assert.Null(repo.RefreshTracked(2, peer.Token, early: true));
            Assert.True(repo.TryCheckpoint(2, peer.Token, data));
            Assert.Equal(3, repo.RefreshTracked(2, peer.Token, early: false)![0]);
            Assert.True(repo.Publish(1, first.Token, data, []));
        });

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "worktree")]
    private static extern ref DirectoryWatch Worktree(Observation watch);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_lost")]
    private static extern ref bool Lost(DirectoryWatch watch);

    [Theory]
    [InlineData("gap")]
    [InlineData("index")]
    [InlineData("settings")]
    public void ObsoleteTicketsCannotCheckpointRefreshOrPublish(string reason) =>
        WithReaders((repo, owner, data, first, peer) =>
        {
            if (reason == "gap") Lost(Worktree(Watch(repo)!)) = true;
            else if (reason == "index")
            {
                File.Copy(owner.IndexPath, owner.IndexPath + ".lock");
                File.Move(owner.IndexPath + ".lock", owner.IndexPath, true);
            }
            else
            {
                owner.Key[1] ^= 1;
                Assert.Same(CacheReply.Rebuilding, repo.Begin(Environment.ProcessId, owner));
            }
            Assert.False(repo.TryCheckpoint(1, first.Token, data));
            Assert.Null(repo.RefreshTracked(2, peer.Token, early: true));
            Assert.Null(repo.RefreshTracked(2, peer.Token, early: false));
            Assert.False(repo.Publish(1, first.Token, data, []));
        });
}
