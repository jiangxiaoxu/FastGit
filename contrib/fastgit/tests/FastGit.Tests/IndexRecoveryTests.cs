using static System.Buffers.Binary.BinaryPrimitives;
using static FastGit.IndexFixture;
using static FastGit.RepositoryFixture;

namespace FastGit;

internal static class RepositoryFixture
{
    internal static IndexVersion Metadata(string path)
    {
        using var file = File.OpenRead(path);
        return FileIdentity.IndexVersionOf(file, 20);
    }

    // Use only in the non-parallel Volume journal collection.
    internal static void WithIndex(Action<Repository, CacheRequest> run,
        bool twoEntries = false, Action<ActivityEntry>? log = null)
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory("fastgit-index-");
        try
        {
            string git = root.CreateSubdirectory(".git").FullName;
            string path = Path.Combine(git, "index");
            byte[][] entries = twoEntries ? [Entry("a"), Entry("b")]
                : [Entry("a")];
            byte[] bytes = Create(2, entries, skipHash: true);
            File.WriteAllBytes(path, bytes);
            var version = Metadata(path).WithData(GitIndex.Parse(bytes));
            using var repo = new Repository(root.FullName, log);
            run(repo, new(root.FullName, git, git, path, version,
                CacheKind.Directory, new byte[CacheProtocol.KeySize]));
        }
        finally
        {
            root.Delete(true);
        }
    }
}

[Collection("Volume journal")]
public sealed class IndexRecoveryTests
{
    private static CacheRequest Seed(CacheRequest view) =>
        view with { Kind = CacheKind.Seed, Key = [] };

    private static CacheRequest Lookup(CacheRequest view) =>
        view with
        {
            Kind = CacheKind.Lookup, Key = [0, (byte)'a'],
            Version = view.Version.Metadata
        };

