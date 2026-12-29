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
    public void BorrowedPositivesAreVetoedPerTicketWithoutMutatingAnyReply()
    {
        var fills = new CacheFills();
        byte[] bitmap = [1];
        Guid Begin() => fills.Begin(1, CacheKind.Tracked, "key", true, refresh: bitmap);
        var first = Begin();
        var ticket = fills.Pending(1, first)!;
        var second = fills.Pending(1, Begin())!;
        var third = fills.Pending(1, Begin())!;
        var earlier = ticket.Lend([2]);
        var later = ticket.Lend([4]);
        Assert.Equal(new byte[] { 1 }, bitmap);
        Assert.Equal(new byte[] { 2 }, earlier);
        Assert.Equal(new byte[] { 4 }, later);
        Assert.Equal(new byte[] { 7 }, ticket.Borrowed);
        Assert.Same(bitmap, second.Borrowed);
        Assert.Same(bitmap, third.Borrowed);
        Assert.Equal(new byte[] { 0 }, third.Lend([0]));
        Assert.Equal(new byte[] { 1 }, third.Borrowed);
        Assert.True(fills.Cancel(1, first));
        Assert.Null(fills.Pending(1, first));
        var next = fills.Begin(1, CacheKind.Tracked, "key", false, refresh: []);
        var cold = fills.Pending(1, next)!;
        Assert.Equal(new byte[] { 8 }, cold.Lend([8]));
        Assert.Equal(new byte[] { 8 }, cold.Borrowed);

        long expired = Stopwatch.GetTimestamp() + Stopwatch.Frequency * (CacheFills.LifetimeMs / 1000 + 1);
        var replacement = fills.Begin(2, CacheKind.Tracked, "key", true, started: expired, refresh: bitmap);
        Assert.False(fills.Owns(1, next));
        Assert.Same(bitmap, fills.Pending(2, replacement)!.Borrowed);
    }

    [Fact]
    public void EachReaderKeepsItsOwnChangeHistoryThroughEveryCheckpointAndFinalPublish()
    {
        var cache = new TrackedCache(GitIndex.Parse(Create(2, [Entry("a"), Entry("b")])));
        var fills = new CacheFills();
        var first = fills.Begin(1, CacheKind.Tracked, "key", true, refresh: [1]);
        fills.Observe(7u);
        fills.Observe([new("a", ChangeKind.Modified)]);
        var second = fills.Begin(2, CacheKind.Tracked, "key", true, refresh: [1]);
        fills.Observe(8u);
        Assert.NotNull(fills.TakePublication(1, first, true, cache, out var before));
        Assert.True(before.Files.SetEquals([7u, 8u]));
        Assert.Equal(new byte[] { 1 }, before.Blocked);
        fills.Observe(9u);
        fills.Observe([new("b", ChangeKind.Modified)]);
        Assert.NotNull(fills.TakePublication(2, second, true, cache, out var peer));
        Assert.True(peer.Files.SetEquals([8u, 9u]));
        Assert.Equal(new byte[] { 2 }, peer.Blocked);
        Assert.NotNull(fills.TakePublication(1, first, false, cache, out var after));
        Assert.True(after.Files.SetEquals([7u, 8u, 9u]));
        Assert.Equal(new byte[] { 3 }, after.Blocked);
        Assert.Equal(new byte[] { 2 }, peer.Blocked);
        Assert.True(fills.Owns(2, second));
    }

    [Fact]
    public void PositiveFramesValidateEverySlotBeforeSkippingBorrowedChecks()
    {
        var index = GitIndex.Parse(Create(2,
            [Entry("a"), Entry("b"), Entry("c"), Entry("d", assumeValid: true)]));
        var cache = new TrackedCache(index);
        static byte[] Record(int pos, uint id)
        {
            var record = new byte[20];
            WriteInt32LittleEndian(record, pos);
            WriteUInt128LittleEndian(record.AsSpan(4), id);
            return record;
        }

        bool Apply(byte[] data) => cache.Apply(data, [], progress: true, excluded: [1]);
        var b = Record(1, 2);
        var cold = new TrackedCache(index);
        Assert.False(cold.Apply([], [], progress: true));
        Assert.True(cold.Apply(b, [], progress: true));
        Assert.Equal(new byte[] { 2 }, cold.Bitmap());
        Assert.True(cache.Apply(Record(0, 1), [], singleLink: false));
        Assert.True(Apply(Record(0, 4)));
        Assert.Equal((UInt128)1, cache.VerifiedId("a"));
        Assert.False(cache.Apply(b, [], progress: true, excluded: [1, 0]));
        Assert.False(Apply([.. b, .. Record(2, 0)]));
        Assert.False(Apply([.. b, .. b]));
        Assert.False(Apply([.. Record(2, 3), .. b]));
        Assert.False(Apply([.. b, .. Record(3, 4)]));
        Assert.False(Apply([.. b, .. Record(4, 5)]));
        Assert.Equal(1, cache.Bitmap()[0]);
        Assert.True(Apply([.. b, .. Record(2, 2)]));
        Assert.Equal(1, cache.Bitmap()[0]);
        Assert.True(cache.Apply([.. b, .. Record(2, 3)], [2u], progress: true, excluded: [1]));
        Assert.Equal(5, cache.Bitmap()[0]);
        // The late bitmap arrived while c was being checked. Its positive
        // cannot collide with b, and its negative must still revoke c.
        Assert.True(cache.Apply([.. b, .. Record(2, 2)], [], progress: true, excluded: [5]));
        Assert.Equal(7, cache.Bitmap()[0]);
        Assert.True(cache.Apply(Record(2, 0), [], excluded: [5]));
        Assert.Equal(3, cache.Bitmap()[0]);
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
    public void RepeatedReadsAndCheckpointsAreIndependentAndOnlyNetGainsWakePeers() =>
        WithReaders((repo, owner, data, first, peer) =>
        {
            Assert.False(repo.TryCheckpoint(2, first.Token, data));
            Assert.False(repo.TryCheckpoint(1, Guid.NewGuid(), data));
            Assert.False(repo.TryCheckpoint(1, first.Token, []));
            Assert.False(repo.TryCheckpoint(1, first.Token, data[..19]));
            Assert.Equal(1, repo.RefreshTracked(1, first.Token)![0]);
            Assert.True(repo.TryCheckpoint(1, first.Token, data));
            Assert.False(repo.TryCheckpoint(1, first.Token, data));
            var refreshed = repo.RefreshTracked(2, peer.Token)!;
            Assert.Equal(3, refreshed[0]);
            Assert.Equal(1, peer.Data[0]);
            Assert.False(repo.TryCheckpoint(2, peer.Token, data));
            Assert.True(repo.Publish(1, first.Token, data, []));
            Assert.Null(repo.RefreshTracked(1, first.Token));
            Assert.Equal(3, repo.RefreshTracked(2, peer.Token)![0]);
            // A final negative check must still be applied after a late hit.
            var revoke = new byte[peer.Data.Length];
            revoke[0] = 2;
            Assert.True(repo.Publish(2, peer.Token, [], revoke));
            Assert.Equal(1, repo.RebuildState.Clean);
            Assert.Equal(3, refreshed[0]);
            Assert.Null(repo.RefreshTracked(2, peer.Token));
        });

    [Fact]
    public void PathsBlockOnlyAffectedChecksAndAllThreeReadersCanRefresh() =>
        WithReaders((repo, owner, data, first, peer) =>
        {
            var third = repo.Begin(3, owner with { Handoff = Guid.NewGuid() })!;
            repo.ApplyChanges(new(false, false, [new("other", ChangeKind.Added)]));
            Assert.True(repo.TryCheckpoint(3, third.Token, data));
            Assert.Equal(3, repo.RefreshTracked(2, peer.Token)![0]);
            repo.ApplyChanges(new(false, false, [new("b", ChangeKind.Modified)]));
            Assert.False(repo.TryCheckpoint(1, first.Token, data));
            Assert.Equal(1, repo.RefreshTracked(1, first.Token)![0]);
            Assert.Equal(1, repo.RefreshTracked(2, peer.Token)![0]);
            Assert.Equal(1, repo.RefreshTracked(3, third.Token)![0]);
            Assert.False(repo.TryCheckpoint(3, third.Token, data));
            Assert.True(repo.Publish(1, first.Token, data, []));
            Assert.True(repo.Publish(2, peer.Token, data, []));
            Assert.True(repo.Publish(3, third.Token, data, []));
            Assert.Equal(1, repo.RebuildState.Clean);
        });

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CreateHardLinkW(string link, string existing, nint security);

    [Theory]
    [InlineData(false, "alias")]
    [InlineData(true, "alias")]
    [InlineData(false, "sibling")]
    [InlineData(true, "sibling")]
    [InlineData(false, "lost")]
    [InlineData(true, "lost")]
    public void AnOutsideWriteDrainedByAnotherReaderBlocksOldChecks(bool afterCheckpoint, string scenario) =>
        WithReaders((repo, owner, data, first, peer) =>
        {
            var onlyA = new byte[CacheProtocol.HintBitmapSize(owner.Version.Entries)];
            onlyA[0] = 1;
            AssertOnlyA(first);
            AssertOnlyA(peer);
            if (afterCheckpoint)
            {
                Assert.True(repo.TryCheckpoint(1, first.Token, data));
                Assert.Equal(3, repo.RefreshTracked(2, peer.Token)![0]);
            }
            string alias = owner.Root + ".alias";
            Assert.NotEqual(0, CreateHardLinkW(alias, Path.Combine(owner.Root, "b"), 0));
            try
            {
                var watch = Watch(repo)!;
                File.WriteAllText(alias, "edited");
                // NTFS can report b's data write under either parent.
                // A sibling supplies a local parent notification but never
                // names b. Only its file ID can block the stale checks.
                if (scenario == "sibling") File.WriteAllText(Path.Combine(owner.Root, "other"), "s");
                if (scenario == "lost") Lost(Worktree(watch)) = true;
                var other = repo.Begin(3, owner with { Handoff = default })!;
                var stats = RebuildTests.Stats(repo, owner);
                if (scenario == "lost" || scenario == "alias" && watch.VolumeFormat == "NTFS" &&
                    stats.LastGap == GapReason.UnmatchedNotifications.Text())
                {
                    // A gap may ask Git to recheck b only if a checkpoint
                    // had previously certified it. No bit grants a hit.
                    Assert.Equal(1, stats.Overflows);
                    Assert.Equal("begin", stats.LastGapPhase);
                    Assert.Equal(scenario == "lost" ? "watcher overflow" :
                        "USN directory without matching notifications", stats.LastGap);
                    Assert.False(stats.Watching);
                    Assert.True(stats.Rebuilding);
                    Assert.Equal(CacheHeader.Rebuilding, other.Code);
                    Assert.False(other.Hit);
                    Assert.Equal(default, other.Token);
                    Assert.Empty(other.Dirty);
                    byte[] recheck = afterCheckpoint ? new byte[onlyA.Length] : [];
                    if (afterCheckpoint) recheck[0] = 2;
                    Assert.Equal(recheck, other.Data);
                    Assert.False(repo.TryCheckpoint(1, first.Token, data));
                    Assert.Null(repo.RefreshTracked(2, peer.Token));
                    Assert.False(repo.Publish(1, first.Token, data, []));
                    Assert.False(repo.Publish(2, peer.Token, data, []));
                    Assert.Equal(0, repo.RebuildState.Clean);
                    Assert.Null(repo.WriterHints(owner.IndexPath, 3));
                    return;
                }
                Assert.Null(stats.LastGap);
                Assert.Equal(0, stats.Overflows);
                AssertOnlyA(other);
                Assert.False(repo.TryCheckpoint(1, first.Token, data));
                Assert.Equal(onlyA, repo.RefreshTracked(2, peer.Token));
                Assert.True(repo.Publish(1, first.Token, data, []));
                Assert.True(repo.Publish(2, peer.Token, data, []));
                Assert.Equal(1, repo.RebuildState.Clean);
                AssertOnlyA(repo.Begin(4, owner with { Handoff = default }));
            }
            finally { File.Delete(alias); }

            void AssertOnlyA(CacheReply? reply)
            {
                Assert.NotNull(reply);
                Assert.Equal(0, reply.Code);
                Assert.True(reply.Hit);
                Assert.NotEqual(default, reply.Token);
                Assert.Equal(onlyA, reply.Data);
            }
        });

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "watch")]
    private static extern ref Observation? Watch(Repository repo);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "journal")]
    private static extern ref JournalFence? Journal(Observation watch);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "lastRead")]
    private static extern ref DrainResult LastRead(JournalFence journal);

    [Fact]
    public void ADeferredProbeCannotPublishOrLendUntilTheNextCompleteDrain() =>
        WithReaders((repo, owner, data, first, peer) =>
        {
            LastRead(Journal(Watch(repo)!)!) = DrainResult.Deferred;
            Assert.Null(repo.RefreshTracked(1, first.Token));
            Assert.False(repo.TryCheckpoint(1, first.Token, data));
            Assert.Null(repo.RefreshTracked(2, peer.Token));
            Assert.NotNull(repo.Begin(3, owner with { Handoff = default }));
            Assert.Equal(1, repo.RefreshTracked(1, first.Token)![0]);
            Assert.True(repo.TryCheckpoint(2, peer.Token, data));
            Assert.Equal(3, repo.RefreshTracked(1, first.Token)![0]);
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
    public void ObsoleteTicketsCannotProbeAndOnlyAReplacementCanRecoverAtPublication(string reason) =>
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
            Assert.Null(repo.RefreshTracked(2, peer.Token));
            Assert.Equal(reason == "index", repo.Publish(1, first.Token, data, []));
            if (reason == "index") Assert.Equal(2, repo.RebuildState.Clean);
        });
}
