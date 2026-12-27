using System.Runtime.InteropServices;
using static FastGit.RebuildProgressTests;
using static FastGit.RepositoryFixture;

namespace FastGit;

[Collection("Volume journal")]
public sealed class RebuildMergeTests
{
    [Fact]
    public void AReaderCanSupplyTheFirstMatchWhileTheTriggerIsStillCheckingFiles() =>
        WithIndex((_, view) =>
        {
            using var journal = JournalFence.TryOpen(view.Root);
            if (journal == null) return;
            int pid = Environment.ProcessId;
            string name = Guid.NewGuid().ToString("N");
            var events = new List<ActivityEntry>();
            var owner = Offer(view, out var records);
            var peer = owner with { Handoff = Guid.NewGuid() };
            using var job = new Service.Rebuild(name, log: events.Add);
            using var repo = new Repository(view.Root, rebuild: job);
            Assert.Same(CacheReply.Rebuilding, repo.Begin(pid, owner));
            using var trigger = TrackedHandoff.Open(owner, job.Job)!;
            using var reader = TrackedHandoff.PrepareSupplement(name, peer, job.Job.Id, pid)!;
            Assert.Null(repo.BorrowProgress(pid, peer));
            Assert.False(reader.Stage(records));
            job.WatchTrigger(repo, FileIdentity.At(view.Root)!.Value);

            Assert.False(job.Readable);
            Assert.Null(repo.BorrowProgress(pid, owner));
            var initial = repo.BorrowProgress(pid, peer)!;
            Assert.Equal(default, initial.Token);
            Assert.Equal(new byte[] { 0 }, initial.Data);
            Assert.True(reader.Stage(records.AsSpan(20)));
            Assert.True(job.SupplementSignal!.WaitOne(0));
            Assert.False(job.HandoffSignal!.WaitOne(0));
            job.Advance(repo);
            Assert.True(job.Readable);
            Assert.Null(job.SupplementSignal);
            Assert.Null(repo.RefreshTracked(pid, peer.Handoff));
            Assert.False(repo.TryCheckpoint(pid, peer.Handoff, records[..20]));
            Assert.Equal(new byte[] { 2 }, repo.RefreshTracked(pid, owner.Handoff));

            // The trigger only checked a. Importing its final frame must retain b.
            Assert.True(trigger.Stage(records.AsSpan(0, 20)));
            job.Advance(repo);
            Assert.Null(job.HandoffSignal);
            Assert.Null(repo.RefreshTracked(pid, owner.Handoff));
            Assert.Equal(new byte[] { 3 }, repo.BorrowProgress(pid, owner with { Handoff = default })!.Data);
            Assert.Null(job.Pid);
            Assert.False(job.Published);
            job.Cancel();
            Assert.Equal(1, events[^1].ForegroundVerified);
            Assert.Equal(1, events[^1].HandoffEntries);
            Assert.NotNull(events[^1].FirstVerifiedMs);
        }, twoEntries: true);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RetryingANonceKeepsItsOriginalWindowAndOnlyAGapRevokesAcceptedMatches(bool gap) =>
        WithIndex((_, view) =>
        {
            using var journal = JournalFence.TryOpen(view.Root);
            if (journal == null) return;
            int pid = Environment.ProcessId;
            string name = Guid.NewGuid().ToString("N");
            var owner = Offer(view, out var records);
            var early = owner with { Handoff = Guid.NewGuid() };
            var late = owner with { Handoff = Guid.NewGuid() };
            using var job = new Service.Rebuild(name);
            using var repo = new Repository(view.Root, rebuild: job);
            Assert.Same(CacheReply.Rebuilding, repo.Begin(pid, owner));
            using var trigger = TrackedHandoff.Open(owner, job.Job)!;
            job.WatchTrigger(repo, FileIdentity.At(view.Root)!.Value);
            Assert.NotNull(repo.BorrowProgress(pid, early));
            repo.ApplyChanges(new(false, false, [new("b", ChangeKind.Modified)]));
            Assert.NotNull(repo.BorrowProgress(pid, early));
            Assert.NotNull(repo.BorrowProgress(pid, late));
            using var reader = TrackedHandoff.PrepareSupplement(name, early, job.Job.Id, pid)!;
            Assert.True(reader.Observing);

            // All three readers share a PID. Only the last nonce started after b changed.
            byte[] a = records[..20], b = records[20..];
            Assert.False(repo.TryCheckpoint(pid + 1, late.Handoff, b));
            Assert.Null(repo.RefreshTracked(pid + 1, late.Handoff));
            Assert.False(repo.TryCheckpoint(pid, owner.Handoff, b));
            Assert.False(repo.TryCheckpoint(pid, early.Handoff, b));
            Assert.Equal(0, repo.RebuildState.Clean);
            Assert.True(repo.TryCheckpoint(pid, owner.Handoff, a));
            Assert.Equal(new byte[] { 1 }, repo.RefreshTracked(pid, late.Handoff));
            Assert.True(repo.TryCheckpoint(pid, late.Handoff, b));
            var first = repo.RefreshTracked(pid, early.Handoff);

            // A revocation alone must wake a reader that has already borrowed a.
            int progress = Marshal.ReadInt32(reader.Gate, 4);
            repo.ApplyChanges(new(false, false, [new("a", ChangeKind.Modified)]));
            Assert.True(Marshal.ReadInt32(reader.Gate, 4) > progress);
            Assert.Equal(new byte[] { 2 }, repo.RefreshTracked(pid, early.Handoff));
            Assert.Equal(new byte[] { 3 }, first);
            Assert.True(trigger.Stage(records));
            job.Advance(repo);
            Assert.Equal(new byte[] { 2 }, repo.RefreshTracked(pid, late.Handoff));
            if (gap)
            {
                repo.RevokeObservation();
                Assert.False(reader.Observing);
                Assert.Null(repo.RefreshTracked(pid, late.Handoff));
            }
            else Assert.True(reader.Observing);
            job.Cancel();
            Assert.False(reader.Stage(a));
            Assert.False(repo.TryCheckpoint(pid, late.Handoff, a));
            Assert.Null(repo.RefreshTracked(pid, early.Handoff));
            Assert.Equal(gap ? 0 : 1, repo.RebuildState.Clean);
        }, twoEntries: true);
}