    [Theory]
    [InlineData("Seed")]
    [InlineData("Publish")]
    [InlineData("Lookup")]
    public void ReadLockRetiresAllTicketsButKeepsTheView(string operation) =>
        WithIndex((repo, view) =>
        {
            var first = repo.Begin(1, view)!;
            Assert.True(repo.Publish(1, first.Token, [1], []));
            var pending = repo.Begin(2, view)!;
            var other = repo.Begin(3, view)!;
            using (File.Open(view.IndexPath, FileMode.Open,
                FileAccess.Read, FileShare.None))
            {
                if (operation == "Publish")
                    Assert.False(repo.Publish(3, other.Token, [2], []));
                else
                    Assert.Null(repo.Begin(4, operation == "Seed"
                        ? Seed(view) : Lookup(view)));
            }

            // The handle is available again, but no full reader
            // has confirmed the bytes yet.
            repo.ApplyChanges(new(false, false, false,
                [new("other", ChangeKind.Added)], null, null));
            Assert.Null(repo.Begin(4, Lookup(view)));
            Assert.Equal("/\0", repo.WriterHints(view.IndexPath)?.Utf8);
            Assert.True(repo.Begin(4, Seed(view))!.Hit);
            Assert.False(repo.Publish(2, pending.Token, [3], []));
            var recovered = repo.Begin(4, view)!;
            Assert.Equal(new byte[] { 1 }, recovered.Data);
            Assert.Equal("other\0"u8.ToArray(), recovered.Dirty);
            Assert.NotNull(repo.Begin(4, Lookup(view)));
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingOrUnsupportedIndexKeepsTheView(bool missing)
    {
        var events = new List<ActivityEntry>();
        WithIndex((repo, view) =>
        {
            var first = repo.Begin(1, view)!;
            Assert.True(repo.Publish(1, first.Token, [1], []));
            string path = view.IndexPath;
            File.Move(path, path + ".old");
            var attempt = Seed(view);
            if (!missing)
            {
                File.WriteAllBytes(path, Create(5, [Entry("a")]));
                attempt = attempt with
                {
                    Version = Metadata(path) with { Entries = 1 }
                };
            }
            for (int i = 0; i < 2; i++)
                Assert.Null(repo.Begin(2, attempt));
            File.Move(path + ".old", path, true);
            var restored = Metadata(path).WithData(GitIndex.Read(path));
            Assert.True(repo.Begin(2, view with { Version = restored })!.Hit);
            var bypass = Assert.Single(events,
                e => e.Kind == "bypass" && e.Command == "index");
            Assert.Equal("index unavailable", bypass.Reason);
        }, log: events.Add);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SameIndexKeepsPendingChanges(bool anotherReader)
    {
        var events = new List<ActivityEntry>();
        WithIndex((repo, view) =>
        {
            var pending = repo.Begin(1, view)!;
            repo.ApplyChanges(new(false, true, false,
                [new("other", ChangeKind.Added)], null, null));
            Assert.Null(repo.Begin(2, Lookup(view)));
            if (anotherReader)
                Assert.True(repo.Begin(2, Seed(view))!.Hit);
            Assert.True(repo.Publish(1, pending.Token, [1], []));
            var hit = repo.Begin(2, view)!;
            Assert.Equal("other\0"u8.ToArray(), hit.Dirty);
            Assert.Single(events,
                e => e.Kind == "cache" && e.Reason == "cold fill");

            // Reconfirming the index cannot restore revoked rules.
            repo.ApplyChanges(new(false, true, true, [], null, null));
            Assert.True(repo.Begin(3, Seed(view))!.Hit);
            for (int i = 0; i < 2; i++)
                Assert.False(repo.Publish(2, hit.Token, [2], []));
            Assert.False(repo.Begin(3, view)!.Hit);
            var rules = Assert.Single(events, e => e.Kind == "invalidate");
            Assert.Equal(("watch", "configuration or rule changed"),
                (rules.Command, rules.Reason));
            Assert.Equal(1, rules.DroppedViews);
            var stale = Assert.Single(events, e => e.Kind == "reject");
            Assert.Equal(("publish", "stale fill"),
                (stale.Command, stale.Reason));
            Assert.Equal(2, stale.ClientPid);
        }, log: events.Add);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NewIndexRejectsTheOldTicket(bool anotherReader)
    {
        var events = new List<ActivityEntry>();
        WithIndex((repo, view) =>
        {
            var pending = repo.Begin(1, view)!;
            string path = view.IndexPath;
            byte[] bytes = Create(2, [Entry("b")], skipHash: true);
            File.WriteAllBytes(path + ".lock", bytes);
            File.Move(path + ".lock", path, true);
            var version = Metadata(path).WithData(GitIndex.Parse(bytes));
            var next = view with { Version = version };
            if (anotherReader)
                Assert.False(repo.Begin(2, Seed(next))!.Hit);
            Assert.False(repo.Publish(1, pending.Token, [1], []));
            var current = repo.Begin(2, next)!;
            Assert.False(current.Hit);

            // A delayed request for the old file cannot cancel a walk
            // already bound to the new one.
            Assert.Null(repo.Begin(1, view));
            Assert.True(repo.Publish(2, current.Token, [2], []));
            var update = Assert.Single(events, e => e.Kind == "invalidate");
            Assert.Equal(("index", "index update"),
                (update.Command, update.Reason));
            Assert.Equal(2, update.ChangedPaths);
            Assert.Equal(2L, update.Generation);

            events.Clear();
            var batch = new Changes(false, false, false,
                [new("one", ChangeKind.Added), new("two", ChangeKind.Removed)],
                null, null);
            repo.ApplyChanges(batch);
            var dirty = Assert.Single(events);
            Assert.Equal(("invalidate", "watch", "worktree change"),
                (dirty.Kind, dirty.Command, dirty.Reason));
            Assert.Equal(update.Generation, dirty.Generation);
            Assert.Equal(2, dirty.ChangedPaths);
            Assert.Equal(1, dirty.DirtyViews);
            events.Clear();
            repo.ApplyChanges(batch);
            Assert.Empty(events);
            repo.Execute(new(view.Root, ["cache", "invalidate"]));
            var reset = Assert.Single(events);
            Assert.Equal(("invalidate", "watch", "cache cleared"),
                (reset.Kind, reset.Command, reset.Reason));
            Assert.Equal(1, reset.DroppedViews);
        }, log: events.Add);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LateReaderCannotRetireCurrentTickets(bool digest) =>
        WithIndex((repo, view) =>
        {
            var pending = repo.Begin(1, view)!;
            var v = view.Version;
            var wrong = digest ? v with { DigestLow = v.DigestLow ^ 1 }
                : v with { Length = v.Length + 1 };
            Assert.Null(repo.Begin(2, Seed(view) with { Version = wrong }));
            Assert.NotNull(repo.Begin(2, Lookup(view)));
            Assert.True(repo.Publish(1, pending.Token, [1], []));
        });

    [Fact]
    public void RuleAndPathChangesStillRevokeTheirOwnEvidence() =>
        WithIndex((repo, view) =>
        {
            using var journal = JournalFence.TryOpen(view.Root);
            if (journal == null) return;
            byte[] records = new byte[40];
            Add(0, "a");
            Add(1, "b");
            var tracked = view with { Kind = CacheKind.Tracked };
            var first = repo.Begin(1, tracked)!;
            Assert.True(repo.Publish(1, first.Token, records[..20], []));
            var pending = repo.Begin(2, tracked)!;
            Assert.Equal(new byte[] { 1 }, pending.Data);
            var directory = repo.Begin(3, view)!;

            repo.ApplyChanges(new(false, true, false, [], null, null));
            Assert.Equal("/\0", repo.WriterHints(view.IndexPath)?.Utf8);
            repo.ApplyChanges(new(false, true, true,
                [new("a", ChangeKind.Modified)], null, null));
            Assert.True(repo.Publish(2, pending.Token, records, []));
            Assert.False(repo.Publish(3, directory.Token, [1], []));
            Assert.Equal(new byte[] { 2 }, repo.Begin(4, tracked)!.Data);
            Assert.Null(repo.WriterHints(view.IndexPath + ".other"));
            Assert.Equal("a\0", repo.WriterHints(view.IndexPath)?.Utf8);

            void Add(int position, string name)
            {
                string path = Path.Combine(view.Root, name);
                File.WriteAllText(path, name);
                var record = records.AsSpan(position * 20);
                WriteInt32LittleEndian(record, position);
                WriteUInt128LittleEndian(record[4..],
                    FileIdentity.At(path)!.Value.Id);
            }
        }, twoEntries: true);
}
