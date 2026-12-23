using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace FastGit;

[Collection("Volume journal")]
public sealed class DirectoryCacheTests
{
    private static (CacheRequest Writable, CacheRequest Pair) Requests(
        CacheRequest primary)
    {
        byte[] key = [.. primary.Key];
        key[^1] ^= 1;
        return (primary with { Key = key },
            primary with { Key = [.. primary.Key, .. key] });
    }

    private static void WithPreload(
        Action<Repository, CacheRequest, CacheRequest, byte[]> run, Action<ActivityEntry>? log = null) =>
        RepositoryFixture.WithIndex((repo, view) =>
        {
            using var journal = JournalFence.TryOpen(view.Root);
            if (journal == null) return;
            string path = Path.Combine(view.Root, "a");
            File.WriteAllText(path, "a");
            byte[] record = new byte[20];
            WriteUInt128LittleEndian(record.AsSpan(4),
                FileIdentity.At(path)!.Value.Id);
            byte[] key = [.. view.Key];
            key[8] = 1;
            run(repo, view, view with { Kind = CacheKind.Tracked, Key = key },
                record);
        }, log: log);

    private static CacheRequest After(CacheRequest view, CacheReply fill) =>
        view with { Key = [.. view.Key, .. fill.Token.ToByteArray()] };

    private static CacheRequest Broad(CacheRequest view, byte query)
    {
        byte[] key = [.. view.Key];
        key[0] |= 0x80;
        key[1] = query;
        return view with { Key = key };
    }

