using static System.Buffers.Binary.BinaryPrimitives;
using static FastGit.IndexFixture;

namespace FastGit;

public sealed class TrackedCacheTests
{
    private static GitIndex Index(params string[] paths) =>
        GitIndex.Parse(Create(2, paths.Select(name => Entry(name)).ToArray()));

    private static byte[] Records(params (int Position, UInt128 Id)[] entries)
    {
        byte[] data = new byte[20 * entries.Length];
        for (int i = 0; i < entries.Length; i++)
        {
            WriteInt32LittleEndian(data.AsSpan(i * 20), entries[i].Position);
            WriteUInt128LittleEndian(data.AsSpan(i * 20 + 4), entries[i].Id);
        }
        return data;
    }

    private static TrackedCache Verified(GitIndex index)
    {
        var cache = new TrackedCache(index);
        var records = Enumerable.Range(0, index.Entries.Length)
            .Select(i => (i, (UInt128)(i + 1))).ToArray();
        Assert.True(cache.Apply(Records(records), []));
        return cache;
    }

    [Fact]
    public void Win32NamesCannotCertifyGitSpellingOrNarrowAWriter()
    {
        var cache = new TrackedCache(Index("a", "file-É", "资料/asset"));
        Assert.True(cache.Apply(Records((0, 1), (1, 2), (2, 3)), [], win32Names: true));
        Assert.Equal(3, cache.Count);
        var direct = cache.Bitmap();
        Assert.Equal(new[] { "file-É", "资料/asset" }, cache.UnverifiedPaths());
        Assert.Equal((UInt128)0, cache.VerifiedId("file-É"));
        cache.Transition(Index("a", "b", "file-É", "资料/asset"), ["b"]);
        Assert.Equal(new byte[] { 13 }, cache.Bitmap());
        Assert.Equal(new[] { "b", "file-É", "资料/asset" }, cache.UnverifiedPaths());
        Assert.Equal(2, cache.RequireGitSpelling());
        Assert.Equal(new byte[] { 7 }, direct);
        Assert.Equal(new byte[] { 1 }, cache.Bitmap());
        Assert.Equal(1, cache.Count);

        // A real check can now upgrade just one of the names.
        Assert.True(cache.Apply(Records((2, 2)), []));
        Assert.Equal(0, cache.RequireGitSpelling());
        Assert.Equal((UInt128)2, cache.VerifiedId("file-É"));
        Assert.Equal(new[] { "b", "资料/asset" }, cache.UnverifiedPaths());
        Assert.Equal(new byte[] { 5 }, cache.Bitmap());
    }

    [Fact]
    public void WorkerBatchesExtendTheOwnersSubsetWithoutRevivingAnEdit()
    {
        var cache = new TrackedCache(Index("a", "b", "c", "d"));
        Assert.True(cache.Apply(Records((0, 1)), []));
        Assert.False(cache.Apply(Records((0, 0)), [], progress: true));
        Assert.False(cache.Apply(Records((1, 2)), [], revoked: [1], progress: true));
        Assert.Equal(new byte[] { 1 }, cache.Bitmap());

        var first = Records((1, 2), (2, 3));
        Assert.True(cache.Apply(first, [], progress: true));
        Assert.Equal(new byte[] { 7 }, cache.Bitmap());
        cache.Invalidate(2u);
        PathChange[] edits = [new("c", ChangeKind.Modified)];
        cache.Invalidate(edits);
        Assert.True(cache.Apply(Records((3, 4)), [2u], edits, progress: true));
        Assert.Equal(new byte[] { 9 }, cache.Bitmap());
        Assert.True(cache.Apply(Records((1, 2), (2, 3), (3, 4)), [2u], edits));
        Assert.Equal(new byte[] { 9 }, cache.Bitmap());
    }

    [Fact]
    public void RejectedProgressStillBlocksAnOlderFinalReport()
    {
        var cache = new TrackedCache(Index("a", "b", "c"));
        var fills = new CacheFills();
        var token = fills.Begin(1, CacheKind.Tracked, "stat", false);
        fills.Observe([new("a", ChangeKind.RenamedFrom)]);
        fills.Observe(2u);
        Assert.NotNull(fills.TakePublication(1, token, true, cache, out var preview));
        Assert.False(cache.Apply(Records((2, 3), (1, 2)), preview.Files,
            progress: true, blocked: preview.Blocked));
        Assert.NotNull(fills.TakePublication(1, token, false, cache, out var final));
        Assert.True(cache.Apply(Records((0, 1), (1, 2), (2, 3)), final.Files,
            blocked: final.Blocked));
        Assert.Equal(new byte[] { 4 }, cache.Bitmap());
    }

