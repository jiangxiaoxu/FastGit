using static FastGit.IndexFixture;
using static FastGit.RebuildProgressTests;
using static FastGit.RepositoryFixture;

namespace FastGit;

[Collection("Volume journal")]
public sealed class TrackedTransitionTests
{
    [Fact]
    public void AnUnreadableReplacementCannotContributeEvenIfTheOldIndexIsRestored() =>
        WithIndex((repo, view) =>
        {
            using var journal = JournalFence.TryOpen(view.Root);
            if (journal == null) return;
            var request = Offer(view, out var records) with { Handoff = default };
            var reader = repo.Begin(1, request)!;
            File.Move(view.IndexPath, view.IndexPath + ".old");
            File.WriteAllBytes(view.IndexPath, "bad"u8.ToArray());
            Assert.False(repo.Publish(1, reader.Token, records, []));
            File.Move(view.IndexPath + ".old", view.IndexPath, true);
            var restored = Metadata(view.IndexPath).WithData(GitIndex.Read(view.IndexPath));
            Assert.False(repo.Begin(2, request with { Version = restored })!.Hit);
            Assert.Equal(0, repo.RebuildState.Clean);
        }, twoEntries: true);

    [Theory]
    [InlineData("oid")]
    [InlineData("write")]
    [InlineData("revoke")]
    public void ForegroundPublishFiltersTheOriginalPositionsBeforeRemapping(string change) =>
        WithIndex((repo, view) =>
        {
            using var journal = JournalFence.TryOpen(view.Root);
            if (journal == null) return;
            var request = Offer(view, out var records) with { Handoff = default };
            if (change == "revoke")
            {
                var seed = repo.Begin(1, request)!;
                Assert.True(repo.Publish(1, seed.Token, records[..20], []));
            }
            var reader = repo.Begin(2, request)!;
            var peer = repo.Begin(3, request)!;
            var a = Entry("a");
            if (change == "oid") a[40] ^= 1;
            if (change == "write")
                repo.ApplyChanges(new(false, false, [new("a", ChangeKind.Modified)]));

            // Publish is the first reader of the replacement. Both positions
            // move, but only b has an independent, still valid stat check.
            var next = Create(2, [Entry("0"), a, Entry("b")], skipHash: true);
            File.WriteAllBytes(view.IndexPath + ".lock", next);
            File.Move(view.IndexPath + ".lock", view.IndexPath, true);
            Assert.True(change == "revoke"
                ? repo.Publish(2, reader.Token, records[20..], [1])
                : repo.Publish(2, reader.Token, records, []));
            Assert.Equal(3, repo.RebuildState.Entries);
            Assert.Equal(1, repo.RebuildState.Clean);
            Assert.False(repo.Publish(3, peer.Token, records, []));
            var current = Metadata(view.IndexPath).WithData(GitIndex.Parse(next));
            Assert.Equal(new byte[] { 4 }, repo.Begin(4, request with { Version = current })!.Data);
        }, twoEntries: true);

    [Fact]
    public void ForegroundPublishCannotRestoreABorrowedPositiveAfterReplacement() =>
        WithIndex((_, view) =>
        {
            using var journal = JournalFence.TryOpen(view.Root);
            if (journal == null) return;
            var request = NearCold(view, out var records);
            using var job = new Service.Rebuild(Guid.NewGuid().ToString("N"));
            using var repo = new Repository(view.Root, rebuild: job);
            StartPreview(repo, job, request, records);
            job.Cancel();

            var reader = repo.Begin(1, request)!;
            Assert.Equal(1, reader.Data[0]);
            var peer = repo.Begin(2, request with { Handoff = Guid.NewGuid() })!;
            Assert.True(repo.Publish(2, peer.Token, [], reader.Data));
            Assert.Equal(0, repo.RebuildState.Clean);

            // The peer withdrew a without a worktree change. Only the
            // original ticket's borrowed mask can veto its return.
            File.Copy(view.IndexPath, view.IndexPath + ".lock");
            File.Move(view.IndexPath + ".lock", view.IndexPath, true);
            Assert.True(repo.Publish(1, reader.Token, records, []));
            Assert.Equal(1, repo.RebuildState.Clean);
            var current = Metadata(view.IndexPath).WithData(GitIndex.Read(view.IndexPath));
            Assert.Equal(2, repo.Begin(3, request with { Version = current })!.Data[0]);
        });
}