    // The native tests cover the page contents. Exercise the common
    // envelope with one opaque page identifiable by its last byte.
    private static byte[] Frame(byte[] exact, byte marker)
    {
        byte[] result = [.. "RAW1"u8, .. new byte[8], .. exact, 1, 0, 0, 0, marker];
        WriteInt32LittleEndian(result.AsSpan(4), exact.Length);
        WriteInt32LittleEndian(result.AsSpan(8), 5);
        return result;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OverlappingColdPreloadsKeepIndependentSingleUseHandoffs(bool reverse)
    {
        var events = new List<ActivityEntry>();
        WithPreload((repo, view, tracked, record) =>
        {
            var a = repo.Begin(1, tracked)!;
            var b = repo.Begin(2, tracked)!;
            if (reverse) Assert.True(repo.Publish(2, b.Token, record, []));
            Assert.True(repo.Publish(1, a.Token, record, []));
            if (!reverse) Assert.True(repo.Publish(2, b.Token, record, []));
            Assert.Equal(0, Assert.Single(events, e => e.Kind == "cache" && e.ClientPid == 1).ColdInFlight);
            Assert.Equal(1, Assert.Single(events, e => e.Kind == "cache" && e.ClientPid == 2).ColdInFlight);
            Assert.Null(repo.Begin(2, After(view, a)));
            Assert.Equal("client", Assert.Single(events, e => e.Kind == "bypass").PreloadDetail);
            Assert.NotNull(repo.Begin(1, After(view, a)));
            Assert.NotNull(repo.Begin(2, After(view, b)));
            Assert.Null(repo.Begin(1, After(view, a)));
            Assert.Null(repo.Begin(2, After(view, b)));
        }, events.Add);
    }

    [Theory]
    [InlineData(false, "worktree")]
    [InlineData(true, "rules")]
    public void OneChangeRevokesPublishedAndInFlightHandoffs(bool rules, string reason)
    {
        var events = new List<ActivityEntry>();
        WithPreload((repo, view, tracked, record) =>
        {
            var a = repo.Begin(1, tracked)!;
            var b = repo.Begin(2, tracked)!;
            Assert.True(repo.Publish(1, a.Token, record, []));
            repo.ApplyChanges(new(false, rules, [new("scope", ChangeKind.Removed)]));
            Assert.True(repo.Publish(2, b.Token, record, []));
            Assert.Null(repo.Begin(2, After(view, b)));
            Assert.Null(repo.Begin(1, After(view, a)));
            Assert.Equal(reason, Assert.Single(events, e => e.Kind == "bypass").PreloadDetail);
        }, events.Add);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ColdPreloadTransfersOnceWithoutChangingViewKeys(bool pair) =>
        WithPreload((repo, view, tracked, record) =>
        {
            var (writable, both) = Requests(view);
            var seed = repo.Begin(1, writable)!;
            Assert.True(repo.Publish(1, seed.Token, [7], []));
            var cold = repo.Begin(1, tracked)!;
            Assert.False(cold.Hit);
            Assert.True(repo.Publish(1, cold.Token, record, []));

            var request = After(pair ? both : view, cold);
            var walk = repo.Begin(1, request)!;
            Assert.Equal(pair, walk.Hit);
            if (pair)
            {
                Assert.Equal(Guid.Empty, walk.Token);
                Assert.Equal(new byte[] { 7 }, walk.Data);
            }
            else
            {
                Assert.True(repo.Publish(1, walk.Token, [3], []));
                Assert.Equal(new byte[] { 3 }, repo.Begin(1, view)!.Data);
            }
            Assert.Null(repo.Begin(1, request));
        });

    [Fact]
    public void RejectedPartialAndWarmFillsCannotTransfer()
    {
        var events = new List<ActivityEntry>();
        WithPreload((repo, view, tracked, record) =>
        {
            var failed = repo.Begin(1, tracked)!;
            Assert.Null(repo.Begin(1, After(view, failed)));
            Assert.False(repo.Publish(1, failed.Token, [1], []));
            Assert.Null(repo.Begin(1, After(view, failed)));

            var partial = repo.Begin(1, tracked with { Key = view.Key })!;
            Assert.True(repo.Publish(1, partial.Token, record, []));
            Assert.Null(repo.Begin(1, After(view, partial)));
            var warm = repo.Begin(1, tracked)!;
            Assert.True(warm.Hit);
            Assert.True(repo.Publish(1, warm.Token, record, []));
            Assert.Null(repo.Begin(1, After(view, warm)));
            Assert.NotNull(repo.Begin(1, view));
            var failedFill = Assert.Single(events, e => e.Kind == "reject");
            Assert.Equal(("tracked", "tracked data rejected"), (failedFill.Command, failedFill.Reason));
            var bypass = Assert.Single(events, e => e.Kind == "bypass");
            Assert.Equal(("directory", "preload rejected"), (bypass.Command, bypass.Reason));

            events.Clear();
            repo.ApplyChanges(new(false, false,
                [new("a", ChangeKind.Modified), new("a", ChangeKind.Modified)]));
            var edit = Assert.Single(events);
            Assert.Equal(1, edit.InvalidatedEntries);
            Assert.Equal(2, edit.ChangedPaths);
        }, events.Add);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ChangesRevokePreloadsOnEitherSideOfPublish(
        bool rules, bool before) =>
        WithPreload((repo, view, tracked, record) =>
        {
            var changes = new Changes(false, rules,
                rules ? [] : [new("other", ChangeKind.Added)]);
            var cold = repo.Begin(1, tracked)!;
            if (before) repo.ApplyChanges(changes);
            Assert.True(repo.Publish(1, cold.Token, record, []));
            if (!before) repo.ApplyChanges(changes);
            Assert.Null(repo.Begin(1, After(view, cold)));
            Assert.NotNull(repo.Begin(1, view));
        });

    [Theory]
    [InlineData("pid")]
    [InlineData("token")]
    [InlineData("reset")]
    [InlineData("index")]
    public void TransferRequiresTheSameReaderAndGeneration(string change) =>
        WithPreload((repo, view, tracked, record) =>
        {
            var cold = repo.Begin(1, tracked)!;
            Assert.True(repo.Publish(1, cold.Token, record, []));
            if (change == "reset")
                repo.Execute(new(view.Root, ["cache", "invalidate"]));
            if (change == "index")
            {
                string path = view.IndexPath;
                File.Copy(path, path + ".lock");
                File.Move(path + ".lock", path, true);
                var metadata = RepositoryFixture.Metadata(path);
                view = view with { Version = metadata.WithData(GitIndex.Read(path)) };
            }
            var request = After(view, cold);
            if (change == "token") request.Key[^1] ^= 1;
            Assert.Null(repo.Begin(change == "pid" ? 2 : 1, request));
            Assert.NotNull(repo.Begin(1, view));
        });

    [Fact]
    public void PairedWalksPreferThePrimaryUnlessTheWritableViewIsFresher() =>
        RepositoryFixture.WithIndex((repo, primary) =>
        {
            var (writable, pair) = Requests(primary);
            byte[] own = [1];
            var cold = repo.Begin(1, pair)!;
            Assert.False(cold.Hit);
            Assert.True(repo.Publish(1, cold.Token, own, []));
            Assert.Same(own, repo.Begin(1, primary)!.Data);
            var fill = repo.Begin(1, writable)!;
            Assert.False(fill.Hit);
            Assert.True(repo.Publish(1, fill.Token, [2], []));
            var clean = repo.Begin(1, pair)!;
            Assert.True(clean.Hit);
            Assert.Same(own, clean.Data);
            Assert.NotEqual(Guid.Empty, clean.Token);
            Assert.Empty(clean.Dirty);

            // With both views dirty, Git must refresh the primary.
            repo.ApplyChanges(new(false, false,
                [new("dir/new", ChangeKind.Added),
                 new("old", ChangeKind.Removed)]));
            var exact = repo.Begin(1, pair)!;
            Assert.True(exact.Hit);
            Assert.NotEqual(Guid.Empty, exact.Token);
            Assert.Same(own, exact.Data);
            Assert.Equal(0, exact.Dirty[^1]);
            Assert.Equal(new[] { "dir/new", "old" },
                Encoding.UTF8.GetString(exact.Dirty.AsSpan(..^1))
                    .Split('\0').Order(StringComparer.Ordinal));

            // Refreshing the writable view lets Git borrow it without
            // retiring the primary's outstanding changes.
            byte[] refreshed = [3];
            var update = repo.Begin(1, writable)!;
            Assert.Equal(exact.Dirty, update.Dirty);
            Assert.True(repo.Publish(1, update.Token, refreshed, []));
            var borrowed = repo.Begin(1, pair)!;
            Assert.True(borrowed.Hit);
            Assert.Equal(Guid.Empty, borrowed.Token);
            Assert.Same(refreshed, borrowed.Data);
            Assert.Empty(borrowed.Dirty);
            var pending = repo.Begin(1, primary)!;
            Assert.Same(own, pending.Data);
            Assert.Equal(exact.Dirty, pending.Dirty);
            Assert.True(repo.Publish(1, exact.Token, [4], []));
        });

    [Fact]
    public void OnlyCleanWritableViewsCanBeBorrowedWithoutATicket() =>
        RepositoryFixture.WithIndex((repo, primary) =>
        {
            var (writable, pair) = Requests(primary);
            byte[] shared = [2];
            var fill = repo.Begin(1, writable)!;
            Assert.True(repo.Publish(1, fill.Token, shared, []));
            var borrowed = repo.Begin(1, pair)!;
            Assert.True(borrowed.Hit);
            Assert.Equal(Guid.Empty, borrowed.Token);
            Assert.Same(shared, borrowed.Data);
            Assert.Empty(borrowed.Dirty);
            Assert.False(repo.Publish(1, borrowed.Token, [1], []));
            Assert.False(repo.Begin(1, primary)!.Hit);

            // A miss must leave the writable walk's changes intact.
            repo.ApplyChanges(new(false, false,
                [new("dir/new", ChangeKind.Added)]));
            var miss = repo.Begin(1, pair)!;
            Assert.False(miss.Hit);
            Assert.True(repo.Publish(1, miss.Token, [1], []));
            var pending = repo.Begin(1, writable)!;
            Assert.Same(shared, pending.Data);
            Assert.Equal("dir/new\0", Encoding.UTF8.GetString(pending.Dirty));
        });

    [Fact]
    public void SharedListingsLeaveExactQueriesAndConcurrentChangesIndependent()
    {
        var events = new List<ActivityEntry>();
        RepositoryFixture.WithIndex((repo, view) =>
        {
            var matching = Broad(view, 1);
            var ordinary = Broad(view, 2);
            var all = Broad(view, 3);
            var first = repo.Begin(1, matching)!;
            var second = repo.Begin(2, ordinary)!;
            Assert.False(first.Hit || second.Hit);
            repo.ApplyChanges(new(false, false, [new("src/x", ChangeKind.Removed)]));
            Assert.True(repo.Publish(1, first.Token, Frame([11], 1), []));

            // A narrow walk gets no listing transfer. An eligible walk
            // needs a real ticket even when the query also names a donor.
            Assert.False(repo.Begin(4, view)!.Hit);
            var raw = repo.Begin(3, Requests(all).Pair)!;
            Assert.True(raw.Hit);
            Assert.NotEqual(Guid.Empty, raw.Token);
            Assert.Equal(Frame([], 1), raw.Data);
            Assert.Equal("src/x\0", Encoding.UTF8.GetString(raw.Dirty));
            Assert.False(repo.Publish(4, raw.Token, Frame([44], 4), []));

            repo.ApplyChanges(new(false, false, [new("lib/甲", ChangeKind.Added)]));
            Assert.True(repo.Publish(3, raw.Token, Frame([33], 3), []));
            Assert.Contains(events, e => e.ClientPid == 3 && e.Reason == "cold fill");
            // Another query started earlier. Its own walk is still useful
            // but it cannot bring back the older page set or dirty history.
            Assert.True(repo.Publish(2, second.Token, Frame([22], 2), []));
            var newer = repo.Begin(5, Broad(view, 4))!;
            Assert.Equal(Frame([], 3), newer.Data);
            Assert.Equal("lib/甲\0", Encoding.UTF8.GetString(newer.Dirty));
            var original = repo.Begin(6, matching)!;
            var late = repo.Begin(7, ordinary)!;
            Assert.Equal(new byte[] { 11 }, original.Data);
            Assert.Equal(new byte[] { 22 }, late.Data);
            Assert.Equal(original.Dirty, late.Dirty);
            Assert.Equal(new[] { "lib/甲", "src/x" },
                Encoding.UTF8.GetString(late.Dirty.AsSpan(..^1)).Split('\0').Order(StringComparer.Ordinal));
            Assert.Equal(new byte[] { 33 }, repo.Begin(8, all)!.Data);
            Assert.True(repo.Publish(5, newer.Token, [55], []));
            var remaining = repo.Begin(9, Broad(view, 5))!;
            Assert.Same(newer.Data, remaining.Data);
            Assert.Equal(newer.Dirty, remaining.Dirty);
        }, log: events.Add);
    }

    [Fact]
    public void VerifiedPreloadCanSeedPagesWithoutDownloadingAnOlderSnapshot() =>
        WithPreload((repo, view, tracked, record) =>
        {
            var seed = repo.Begin(1, Broad(view, 1))!;
            Assert.True(repo.Publish(1, seed.Token, Frame([1], 1), []));
            var cold = repo.Begin(2, tracked)!;
            Assert.True(repo.Publish(2, cold.Token, record, []));
            var next = repo.Begin(2, After(Broad(view, 2), cold))!;
            Assert.False(next.Hit);
            Assert.Empty(next.Data);
            Assert.True(repo.Publish(2, next.Token, Frame([2], 2), []));
            Assert.Equal(Frame([], 2), repo.Begin(3, Broad(view, 3))!.Data);
        });

    [Theory]
    [InlineData("rules")]
    [InlineData("reset")]
    [InlineData("root")]
    public void RetiredEvidenceCannotSeedAReplacementListing(string cause) =>
        RepositoryFixture.WithIndex((repo, view) =>
        {
            var seed = repo.Begin(1, Broad(view, 1))!;
            Assert.True(repo.Publish(1, seed.Token, Frame([1], 1), []));
            var next = repo.Begin(2, Broad(view, 2))!;
            Assert.Equal(Frame([], 1), next.Data);
            if (cause == "reset") repo.Execute(new(view.Root, ["cache", "invalidate"]));
            else if (cause == "rules") repo.ApplyChanges(new(false, true, []));
            else repo.ApplyChanges(new(false, false, [new("/", ChangeKind.Removed)]));
            Assert.False(repo.Publish(2, next.Token, Frame([2], 2), []));
            Assert.False(repo.Begin(3, Broad(view, 3))!.Hit);
            Assert.False(repo.Begin(4, Broad(view, 1))!.Hit);
        });

    [Fact]
    public void ListingReplyAndMalformedFramesCannotReplaceValidatedRecords() =>
        RepositoryFixture.WithIndex((repo, view) =>
        {
            var seed = repo.Begin(1, Broad(view, 1))!;
            Assert.True(repo.Publish(1, seed.Token, Frame([1], 1), []));
            var overflow = Frame([2], 2);
            WriteInt32LittleEndian(overflow.AsSpan(8), int.MaxValue);
            var empty = Frame([2], 2);
            WriteInt32LittleEndian(empty.AsSpan(13), 0);
            byte[][] invalid =
            [
                "RAW1"u8.ToArray(), Frame([], 2), Frame("RAW1"u8.ToArray(), 2),
                Frame([2], 2)[..^1], [.. Frame([2], 2), 0], overflow, empty
            ];
            foreach (var data in invalid)
            {
                var hit = repo.Begin(2, Broad(view, 1))!;
                Assert.Equal(new byte[] { 1 }, hit.Data);
                Assert.False(repo.Publish(2, hit.Token, data, []));
            }
            Assert.Equal(Frame([], 1), repo.Begin(3, Broad(view, 2))!.Data);
        });

    [Fact]
    public void OptionalListingsUseOneBudgetAndTheirOwnDirtyLimit()
    {
        var cache = new DirectoryCache(8);
        Assert.True(DirectoryCache.Split(Frame([2, 3], 1), out var exact, out var pages));
        Assert.True(cache.Put("source", exact, []));
        cache.PutListings([2, 0, 0, 0, 1, 2], [], 1);
        var shared = cache.GetListings(out var dirty);
        Assert.NotNull(shared);
        Assert.Empty(dirty);
        cache.PutListings(pages, [], 2);
        Assert.Same(shared, cache.GetListings(out _));
        for (int i = 0; i < 32; i++) Assert.True(cache.Put($"k{i}", [(byte)i], []));
        Assert.False(cache.Contains("source"));
        Assert.Equal(32, cache.Count);
        Assert.Equal(32 + shared.Length, cache.Bytes);
        Assert.Same(shared, cache.GetListings(out _));
        cache.Invalidate([new("甲", ChangeKind.Modified), new("乙", ChangeKind.Removed)]);
        Assert.Same(shared, cache.GetListings(out dirty));
        Assert.Equal(8, dirty.Length);
        Assert.True(cache.Put("k0", [4], []));
        cache.Invalidate([new("z", ChangeKind.Added)]);
        Assert.Null(cache.GetListings(out _));
        Assert.Equal(new byte[] { 4 }, cache.Get("k0", out dirty));
        Assert.Equal("z\0", Encoding.UTF8.GetString(dirty));
        Assert.Equal(1, cache.Bytes);
    }

    [Fact]
    public void RefreshingOneWalkNeverConsumesAnotherWalksInvalidations()
    {
        var cache = new DirectoryCache();
        Assert.True(cache.Put("all", [1], []));
        Assert.True(cache.Put("normal", [2], []));
        var path = new PathChange("甲/part", ChangeKind.Modified);
        Assert.Equal(2, cache.Invalidate([path, path]));
        Assert.Equal(0, cache.Invalidate([path]));
        Assert.Null(cache.GetClean("all"));
        Assert.Equal(new byte[] { 1 }, cache.Get("all", out var dirty));
        Assert.Equal("甲/part\0", Encoding.UTF8.GetString(dirty));
        Assert.True(cache.Put("all", [3, 4], [new("alias", ChangeKind.RenamedFrom)]));
        Assert.Equal(new byte[] { 3, 4 }, cache.Get("all", out dirty));
        Assert.Equal("alias\0", Encoding.UTF8.GetString(dirty));
        Assert.Equal(new byte[] { 2 }, cache.Get("normal", out dirty));
        Assert.Equal("甲/part\0", Encoding.UTF8.GetString(dirty));
        Assert.Equal(3, cache.Bytes);
        Assert.Equal(0, cache.Invalidate([new("", ChangeKind.Removed)]));
        Assert.Equal(0, cache.Count);
        Assert.Equal(0, cache.Bytes);
    }

    [Fact]
    public void CompactsLargeInvalidationsAndConcurrentChangesWithoutLosingLaterEvents()
    {
        const int limit = 100;
        var cache = new DirectoryCache(limit);
        var batch = Enumerable.Range(0, 100)
            .Select(i => new PathChange($"甲/目录/{i}", ChangeKind.Removed)).ToArray();
        Assert.True(cache.Put("warm", [1], []));
        cache.Invalidate(batch);
        Assert.True(cache.Put("fresh", [2], batch));

        PathChange[] later = [new("甲/new/file", ChangeKind.Added), new("甲乙/a", ChangeKind.Modified)];
        cache.Invalidate(later);
        PathChange[] changes = [.. batch, .. later];
        static bool Covers(string path, PathChange change) =>
            path == change.Path || change.Path.StartsWith(path + "/", StringComparison.Ordinal);

        foreach (string key in new[] { "warm", "fresh" })
        {
            Assert.NotNull(cache.Get(key, out var dirty));
            Assert.InRange(dirty.Length, 1, limit);
            Assert.Equal(0, dirty[^1]);
            var paths = Encoding.UTF8.GetString(dirty.AsSpan(..^1)).Split('\0');
            Assert.All(changes, change => Assert.Contains(paths, path => Covers(path, change)));
            Assert.All(paths, path => Assert.Contains(changes, change => Covers(path, change)));
        }
    }

    [Fact]
    public void RepeatedCompactionPreservesDistinctRootsUntilTheViewIsReplaced()
    {
        var cache = new DirectoryCache(12);
        Assert.True(cache.Put("all", [1], [new("a/0/0/0/a", ChangeKind.Removed)]));
        cache.Invalidate([new("aa/1/1/1/b", ChangeKind.Added)]);
        cache.Invalidate([new("A/2/2/2/c", ChangeKind.Modified), new("root", ChangeKind.Added)]);
        Assert.NotNull(cache.Get("all", out var dirty));
        Assert.Equal(12, dirty.Length);
        Assert.Equal(new[] { "A", "a", "aa", "root" },
            Encoding.UTF8.GetString(dirty.AsSpan(..^1)).Split('\0').Order(StringComparer.Ordinal));

        Assert.True(cache.Put("all", [2], [new("aa/file", ChangeKind.Modified)]));
        Assert.NotNull(cache.Get("all", out dirty));
        Assert.Equal("aa/file\0", Encoding.UTF8.GetString(dirty));
    }

    [Fact]
    public void UnmergeableRootPathsRespectTheUtf8BudgetAndOnlyRejectTheAffectedView()
    {
        var cache = new DirectoryCache(8);
        PathChange[] roots = [new("甲", ChangeKind.Added), new("乙", ChangeKind.Removed)];
        var extra = new PathChange("x", ChangeKind.Modified);
        Assert.True(cache.Put("full", [1], roots));
        var original = cache.Get("full", out var before);
        Assert.Equal(8, before.Length);
        Assert.False(cache.Put("full", [2], [.. roots, extra]));
        Assert.Same(original, cache.Get("full", out var after));
        Assert.Equal(before, after);

        Assert.True(cache.Put("other", [3], []));
        Assert.Equal(1, cache.Invalidate([extra]));
        Assert.Null(cache.Get("full", out _));
        Assert.Equal(new byte[] { 3 }, cache.Get("other", out var dirty));
        Assert.Equal("x\0", Encoding.UTF8.GetString(dirty));
    }

    [Fact]
    public void EvictsLeastRecentlyUsedAndNeverPublishesIncompleteData()
    {
        var cache = new DirectoryCache();
        for (int i = 0; i < 32; i++) Assert.True(cache.Put($"k{i}", [(byte)i], []));
        var borrowed = cache.GetClean("k0");
        Assert.True(cache.Put("new", [33], []));
        Assert.Null(cache.Get("k1", out _));
        Assert.Same(borrowed, cache.Get("k0", out var dirty));
        Assert.Empty(dirty);
        Assert.False(cache.Put("k0", [], []));
        Assert.False(cache.Put("k0", [34], [new("/", ChangeKind.Removed)]));
        Assert.Same(borrowed, cache.Get("k0", out _));
        Assert.Equal(32, cache.Bytes);
        cache.Clear();
        Assert.Equal(new byte[] { 0 }, borrowed);
        Assert.Null(cache.Get("new", out _));
        Assert.Null(cache.GetClean("new"));
    }
}