    [Fact]
    public void CumulativeVetoesAgreeWithFullReplayAcrossReadersAndDirectoryChanges()
    {
        var index = Index("A/one", "A/two", "a/three", "b", "c", "d");
        var cache = new TrackedCache(index);
        var replay = new TrackedCache(index);
        var fills = new CacheFills();
        var token = fills.Begin(1, CacheKind.Tracked, "stat", true);
        var ids = new HashSet<UInt128>();
        var paths = new List<PathChange>();
        var data = Records((0, 1), (1, 2), (2, 3), (3, 4), (4, 5), (5, 6));

        Watch(new("A", ChangeKind.Modified));
        Report(data, 0x3f);
        Watch(new("A/one", ChangeKind.RenamedFrom));
        cache.Invalidate(4u);
        replay.Invalidate(4u);
        fills.Observe(4u);
        ids.Add(4u);
        Report(data, 0x36);
        // A new reader starts a batch and can certify the replacement and
        // the same ID after a write through an outside hard link.
        Supplement(Records((0, 91), (3, 4)));
        Report(data, 0x3f);
        Assert.Equal((UInt128)91, cache.VerifiedId("A/one"));
        // A different slot for ID 4 still revokes both slots.
        Report(Records((4, 4)), 0x27);
        Watch(new("A", ChangeKind.Removed));
        Report(data, 0x30);
        Watch(new(".", ChangeKind.Removed));
        Supplement(Records((5, 96)));
        Report(data, 0x20, progress: false);
        Assert.Equal((UInt128)96, cache.VerifiedId("d"));

        void Watch(PathChange change)
        {
            cache.Invalidate([change]);
            replay.Invalidate([change]);
            fills.Observe([change]);
            paths.Add(change);
        }

        void Supplement(byte[] records)
        {
            var fresh = fills.Begin(2, CacheKind.Tracked, "stat", true);
            Assert.NotNull(fills.Take(2, fresh, out var changed, out var delta));
            Assert.Empty(changed);
            Assert.Empty(delta);
            var borrowed = cache.Bitmap();
            Assert.True(cache.Apply(records, changed, delta, progress: true, excluded: borrowed));
            Assert.True(replay.Apply(records, [], progress: true, excluded: borrowed));
        }

        void Report(byte[] records, byte expected, bool progress = true)
        {
            Assert.NotNull(fills.TakePublication(1, token, progress, cache, out var changes));
            Assert.True(cache.Apply(records, changes.Files, changes.Paths, progress: progress,
                blocked: changes.Blocked));
            Assert.True(replay.Apply(records, ids, paths, progress: progress));
            Assert.Equal(replay.Bitmap(), cache.Bitmap());
            Assert.Equal(new[] { expected }, cache.Bitmap());
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void AnOlderWorkerPreservesAFreshProofOnlyAtTheSamePosition(int fresh)
    {
        var cache = new TrackedCache(Index("a", "b"));
        var same = Records((fresh, 7));
        Assert.True(cache.Apply(same, []));
        // A write through an outside link has no matching worktree path.
        // The newer reader began after the ID was invalidated.
        cache.Invalidate(7u);
        Assert.True(cache.Apply(same, [], progress: true, excluded: [0]));
        Assert.True(cache.Apply(same, [7u], progress: true));
        Assert.True(cache.Apply(same, [7u]));
        Assert.Equal(new byte[] { (byte)(1 << fresh) }, cache.Bitmap());
        Assert.True(cache.Apply(Records((0, 7), (1, 7)), [7u]));
        Assert.Equal(0, cache.Count);
        Assert.True(cache.Apply(same, [], progress: true, excluded: [0]));
        cache.Invalidate(7u);
        Assert.Equal(0, cache.Count);
    }

    [Fact]
    public void RebuildOverlapKeepsTheStrongestLiveSpellingProof()
    {
        var cache = new TrackedCache(Index("É", "图"));
        var data = Records((0, 1), (1, 2));
        Assert.True(cache.Apply(data, [], win32Names: true, progress: true));
        // An older spelling check for ID 1 cannot upgrade the current raw
        // proof. The check for ID 2 is current, even if a raw frame follows.
        Assert.True(cache.Apply(data, [1u]));
        Assert.True(cache.Apply(data, [], win32Names: true));
        Assert.Equal(1, cache.RequireGitSpelling());
        Assert.Equal(new byte[] { 2 }, cache.Bitmap());
        // Even an excluded position must be well formed. A valid overlap
        // is ignored without dropping the independent spelling proof.
        Assert.False(cache.Apply(Records((0, 1), (1, 0)), [], progress: true, excluded: [2]));
        Assert.Equal(new byte[] { 2 }, cache.Bitmap());
        Assert.True(cache.Apply(Records((0, 1), (1, 1)), [], progress: true, excluded: [2]));
        Assert.Equal(new byte[] { 3 }, cache.Bitmap());
        Assert.Equal((UInt128)2, cache.VerifiedId("图"));
    }

    [Fact]
    public void AShortLeafNeedsSpellingEvidenceEvenWhenTheNameUsesOnlyAscii()
    {
        var cache = new TrackedCache(Index("A/FILE~1.TXT", "A/LONGDI~1/file", "A/keep", "SHORT~12", "long~tmp"));
        Assert.True(cache.Apply(Records((0, 1), (1, 2), (2, 3), (3, 4), (4, 5)), [], win32Names: true));
        Assert.Equal(new byte[] { 29 }, cache.Bitmap());
        Assert.Equal(new[] { "A/FILE~1.TXT", "A/LONGDI~1/file", "SHORT~12" }, cache.UnverifiedPaths());
        Assert.Equal(2, cache.RequireGitSpelling());
        Assert.Equal(new byte[] { 20 }, cache.Bitmap());
        Assert.True(cache.Apply(Records((0, 1), (3, 4)), []));
        Assert.Equal(0, cache.RequireGitSpelling());
        Assert.Equal(new byte[] { 29 }, cache.Bitmap());
    }

    [Fact]
    public void DenseRevocationAndRechecksKeepTheRightSpellingProofs()
    {
        var cache = new TrackedCache(Index("a", "b", "c", "d", "É", "一", "二", "四"));
        Assert.True(cache.Apply(Records((0, 1), (1, 2), (2, 3), (3, 4),
            (4, 5), (5, 6), (6, 7), (7, 8)), [], win32Names: true));
        Assert.True(cache.Apply([], [], revoked: [0x3e]));
        Assert.True(cache.Apply(Records((4, 5), (5, 6), (6, 7)), []));
        Assert.Equal(1, cache.RequireGitSpelling());
        Assert.Equal(new byte[] { 0x71 }, cache.Bitmap());
        Assert.Equal(4, cache.Count);
        Assert.Equal(new[] { "b", "c", "d", "四" }, cache.UnverifiedPaths());
    }

    [Fact]
    public void ReplacesAndRevokesOnlyTheReportedPositions()
    {
        var cache = new TrackedCache(Index("a", "b", "c", "d", "e", "f", "g", "h", "i", "j"));
        UInt128 high = (UInt128)1 << 100;
        Assert.True(cache.Apply(Records((0, 1u), (2, 2u), (7, 3u), (8, high + 1), (9, high)), []));
        var snapshot = cache.Bitmap();
        Assert.Equal(new byte[] { 0x85, 3 }, snapshot);
        Assert.Equal(5, cache.Count);
        Assert.Equal(new[] { "b", "d", "e", "f", "g" }, cache.UnverifiedPaths());

        Assert.True(cache.Apply(Records((2, 0u), (7, high + 3)), []));
        Assert.Equal(-1, cache.Invalidate((UInt128)3));
        Assert.Equal(8, cache.Invalidate(high + 1));
        Assert.Equal(-1, cache.Invalidate(high + 1));
        Assert.Equal(new byte[] { 0x81, 2 }, cache.Bitmap());
        Assert.Equal(new byte[] { 0x85, 3 }, snapshot);
        Assert.Equal(7, cache.Invalidate(high + 3));
        Assert.Equal(new byte[] { 1, 2 }, cache.Bitmap());
        Assert.Equal(2, cache.Count);
    }

    [Fact]
    public void DenseRevocationsClearOnlyTheSelectedPositionsAndIds()
    {
        var cache = Verified(Index("a", "b", "c", "d", "e", "f", "g", "h", "i", "j"));
        Assert.True(cache.Apply([], [], revoked: [0x81, 1]));
        Assert.Equal(new byte[] { 0x7e, 2 }, cache.Bitmap());
        Assert.Equal(7, cache.Count);
        Assert.Equal(new[] { "a", "h", "i" }, cache.UnverifiedPaths());
        Assert.Equal((UInt128)10, cache.VerifiedId("j"));
        cache.Invalidate((UInt128)2);
        Assert.Equal(new byte[] { 0x7c, 2 }, cache.Bitmap());
    }

    [Fact]
    public void DenseRevocationsAllowIdMovesButCannotRestoreConcurrentWrites()
    {
        var cache = Verified(Index("a", "b", "c", "d", "e", "f", "g", "h"));
        PathChange[] changes = [new("b", ChangeKind.Modified)];
        cache.Invalidate(changes);
        cache.Invalidate((UInt128)3);

        Assert.True(cache.Apply(Records((0, 8u), (1, 2u), (2, 3u)),
            [3u], changes, revoked: [0x80]));
        Assert.Equal(new byte[] { 0x79 }, cache.Bitmap());
        Assert.Equal((UInt128)8, cache.VerifiedId("a"));
        cache.Invalidate((UInt128)8);
        Assert.Equal(new byte[] { 0x78 }, cache.Bitmap());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RevokingHalfOrMorePreservesSurvivingAndMovedIds(bool alreadyDirty)
    {
        var cache = Verified(Index("a", "b", "c", "d", "e", "f", "g", "h", "i", "j"));
        // The same mask withdraws five or six live proofs. Move a's ID to e.
        if (alreadyDirty) cache.Invalidate((UInt128)3);
        Assert.True(cache.Apply(Records((4, 1u)), [], revoked: [0x6d, 1]));
        cache.Invalidate((UInt128)5);
        Assert.Equal(4, cache.Count);
        Assert.Equal(new byte[] { 0x92, 2 }, cache.Bitmap());
        Assert.Equal(new[] { "a", "c", "d", "f", "g", "i" }, cache.UnverifiedPaths());
        Assert.Equal((UInt128)1, cache.VerifiedId("e"));
        Assert.Equal((UInt128)10, cache.VerifiedId("j"));
        cache.Invalidate((UInt128)1);
        cache.Invalidate((UInt128)10);
        Assert.Equal(new byte[] { 0x82, 0 }, cache.Bitmap());
    }

    [Fact]
    public void RevokingEveryPositionClearsAllIdsIncludingThePartialByte()
    {
        var index = Index("a", "b", "c", "d", "e", "f", "g", "h", "i");
        var cache = Verified(index);
        Assert.True(cache.Apply([], [], revoked: [0xff, 1]));
        Assert.Equal(0, cache.Count);
        Assert.Equal(new byte[] { 0, 0 }, cache.Bitmap());
        Assert.Equal(index.Entries.Select(entry => entry.Path), cache.UnverifiedPaths());
        Assert.True(cache.Apply(Records((0, 9u)), []));
        Assert.Equal((UInt128)9, cache.VerifiedId("a"));
    }

    [Fact]
    public void MalformedDenseRevocationsLeaveEveryBitAndIdIntact()
    {
        var index = Index("a", "b", "c", "d", "e", "f", "g", "h", "i");
        var cache = Verified(index);
        Reject([], [1]);
        Reject([], [1, 0, 0]);
        Reject([], [1, 2]);
        Reject(Records((1, 10u), (2, 0u)), [1, 0]);
        Reject(Records((1, 10u), (8, 11u)), [0xfd, 1]);
        Reject(Records((1, 10u), (9, 11u)), [1, 0]);

        void Reject(byte[] data, byte[] revoked)
        {
            Assert.False(cache.Apply(data, [], revoked: revoked));
            Assert.Equal(new byte[] { 0xff, 1 }, cache.Bitmap());
            Assert.Equal(index.Entries.Length, cache.Count);
            for (int i = 0; i < index.Entries.Length; i++)
                Assert.Equal((UInt128)(i + 1), cache.VerifiedId(index.Entries[i].Path));
        }
    }

    [Fact]
    public void RejectsMalformedBatchesWithoutChangingAnyBitOrId()
    {
        var cache = Verified(Index("a", "b", "c"));
        foreach (var data in new[]
        {
            Records((0, 0u), (1, 4u))[..^1],
            Records((0, 0u), (3, 4u)),
            Records((0, 0u), (-1, 4u)),
            Records((2, 0u), (1, 4u)),
            Records((0, 0u), (0, 4u))
        })
        {
            Assert.False(cache.Apply(data, []));
            Assert.Equal(3, cache.Count);
            Assert.Equal(new byte[] { 7 }, cache.Bitmap());
        }
        cache.Invalidate((UInt128)1);
        Assert.Equal(new byte[] { 6 }, cache.Bitmap());
    }

    [Fact]
    public void UnmergedFlaggedAndNonRegularEntriesStayWithGit()
    {
        var index = GitIndex.Parse(Create(3, [
            Entry("a"), Entry("b", assumeValid: true), Entry("c", extra: 0x4000),
            Entry("d", extra: 0x2000), Entry("e", stage: 1), Entry("e", stage: 2),
            Entry("f", mode: 0xa000), Entry("g", mode: 0xe000)
        ]));
        var cache = new TrackedCache(index);
        Assert.True(cache.Apply(Records((0, 1u)), []));
        for (int i = 1; i < index.Entries.Length; i++)
            Assert.False(cache.Apply(Records((0, 0u), (i, 2u)), []));
        Assert.Equal(new[] { "b", "c", "d", "e", "f", "g" }, cache.UnverifiedPaths());
        Assert.Equal(new byte[] { 1 }, cache.Bitmap());
    }

    [Fact]
    public void WriterHintsKeepExactPathsThroughTheUtf8ByteLimit()
    {
        Assert.Empty(Repository.EncodeWriterHints([]));
        Assert.Equal("a\0目录/文件\0"u8.ToArray(), Repository.EncodeWriterHints(["a", "目录/文件"]));
        // Four digits, 169 three-byte code points and a NUL per root file.
        string suffix = new('文', 169);
        var paths = Enumerable.Range(0, 8192).Select(i => $"{i:D4}{suffix}").ToArray();
        var data = Repository.EncodeWriterHints(paths);
        Assert.Equal(4 * 1024 * 1024, data.Length);
        Assert.Equal(paths[^1] + "\0", System.Text.Encoding.UTF8.GetString(data.AsSpan(^512)));
        paths[^1] += "x";
        Assert.Equal("/\0"u8.ToArray(), Repository.EncodeWriterHints(paths));
    }

    [Fact]
    public void OversizedWriterHintsPreserveDirectoryBoundariesAndCase()
    {
        string suffix = new('文', 169);
        var names = Enumerable.Range(0, 8192).Select(i => $"A/b/{i:D4}{suffix}");
        // A later parent can subsume an earlier child. A root file with
        // the same name and an independent case alias still need checks.
        Assert.Equal("A\0A/b/\0A/b2/\0B/\0a/b/\0z\0"u8.ToArray(),
            Repository.EncodeWriterHints(["A", .. names, "A/b2/file",
                "B/nested/file", "B/other", "a/b/file", "z"]));

        var deep = Enumerable.Range(0, 8192).Select(i => $"A/{i:D4}{suffix}/file");
        Assert.Equal("A/\0B/\0z\0"u8.ToArray(),
            Repository.EncodeWriterHints([.. deep, "B/other/file", "z"]));
    }

    [Fact]
    public void AWriteDuringVerificationCannotBeOverwrittenByThePublication()
    {
        UInt128 edited = (UInt128)1 << 95;
        var cache = Verified(Index("a", "b", "c"));
        cache.Invalidate((UInt128)1);
        Assert.True(cache.Apply(Records((0, 1u), (1, edited), (2, 4u)), [1u, edited]));
        Assert.Equal(new byte[] { 4 }, cache.Bitmap());
        Assert.Equal(new[] { "a", "b" }, cache.UnverifiedPaths());
        Assert.True(cache.Apply(Records((1, edited)), []));
        cache.Invalidate((UInt128)2);
        Assert.Equal(new byte[] { 6 }, cache.Bitmap());
        cache.Invalidate(edited);
        Assert.Equal(new byte[] { 4 }, cache.Bitmap());
    }

    [Fact]
    public void ShortDirectoryNamesDoNotCertifyTrackedChildren()
    {
        var cache = Verified(Index("A/ASSET~12/file", "A/FOLDER~1.EXT/file",
            "A/keep", "B/file~1", "C/tilde~1long/file", "D/~tmp/file"));
        Assert.Equal(new byte[] { 0x3c }, cache.Bitmap());
        Assert.Equal(new[] { "A/ASSET~12/file", "A/FOLDER~1.EXT/file" }, cache.UnverifiedPaths());
    }

    [Theory]
    [InlineData("A/LONGDI~1", (int)ChangeKind.RenamedFrom)]
    [InlineData("A/LONGDI~1/sub/file", (int)ChangeKind.Modified)]
    public void ShortNotificationsInvalidateTheParentIncludingPendingFills(string name, int kind)
    {
        var cache = Verified(Index("A/LongDirectory/file", "B/keep"));
        var directories = new DirectoryCache();
        Assert.True(directories.Put("warm", [1], []));
        PathChange[] delta = [Observation.ScopeShortName(new(name, (ChangeKind)kind))];
        Assert.Equal(new PathChange("A", ChangeKind.Removed), delta[0]);
        cache.Invalidate(delta);
        directories.Invalidate(delta);
        Assert.Equal(new byte[] { 2 }, cache.Bitmap());
        Assert.True(cache.Apply(Records((0, 1), (1, 2)), [], delta));
        Assert.Equal(new byte[] { 2 }, cache.Bitmap());
        Assert.True(directories.Put("pending", [2], delta));
        foreach (var key in new[] { "warm", "pending" })
        {
            Assert.NotNull(directories.Get(key, out var dirty));
            Assert.Equal("A\0"u8.ToArray(), dirty);
        }

        PathChange[] root = [Observation.ScopeShortName(new("LONGDI~1", ChangeKind.Removed))];
        cache.Invalidate(root);
        directories.Invalidate(root);
        Assert.Equal(0, cache.Count);
        Assert.Equal(0, directories.Count);
        Assert.False(directories.Put("pending", [3], root));
    }

    [Fact]
    public void DirectoryIdsAllowInvalidationButCannotProveSingleLinkWrites()
    {
        var cache = Verified(Index("b", "c"));
        var events = Enumerable.Repeat(new PathChange("b", ChangeKind.Modified), 129).ToArray();
        UInt128 id = (UInt128)1 << 96;
        Assert.False(cache.Apply(Records((2, id)), [], singleLink: false));
        Assert.NotNull(JournalFence.TrackedWrites.Capture(cache, events));
        Assert.True(cache.Apply(Records((0, id)), [], singleLink: false));
        Assert.Null(JournalFence.TrackedWrites.Capture(cache, events));

        cache.Transition(Index("a", "b", "c"), ["a"]);
        Assert.True(cache.Apply(Records((0, 5)), []));
        Assert.Equal(id, cache.VerifiedId("b"));
        Assert.Null(JournalFence.TrackedWrites.Capture(cache, events));
        cache.Invalidate(id);
        Assert.Equal(new byte[] { 5 }, cache.Bitmap());
        cache.Invalidate([new("c", ChangeKind.Modified)]);
        Assert.Equal(new byte[] { 1 }, cache.Bitmap());
    }

    [Fact]
    public void OnlyAnExactNotificationForACleanOrdinaryFileCanMatchAWrite()
    {
        var cache = Verified(Index(".gitignore", "Dir/A", "Dir/B", "Dir/C"));
        UInt128 id = ((UInt128)1 << 96) | 5;
        Assert.True(cache.Apply(Records((1, id), (3, 0)), []));
        var parent = new JournalFence.ParentId(77, true) { FirstChild = id, RuleWrite = true };
        var events = Enumerable.Repeat(new PathChange("Dir/A", ChangeKind.Modified), 128).ToArray();
        Assert.Null(JournalFence.TrackedWrites.Capture(cache, events));
        foreach (var other in new PathChange[]
        {
            new(".gitignore", ChangeKind.Modified), new("dir/A", ChangeKind.Modified),
            new("Dir/C", ChangeKind.Modified), new("Dir/A", ChangeKind.RenamedTo)
        })
            Assert.Null(JournalFence.TrackedWrites.Capture(cache, Enumerable.Repeat(other, 129).ToArray()));

        var writes = JournalFence.TrackedWrites.Capture(cache, [.. events, events[0]])!;
        cache.Invalidate(id);
        Assert.False(writes.Matches(parent));
        writes.Observe(parent, id, 1, FileAttributes.Archive);
        writes.Observe(parent, id, 0x80008001, FileAttributes.Archive);
        Assert.True(writes.Matches(parent));
        Assert.False(writes.Matches(parent with { FirstChild = 5 }));
        Assert.False(writes.Matches(parent with { FirstChild = 3 }));
        Assert.False(writes.Matches(parent with { Ambiguous = true }));
        Assert.False(writes.Matches(parent with { DeletedSubtree = true }));
        Assert.False(writes.Matches(parent with { RuleWrite = false }));
        Assert.False(writes.Matches(parent with { LinkChanged = true }));
        writes.Observe(new(78, true), id, 1, FileAttributes.Archive);
        Assert.False(writes.Matches(parent));
        Assert.Equal((UInt128)0, cache.VerifiedId("Dir/A"));
    }

    [Fact]
    public void OnlyAnUnmatchedLocalCloseCanSuspendTheWriteShortcut()
    {
        var writes = JournalFence.TrackedWrites.Capture(Verified(Index("Dir/A")),
            Enumerable.Repeat(new PathChange("Dir/A", ChangeKind.Modified), 129).ToArray())!;
        var matched = new JournalFence.ParentId(76, true);
        var parent = new JournalFence.ParentId(77, true);
        var outside = new JournalFence.ParentId(((UInt128)1 << 96) | 77, true);
        var legacy = parent with { Extended = false };
        var locations = new DirectoryLocations();
        locations.RememberLocal(matched, "Dir");
        locations.RememberLocal(parent, "Late");
        locations.RememberLocal(legacy, "Other");
        locations.RememberOutside(outside);
        locations.EndBatch();
        bool Check(JournalFence.ParentId id, uint reason = 0x80000002, uint child = 2,
            FileAttributes attributes = FileAttributes.Archive) =>
            writes.NeedsCloseCheck(id, child, reason, attributes, locations);

        writes.Observe(matched, 1, 0x80000002, FileAttributes.Archive);
        Assert.False(Check(matched, child: 1));
        Assert.False(Check(parent, 2));
        Assert.False(Check(parent, 0x80000100));
        Assert.False(Check(parent, attributes: FileAttributes.Directory));
        Assert.False(Check(parent, attributes: FileAttributes.ReparsePoint));
        Assert.False(Check(outside));
        Assert.False(Check(legacy));
        Assert.True(Check(parent));
        Assert.True(Check(parent, 0x80000000));
        Assert.True(Check(parent, 0x80002000));
        Assert.False(Check(parent, 0x2000));
        Assert.True(Check(parent, 0x80008001));

        locations.Observe(parent, 0x80000200);
        Assert.False(Check(parent));
        locations.RememberLocal(parent, "Late");
        writes.Observe(matched, 1, 0x80001000, FileAttributes.Archive);
        Assert.False(Check(parent));
    }

    [Theory]
    [InlineData(0x100u, false, true)]
    [InlineData(0x200u, false, true)]
    [InlineData(0x1000u, false, true)]
    [InlineData(0x10000u, false, false)]
    [InlineData(0x80002000u, true, false)]
    [InlineData(0x80000200u, true, false)]
    public void NamespaceChangesRevokeBatchWriteEvidence(uint reason, bool directory, bool sameFile)
    {
        var cache = Verified(Index("a"));
        var writes = JournalFence.TrackedWrites.Capture(cache,
            Enumerable.Repeat(new PathChange("a", ChangeKind.Modified), 129).ToArray())!;
        var parent = new JournalFence.ParentId(77, true) { FirstChild = 1, RuleWrite = true };
        writes.Observe(parent, 1, 1, FileAttributes.Archive);
        writes.Observe(parent, sameFile ? 1u : 2u, reason,
            directory ? FileAttributes.Directory : FileAttributes.Archive);
        writes.Observe(parent, 1, 0x80000001, FileAttributes.Archive);
        Assert.False(writes.Matches(parent));
    }

    [Fact]
    public void ATemporaryTreeCannotRevokeCleanSiblingsOrResurrectALateFill()
    {
        var cache = Verified(Index("Assets/Actual/file", "Assets/Generated/group/file",
            "Assets/Keep", "Assets/generated/alias", "Other/file"));
        var fills = new CacheFills();
        var token = fills.Begin(123, CacheKind.Tracked, "stat", false);

        // The watch can describe an earlier, same-sized removal. USN
        // still supplies the actual file ID before collapsing its parent.
        cache.Invalidate((UInt128)1);
        fills.Observe((UInt128)1);
        List<PathChange> changes =
        [
            new("Assets/Generated", ChangeKind.Added),
            new("Assets/Generated/group", ChangeKind.Added),
            new("Assets/Generated/group/file", ChangeKind.Added),
            new("Assets/Generated/group/file", ChangeKind.Removed),
            new("Assets/Generated/group", ChangeKind.Removed),
            new("Assets/Generated", ChangeKind.Removed)
        ];
        bool rules = false;
        Assert.True(Observation.ScopeDeletions(
            [new("Assets", 3, Created: 3, DirectCreated: 1)], changes, ref rules));
        Assert.False(rules);
        cache.Invalidate(changes);
        fills.Observe(changes);
        Assert.Equal(new byte[] { 0x14 }, cache.Bitmap());

        var directories = new DirectoryCache();
        Assert.True(directories.Put("all", [1], []));
        directories.Invalidate(changes);
        Assert.NotNull(directories.Get("all", out var dirty));
        Assert.Contains("Assets", System.Text.Encoding.UTF8.GetString(dirty).Split('\0'));

        Assert.NotNull(fills.Take(123, token, out var ids, out var delta));
        Assert.True(cache.Apply(Records((0, 1u), (1, 2u), (3, 4u)), ids, delta));
        Assert.Equal(new byte[] { 0x14 }, cache.Bitmap());
    }

    [Fact]
    public void ALinkChangeRevokesTheActualIdAndTheNotifiedTreeEvenForLateFills()
    {
        // The removed name may describe a different tree. The ID can
        // still name a live file and must not be trusted in either fill.
        UInt128 file = ((UInt128)1 << 96) + 2;
        var cache = new TrackedCache(Index("Actual/leaf", "Code/keep", "Code/marker",
            "Probe/other", "probe/alias"));
        var old = Records((0, file), (1, 2u), (2, 3u), (3, 4u), (4, 5u));
        Assert.True(cache.Apply(old, []));
        var fills = new CacheFills();
        var token = fills.Begin(123, CacheKind.Tracked, "stat", false);
        cache.Invalidate(file);
        fills.Observe(file);
        List<PathChange> changes = [new("Probe/leaf", ChangeKind.Modified),
            new("Probe", ChangeKind.Removed), new("Code/marker", ChangeKind.Modified)];
        bool rules = false;
        Assert.True(Observation.ScopeDeletions(
            [new("", 1) { LeafLinkChanged = true }], changes, ref rules));
        Assert.True(rules);
        cache.Invalidate(changes);
        fills.Observe(changes);
        Assert.Equal(new byte[] { 2 }, cache.Bitmap());
        Assert.NotNull(fills.Take(123, token, out var ids, out var delta));
        Assert.True(cache.Apply(old, ids, delta));
        Assert.Equal(new byte[] { 2 }, cache.Bitmap());
    }

    [Fact]
    public void ANewSiblingInvalidatesItsWholeIndexRangeAndPendingChecks()
    {
        var cache = Verified(Index("Assets/Keep/file", "Assets/New/other",
            "Assets/Old/file", "Code/edited"));
        List<PathChange> changes =
        [
            new("Assets/Old/file", ChangeKind.Removed),
            new("Assets/Old", ChangeKind.Removed),
            new("Assets/New", ChangeKind.Added),
            new("Assets/New/child", ChangeKind.Added),
            new("Code/edited", ChangeKind.Modified)
        ];
        bool rules = false;
        Assert.True(Observation.ScopeDeletions(
            [new("Assets", 2, Created: 1, DirectCreated: 1)], changes, ref rules));
        Assert.False(rules);
        cache.Invalidate(changes);
        Assert.Equal(new byte[] { 1 }, cache.Bitmap());
        Assert.True(cache.Apply(Records((1, 2u), (2, 3u), (3, 4u)), [], changes));
        Assert.Equal(new byte[] { 1 }, cache.Bitmap());
    }

    [Fact]
    public void SlowReaderCannotUndoNewerCleanChecksByReplayingChanges()
    {
        var cache = Verified(Index("Assets/a", "Assets/b", "Assets/c", "other"));
        List<PathChange> delta = [new("Assets", ChangeKind.RenamedFrom)];
        cache.Invalidate(delta);
        Assert.True(cache.Apply(Records((0, 10u), (1, 11u), (2, 12u)), []));
        // The older reader saw a and c before the move. Preserve the
        // new proof for a and b but still apply an explicit revocation.
        Assert.True(cache.Apply(Records((0, 1u), (2, 0u), (3, 13u)), [1u], delta));
        Assert.Equal(new byte[] { 0x0b }, cache.Bitmap());
        cache.Invalidate((UInt128)10);
        cache.Invalidate((UInt128)13);
        Assert.Equal(new byte[] { 2 }, cache.Bitmap());
    }

    [Fact]
    public void TwoReadersCannotRestoreStaleEntriesAcrossWritesReplacementsAndGaps()
    {
        var index = Index("a", "b", "stable");
        List<PathChange> replacement = [new("b", ChangeKind.RenamedTo)];
        int schedules = 0;
        Explore("");
        Assert.Equal(1260, schedules); // 7! / (2 * 2)

        // x/X and y/Y are begin/publish pairs. W dirties a by ID,
        // R replaces b with a clean copy under a new ID, G loses the watch.
        void Explore(string order)
        {
            const string events = "xXyYWRG";
            if (order.Length == events.Length)
            {
                Check(order);
                schedules++;
                return;
            }
            foreach (char step in events)
                if (!order.Contains(step) && (step != 'X' || order.Contains('x')) &&
                    (step != 'Y' || order.Contains('y')))
                    Explore(order + step);
        }

        void Check(string order)
        {
            var cache = new TrackedCache(index);
            var fills = new CacheFills();
            var tokens = new Dictionary<char, Guid>();
            int write = order.IndexOf('W'), replace = order.IndexOf('R'), gap = order.IndexOf('G');
            int newest = -1;
            for (int i = 0; i < order.Length; i++)
            {
                char step = order[i];
                if (step == 'W')
                {
                    cache.Invalidate((UInt128)1);
                    fills.Observe((UInt128)1);
                }
                else if (step == 'R')
                {
                    cache.Invalidate(replacement);
                    fills.Observe(replacement);
                }
                else if (step == 'G')
                {
                    fills.Clear();
                    cache = new(index);
                    newest = -1;
                }
                else if (step is 'x' or 'y')
                    tokens[step] = fills.Begin(step, CacheKind.Tracked, "stat", cache.Count != 0);
                else
                {
                    char reader = char.ToLowerInvariant(step);
                    int start = order.IndexOf(reader);
                    var ticket = fills.Take(reader, tokens[reader], out var ids, out var paths);
                    if ((ticket == null) != (start < gap && gap < i))
                        Assert.Fail($"Unexpected ticket after {order[..(i + 1)]}");
                    if (ticket != null)
                    {
                        var data = Records((0, start < write ? 1u : 0u),
                            (1, start < replace ? 2u : 4u), (2, 3u));
                        Assert.True(cache.Apply(data, ids, paths), order);
                        newest = Math.Max(newest, start);
                    }
                }

                // Derive the expected snapshot from event order alone, using
                // the latest start of any completed read since the gap.
                bool a = newest >= 0 && i < write;
                bool b = newest >= 0 && (i < replace || newest > replace);
                int bits = (a ? 1 : 0) | (b ? 2 : 0) | (newest >= 0 ? 4 : 0);
                uint id = !b ? 0u : i < replace ? 2u : 4u;
                byte actual = cache.Bitmap()[0];
                UInt128 actualId = cache.VerifiedId("b");
                if (actual != bits || actualId != id)
                    Assert.Fail($"After {order[..(i + 1)]} expected bitmap {bits} and b ID {id}, " +
                        $"got {actual} and {actualId}");
            }
        }
    }

    [Fact]
    public void DuplicateIdsInvalidateEveryAliasWithinAndAcrossPublications()
    {
        var cache = new TrackedCache(Index("a", "b", "c", "d", "e", "f"));
        Assert.True(cache.Apply(Records((0, 1u), (1, 2u), (2, 2u), (3, 2u), (4, 3u)), []));
        Assert.Equal(new byte[] { 0x11 }, cache.Bitmap());
        Assert.True(cache.Apply(Records((5, 1u)), []));
        Assert.Equal(new byte[] { 0x10 }, cache.Bitmap());
        Assert.Equal(1, cache.Count);
        Assert.True(cache.Apply(Records((0, 3u), (4, 4u)), []));
        cache.Invalidate((UInt128)3);
        Assert.Equal(new byte[] { 0x10 }, cache.Bitmap());
    }

    [Fact]
    public void CaseAliasesNeverCertifyTheSamePathAndBothDirectoryRunsAreInvalidated()
    {
        var cache = Verified(Index("Dir/A", "Dir/a", "Dir/sub/file", "Other", "dir/b", "dir2/c", "z"));
        Assert.Equal(new byte[] { 0x7c }, cache.Bitmap());
        cache.Invalidate([new("dIR", ChangeKind.Modified)]);
        Assert.Equal(5, cache.Count);
        cache.Invalidate([new("dIR/", ChangeKind.Removed)]);
        Assert.Equal(new byte[] { 0x68 }, cache.Bitmap());
        cache.Invalidate([new("DIR2/C", ChangeKind.Modified), new("z/new", ChangeKind.Added)]);
        Assert.Equal(new byte[] { 8 }, cache.Bitmap());
        cache.Invalidate([new("/", ChangeKind.Removed)]);
        Assert.Equal(0, cache.Count);
        Assert.Equal(new byte[] { 0 }, cache.Bitmap());
    }

    [Fact]
    public void InvalidatesBothEndsOfARenameWithoutTouchingSiblingPrefixes()
    {
        var cache = Verified(Index("dst/a", "dst/b", "src-other", "src/a", "src/sub/b", "src0"));
        cache.Invalidate([new("SRC", ChangeKind.RenamedFrom), new("dst", ChangeKind.RenamedTo)]);
        Assert.Equal(new byte[] { 0x24 }, cache.Bitmap());
        cache.Invalidate([new("untracked/other", ChangeKind.Removed)]);
        Assert.Equal(new byte[] { 0x24 }, cache.Bitmap());
    }

    [Fact]
    public void RemapsUnchangedEntriesAndIdsAfterInsertionRemovalAndCaseRename()
    {
        var cache = Verified(Index("a", "b", "c", "e", "f"));
        var next = Index("B", "c", "d", "e", "f", "z");
        cache.Transition(next, ["a", "b", "B", "d", "e", "z"]);
        Assert.Equal(new byte[] { 0x12 }, cache.Bitmap());
        cache.Invalidate((UInt128)3);
        cache.Invalidate([new("F", ChangeKind.Removed)]);
        Assert.Equal(0, cache.Count);
        Assert.True(cache.Apply(Records((5, 1u)), []));
        Assert.Equal(new byte[] { 0x20 }, cache.Bitmap());
        cache.Transition(Index(), ["B", "c", "d", "e", "f", "z"]);
        Assert.Empty(cache.Bitmap());
        Assert.Empty(cache.UnverifiedPaths());
    }

    [Fact]
    public void ANewCaseAliasRevokesTheUnchangedOriginal()
    {
        var cache = Verified(Index("A", "z"));
        cache.Transition(Index("A", "a", "z"), ["a"]);
        Assert.Equal(new byte[] { 4 }, cache.Bitmap());
        Assert.True(cache.Apply(Records((0, 1u), (1, 3u)), []));
        Assert.Equal(new byte[] { 4 }, cache.Bitmap());
    }

    [Fact]
    public void DirectoryViewSurvivesStatAndObjectUpdatesOnlyForOrdinaryInputs()
    {
        var old = Index("a", "b", "dir/.gitignore");
        var cache = Verified(old);
        var a = Entry("a", mode: 0x81ed);
        a[8] ^= 1;
        var b = Entry("b");
        b[40] ^= 1;
        var rule = Entry("dir/.gitignore");
        var next = GitIndex.Parse(Create(2, [a, b, rule]));
        Assert.Empty(old.DirectoryChanges(next, ["a", "b"])!);
        cache.Transition(next, ["a", "b"]);
        Assert.Equal(new byte[] { 4 }, cache.Bitmap());
        cache.Transition(next, []);
        Assert.Equal(new byte[] { 4 }, cache.Bitmap());
        rule[40] ^= 1;
        var updated = GitIndex.Parse(Create(2, [a, b, rule]));
        Assert.Equal(new PathChange("dir/.gitignore", ChangeKind.Modified),
            Assert.Single(next.DirectoryChanges(updated, ["dir/.gitignore"])!));
        cache.Transition(updated, ["dir/.gitignore"]);
        Assert.Equal(0, cache.Count);
    }

    [Theory]
    [InlineData(20)]
    [InlineData(32)]
    public void SharedEntryArrayDoesNotHideObjectAndTimestampChanges(int hashLength)
    {
        byte[][] entries = [Entry("a", hashLength: hashLength), Entry("b", hashLength: hashLength),
            Entry("c", hashLength: hashLength)];
        byte[] Image() => Create(2, entries, hashLength, skipHash: true);
        var old = GitIndex.Parse(Image(), hashLength);
        var cache = Verified(old);
        entries[0][40 + hashLength - 1] ^= 1;
        entries[2][8] ^= 1;

        using var file = new FileStream(Path.GetTempFileName(), FileMode.Open,
            FileAccess.ReadWrite, FileShare.None, 4096, FileOptions.DeleteOnClose);
        file.Write(Image());
        var next = GitIndex.Read(file, hashLength, old, null, out var changed);
        Assert.Same(old.Entries, next.Entries);
        Assert.Empty(old.DirectoryChanges(next, changed!)!);
        cache.Transition(next, changed!);
        Assert.Equal(new byte[] { 2 }, cache.Bitmap());
        Assert.Equal(new[] { "a", "c" }, cache.UnverifiedPaths());
    }

    [Fact]
    public void StageTypeAndFlagChangesInvalidateTheDirectoryView()
    {
        foreach (var entry in new[]
        {
            Entry("a", stage: 1), Entry("a", mode: 0xa000), Entry("a", mode: 0xe000),
            Entry("a", assumeValid: true), Entry("a", extra: 0x4000), Entry("a", extra: 0x2000)
        })
        {
            var old = Index("a", "b");
            var cache = Verified(old);
            var next = GitIndex.Parse(Create(3, [entry, Entry("b")]));
            Assert.Equal(new PathChange("a", ChangeKind.Modified),
                Assert.Single(old.DirectoryChanges(next, ["a"])!));
            cache.Transition(next, ["a"]);
            Assert.Equal(new byte[] { 2 }, cache.Bitmap());
        }
    }

    [Fact]
    public void PositionsAboveSixteenBitsSurviveDenseAndIncrementalUpdates()
    {
        var index = Index(Enumerable.Range(0, 65537).Select(i => $"file-{i:D5}").ToArray());
        var cache = Verified(index);
        Assert.Equal(65537, cache.Count);
        Assert.Empty(cache.UnverifiedPaths());
        Assert.Equal(8193, cache.Bitmap().Length);
        Assert.True(cache.Apply(Records((65536, 0u)), []));
        Assert.Equal("file-65536", Assert.Single(cache.UnverifiedPaths()));
        Assert.True(cache.Apply(Records((65536, UInt128.MaxValue)), []));
        Assert.Equal(1, cache.Bitmap()[^1]);
        cache.Invalidate(UInt128.MaxValue);
        Assert.Equal(0, cache.Bitmap()[^1]);
        Assert.Equal(65536, cache.Count);
    }
}
