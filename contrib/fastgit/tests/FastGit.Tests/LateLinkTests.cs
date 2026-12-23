using static System.Buffers.Binary.BinaryPrimitives;
using static FastGit.ImportedDirectories;
using static FastGit.IndexFixture;
using static FastGit.JournalFence;

namespace FastGit;

public sealed partial class JournalFenceTests
{
    private const uint LinkClose = 0x80010000, DeleteClose = 0x80000200;
    private static readonly ParentId LinkFolder = new(12, true);
    private static readonly UInt128 LinkedId = ((UInt128)1 << 96) + 11;
    private static readonly uint[] LinkReasons = [0x100, 0x102, 0x80000102, LinkClose, LinkClose];
    private static readonly LateWriteChecks LinkChecks = new(
        id => id == LinkedId, file => file == new FileWrite("cache", LinkedId, 12, true),
        _ => false, (_, _) => true);

    private static ImportedDirectories LinkBatch(string? parent = "cache", int skip = -1)
    {
        var batch = new ImportedDirectories();
        batch.Locate(LinkFolder, parent);
        for (int i = 0; i < LinkReasons.Length; i++)
            if (i != skip) batch.Record(LinkFolder, LinkedId, LinkReasons[i], FileAttributes.Archive);
        return batch;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void LateLinkReplayRevokesMatchedParentAndOtherLateClosesAcrossPendingFill(
        bool deleted, bool multiple)
    {
        // The watch has names for the links. It consumed the names of
        // two writes under a different parent before their USN closes.
        List<(uint Parent, UInt128 Child, uint Reason)> rows =
        [
            (2, 1, 0x80000001), (2, 3, 0x80000001), (5, 4, 2), (5, 4, 0x80000002),
            (7, 6, 1), (7, 8, 1), (10, 9, 0x100)
        ];
        foreach (uint reason in LinkReasons) rows.Add((12, LinkedId, reason));
        if (deleted) rows.Add((12, LinkedId, DeleteClose));
        var page = Page(100, 100 + rows.Count,
            rows.Select(row => ((ushort)3, (UInt128)row.Parent)).ToArray());
        var batch = new ImportedDirectories();
        for (int i = 0; i < rows.Count; i++)
        {
            var (parent, child, reason) = rows[i];
            var record = page.AsSpan(8 + i * 80);
            WriteUInt128LittleEndian(record[8..], child);
            WriteUInt32LittleEndian(record[56..], reason);
            WriteUInt32LittleEndian(record[68..], (uint)FileAttributes.Archive);
            batch.Record(new(parent, true), child, reason, FileAttributes.Archive);
        }

        var cache = new TrackedCache(GitIndex.Parse(Create(2,
            [Entry("alias"), Entry("cache/old"), Entry("cache/sub/item"),
             Entry("keep"), Entry("late/1"), Entry("late/3")])));
        UInt128[] ids = [LinkedId, 31, 32, 33, 34, 35];
        byte[] data = new byte[20 * ids.Length];
        for (int i = 0; i < ids.Length; i++)
        {
            WriteInt32LittleEndian(data.AsSpan(i * 20), i);
            WriteUInt128LittleEndian(data.AsSpan(i * 20 + 4), ids[i]);
        }
        Assert.True(cache.Apply(data, []));
        var fills = new CacheFills();
        var ticket = fills.Begin(1, CacheKind.Tracked, "key", false);
        var budget = new ReadBudget(new TestClock());
        long cursor = 100;
        int count = 0;
        var parents = new ParentId[5];
        Assert.True(JournalFence.ParsePage(page, ref cursor, parents, ref count,
            ref budget, out _, observeFile: id => { cache.Invalidate(id); fills.Observe(id); }));
        Assert.Equal(5, count);
        Assert.True(parents[4].LinkChanged);
        Assert.Equal((byte)0b111110, cache.Bitmap()[0]);
        string[] names = ["late", "logs", "other", "new", "cache"];
        for (int i = 0; i < count; i++) batch.Locate(parents[i], names[i]);
        Assert.False(batch.OnlyExternalLinks());

        List<PathChange> paths = [new("cache/item", ChangeKind.Added)];
        if (multiple)
        {
            paths.Add(new("cache/alias", ChangeKind.Added));
            paths.Add(new("cache/third", ChangeKind.Added));
        }
        var plan = Assert.NotNull(batch.CheckWrites(["late"], (file, directory) =>
        {
            Assert.False(directory);
            if (file.Child != LinkedId) return file.Parent + "/" + file.Child;
            Assert.False(deleted);
            return multiple ? null : "cache/item";
        }, budget, LinkChecks with
        {
            Gone = id => deleted && id == LinkedId,
            Watch = new(paths, (_, _) => ["cache/alias", "cache/item", "cache/third"]),
            Confirm = (members, _) => members.SetEquals([1, 2, 3, LinkedId, 12])
        }, checkLinks: true));
        plan.Apply(paths, _ => Assert.Fail("The journal already withdrew each changed ID."));
        Assert.Contains(new("cache", ChangeKind.Removed), paths);
        Assert.Contains(new("late/1", ChangeKind.Modified), paths);
        Assert.Contains(new("late/3", ChangeKind.Modified), paths);
        cache.Invalidate(paths);
        fills.Observe(paths);
        Assert.Equal((byte)0b001000, cache.Bitmap()[0]);
        Assert.NotNull(fills.Take(1, ticket, out var changed, out var delta));
        Assert.Contains(LinkedId, changed);
        Assert.True(cache.Apply(data, changed, delta));
        Assert.Equal((byte)0b001000, cache.Bitmap()[0]);
    }

    [Fact]
    public void LateLinksCheckAllMissingParentsBesideAnOpenOverwriteAndCreate()
    {
        // Seven local records. The overwrite can precede its watch event
        // until close. The two link edits can also leave three live names.
        var batch = new ImportedDirectories();
        batch.Record(new(340, true), 339, 1, FileAttributes.Archive);
        foreach (uint reason in LinkReasons)
            batch.Record(LinkFolder, LinkedId, reason, FileAttributes.Archive);
        batch.Record(new(150, true), 351, 0x100, FileAttributes.Archive);
        batch.Locate(new(340, true), "obj");
        batch.Locate(LinkFolder, "cache");
        batch.Locate(new(150, true), "logs");
        string[] links = ["cache/long", "cache/short", "cache/third"];
        for (int mask = 1; mask < 8; mask++)
        {
            var missing = new HashSet<string>(StringComparer.Ordinal);
            var expected = new HashSet<UInt128> { 12, LinkedId };
            var paths = new List<PathChange>();
            if ((mask & 1) != 0) { missing.Add("obj"); expected.UnionWith([340, 339]); }
            else paths.Add(new("obj/live", ChangeKind.Modified));
            if ((mask & 2) != 0) missing.Add("cache");
            else foreach (var name in links) paths.Add(new(name, ChangeKind.Added));
            if ((mask & 4) != 0) { missing.Add("logs"); expected.UnionWith([150, 351]); }
            else paths.Add(new("logs/new", ChangeKind.Added));

            LateWritePlan? Check(bool multiple) => batch.CheckWrites(missing,
                (file, _) => file.Child == LinkedId ? multiple ? null : "cache/short" :
                    file.Child == 339 ? "obj/live" : "logs/new",
                checks: LinkChecks with
                {
                    Watch = new(paths, (file, _) => file.Child == LinkedId ? links : null),
                    Confirm = (members, _) => members.SetEquals(expected)
                }, checkLinks: true);
            var single = Assert.NotNull(Check(false));
            var siblings = Check(true);
            if (missing.Contains("cache"))
            {
                Assert.Null(siblings);
                Assert.Equal(GapDetailCode.LateLinkNotifications, batch.LateWriteFailure);
            }
            else
            {
                Assert.NotNull(siblings);
                Assert.Null(batch.LateWriteFailure);
            }
            var observed = new List<UInt128>();
            (siblings ?? single).Apply(paths, observed.Add);
            Assert.Contains(new("obj/live", ChangeKind.Modified), paths);
            Assert.Contains(new("cache", ChangeKind.Removed), paths);
            Assert.Contains(new("logs/new", ChangeKind.Added), paths);
            if (missing.Contains("logs")) Assert.Equal((UInt128)351, Assert.Single(observed));
            else Assert.Empty(observed);
        }
    }

    [Fact]
    public void LateLinksRejectIncompleteOrConflictingLiveNames()
    {
        var batch = LinkBatch();
        batch.Record(new(2, true), 1, 1, FileAttributes.Archive);
        batch.Locate(new(2, true), "late");
        string[] aliases = ["cache/a", "cache/b", "cache/c"];
        var added = aliases.Select(name => new PathChange(name, ChangeKind.Added)).ToList();
        LateWritePlan? Check(string[]? names, List<PathChange> paths, bool ordinary = true) =>
            batch.CheckWrites(["late"], (file, _) => file.Child == 1 && ordinary ? "late/item" : null,
                checks: LinkChecks with { Watch = new(paths, (_, _) => names) }, checkLinks: true);

        Assert.Null(Check(null, added));
        Assert.Equal(GapDetailCode.LateLinkIdentity, batch.LateWriteFailure);
        Assert.Null(Check(["cache/a"], added));
        Assert.Equal(GapDetailCode.LateLinkIdentity, batch.LateWriteFailure);
        Assert.Null(Check(aliases, [.. added, new("cache/b", ChangeKind.Removed)]));
        Assert.Equal(GapDetailCode.LateLinkNotifications, batch.LateWriteFailure);
        Assert.Null(Check(aliases, [added[0], added[1], new("cache/c", ChangeKind.Modified)]));
        Assert.Equal(GapDetailCode.LateLinkNotifications, batch.LateWriteFailure);
        Assert.Null(Check(aliases, [added[0], added[1], new("cache/C", ChangeKind.Added)]));
        Assert.Equal(GapDetailCode.LateLinkNotifications, batch.LateWriteFailure);
        foreach (var other in new[] { "other/c", "cache/sub/c", "cache/.gitignore", "cache/A", "cache/b" })
        {
            Assert.Null(Check(["cache/a", "cache/b", other], [.. added, new(other, ChangeKind.Added)]));
            Assert.Equal(GapDetailCode.LateLinkIdentity, batch.LateWriteFailure);
        }
        Assert.Null(Check(aliases, added, ordinary: false));
        Assert.Equal(GapDetailCode.LateWriteIdentity, batch.LateWriteFailure);
        batch.Begin();
        Assert.Null(batch.LateWriteFailure);
    }

    [Fact]
    public void LateLinksRequireFinalIdentityAndCompleteUnambiguousEvidence()
    {
        static LateWritePlan? Check(ImportedDirectories batch, string? name = "cache/live",
            LateWriteChecks? checks = null) => batch.CheckWrites(["cache"], (_, _) => name,
                checks: checks ?? LinkChecks, checkLinks: true);
        var valid = LinkBatch();
        Assert.NotNull(Check(valid));
        foreach (string? path in new[] { null, "Cache/live", "other/new", "cache/sub/live", "cache/.gitignore" })
            Assert.Null(Check(valid, path));
        Assert.Null(Check(valid, checks: LinkChecks with { Parent = _ => false }));
        Assert.Equal(GapDetailCode.LateLinkParent, valid.LateWriteFailure);
        Assert.Null(Check(valid, checks: LinkChecks with { Confirm = (_, _) => false }));
        Assert.Equal(GapDetailCode.LateWriteConfirmation, valid.LateWriteFailure);
        foreach (string? parent in new[] { null, "", ".git", "cache/.git" })
            Assert.Null(Check(LinkBatch(parent)));
        for (int i = 0; i < 3; i++)
        {
            var incomplete = LinkBatch(skip: i);
            Assert.Null(Check(incomplete));
            Assert.Equal(GapDetailCode.LateLinkHistory, incomplete.LateWriteFailure);
        }
        foreach (uint reason in new uint[] { 0x10000, 0x80010002, 0x1000, 1, 0x80000800 })
        {
            var batch = LinkBatch();
            batch.Record(LinkFolder, LinkedId, reason, FileAttributes.Archive);
            Assert.Null(Check(batch));
        }
        foreach (UInt128 id in new UInt128[] { LinkedId, LinkFolder.Value })
        {
            var batch = LinkBatch();
            batch.Locate(new(20, true), null);
            batch.Record(new(20, true), id, 0x80000001, FileAttributes.Archive);
            Assert.Null(Check(batch));
        }
        var duplicate = LinkBatch();
        duplicate.Locate(new(20, true), "Cache");
        Assert.Null(Check(duplicate));
        valid.RejectIncompleteJournal();
        Assert.Null(Check(valid));
        Assert.Equal(GapDetailCode.LateWriteCapture, valid.LateWriteFailure);
    }

    [Fact]
    public void LateLinksCheckEarlierDeletesAndEveryTemporaryIdentity()
    {
        var batch = new ImportedDirectories();
        batch.Locate(LinkFolder, "cache");
        batch.Record(LinkFolder, 22, DeleteClose, FileAttributes.Archive);
        foreach (UInt128 id in new UInt128[] { LinkedId, 23, 24 })
        {
            foreach (var reason in LinkReasons) batch.Record(LinkFolder, id, reason, FileAttributes.Archive);
            if (id != 24) batch.Record(LinkFolder, id, DeleteClose, FileAttributes.Archive);
        }
        var checks = LinkChecks with
        {
            Gone = id => id != 24,
            Confirm = (members, _) => members.SetEquals([12, LinkedId, 22, 23, 24])
        };
        static string? Live(FileWrite file, bool _) => file.Child == 24 ? "cache/item" : null;
        var plan = Assert.NotNull(batch.CheckWrites(["cache"], Live, checks: checks, checkLinks: true));
        List<PathChange> paths = [];
        plan.Apply(paths, _ => Assert.Fail("The temporary IDs were already withdrawn."));
        Assert.Equal(new PathChange("cache", ChangeKind.Removed), Assert.Single(paths));
        foreach (UInt128 live in new UInt128[] { LinkedId, 22, 23 })
            Assert.Null(batch.CheckWrites(["cache"], Live,
                checks: checks with { Gone = id => id != live }, checkLinks: true));
        var clock = new TestClock();
        var budget = new ReadBudget(clock);
        budget.Extend();
        Assert.Null(batch.CheckWrites(["cache"], Live, budget, checks with
        {
            Confirm = (_, _) => { clock.Milliseconds = 100; return true; }
        }, checkLinks: true));
        Assert.Equal(GapDetailCode.LateWriteTimeLimit, batch.LateWriteFailure);
    }

    [Fact]
    public void LateLinksKeepPerFileOrderAcrossInterleavedWrites()
    {
        static ImportedDirectories Sample(uint[] second, UInt128 other)
        {
            var batch = new ImportedDirectories();
            var late = new ParentId(2, true);
            batch.Locate(late, "late");
            batch.Locate(LinkFolder, "cache");
            for (int i = 0; i < LinkReasons.Length; i++)
            {
                batch.Record(LinkFolder, LinkedId, LinkReasons[i], FileAttributes.Archive);
                batch.Record(late, other, 0x80000002, FileAttributes.Archive);
                if (i < second.Length) batch.Record(LinkFolder, 23, second[i], FileAttributes.Archive);
            }
            return batch;
        }
        static LateWritePlan? Check(ImportedDirectories batch) => batch.CheckWrites(["late"],
            (file, _) => file.Parent + "/" + file.Child, checks: LinkChecks with
            {
                Confirm = (members, _) => members.SetEquals([1, 2, 12, LinkedId, 23])
            }, checkLinks: true);
        Assert.NotNull(Check(Sample(LinkReasons, 1)));
        Assert.Null(Check(Sample([0x100, 0x80000102, 0x102, LinkClose, LinkClose], 1)));
        Assert.Null(Check(Sample([0x100, 0x102, 0x80000102], 1)));
        Assert.Null(Check(Sample([DeleteClose, 0x100, 0x102, 0x80000102, LinkClose], 1)));
        Assert.Null(Check(Sample(LinkReasons, LinkedId)));
    }

    [Fact]
    public void LateLinksDoNotInferTheFinalLinkCountOrDeletionFromTwoChanges()
    {
        var temp = Directory.CreateTempSubdirectory("fastgit-late-links-");
        try
        {
            string root = temp.CreateSubdirectory("repo").FullName;
            if (GetVolumeFormat(root) != "ReFS") return;
            using var journal = TryOpen(root);
            if (journal == null) return;
            string cache = Directory.CreateDirectory(Path.Combine(root, "cache")).FullName;
            string file = Path.Combine(cache, "source");
            string local = Path.Combine(cache, "alias");
            string outside = Path.Combine(temp.FullName, "other");
            File.WriteAllText(file, "data");
            var parent = new ParentId(FileIdentity.At(cache)!.Value.Id, true);
            var child = FileIdentity.At(file)!.Value.Id;
            var batch = new ImportedDirectories();
            batch.Locate(parent, "cache");
            foreach (var reason in LinkReasons) batch.Record(parent, child, reason, FileAttributes.Archive);
            // Parent resolution retried without completing this capture.
            Assert.Null(batch.RecoverWrites(journal, root, ["cache"], []));
            Assert.Equal(GapDetailCode.LateWriteCapture, batch.LateWriteFailure);
            LateWritePlan? Check() => batch.CheckWrites(["cache"], journal.ResolveChild,
                checks: new(journal.ConfirmedGone, journal.ConfirmLateParent,
                    journal.CheckExterior, (ids, _) => ids.SetEquals([parent.Value, child])),
                checkLinks: true);

            Assert.NotEqual(0, CreateHardLinkW(local, file, 0));
            Assert.NotEqual(0, CreateHardLinkW(outside, file, 0));
            Assert.Null(Check());
            File.Delete(local);
            Assert.Null(Check());
            File.Delete(outside);
            Assert.NotNull(Check());
            File.Delete(file);
            Assert.Null(Check());
            batch.Record(parent, child, DeleteClose, FileAttributes.Archive);
            Assert.NotNull(Check());
        }
        finally { temp.Delete(recursive: true); }
    }

    [Fact]
    public void LateLinksRetireLiveAndPendingDirectoryViewsWithoutAWatchReset()
    {
        var events = new List<ActivityEntry>();
        RepositoryFixture.WithIndex((repo, view) =>
        {
            if (GetVolumeFormat(view.Root) != "ReFS") return;
            using var journal = TryOpen(view.Root);
            if (journal == null) return;
            string late = Directory.CreateDirectory(Path.Combine(view.Root, "late")).FullName;
            string cache = Directory.CreateDirectory(Path.Combine(view.Root, "cache")).FullName;
            string first = Path.Combine(late, "one"), second = Path.Combine(late, "two");
            File.WriteAllText(first, "before");
            File.WriteAllText(second, "before");
            var cold = repo.Begin(1, view)!;
            Assert.True(repo.Publish(1, cold.Token, [1], []));
            Guid pending;
            // One ordinary data write can keep the listing current.
            // Two have to be consumed by the watch before both closes.
            static FileStream Edit(string path) => new(path, FileMode.Open, FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete, 1);
            using (var one = Edit(first))
            using (var two = Edit(second))
            {
                one.WriteByte(42);
                two.WriteByte(42);
                one.Flush(true);
                two.Flush(true);
                var walk = repo.Begin(2, view)!;
                Assert.True(walk.Hit);
                Assert.NotEmpty(walk.Dirty);
                pending = walk.Token;
            }

            string source = Path.Combine(cache, "source");
            string alias = Path.Combine(cache, "alias");
            File.WriteAllText(source, "data");
            Assert.NotEqual(0, CreateHardLinkW(alias, source, 0));
            File.Delete(alias);
            Assert.False(repo.Begin(3, view)!.Hit);
            Assert.False(repo.Publish(2, pending, [2], []));
            Assert.DoesNotContain(events, entry => entry.Kind == "gap");
            Assert.Contains(events, entry => entry.Kind == "invalidate" &&
                entry.Reason == "configuration or rule changed" && entry.DroppedViews == 1);
        }, log: events.Add);
    }

    [Fact]
    public void LateClosesBesideDeletionNeedIndependentParentsAndFileIds()
    {
        static ImportedDirectories Sample(uint reason = 0x80000001, uint other = 7,
            string survivor = "cache")
        {
            var batch = new ImportedDirectories();
            batch.Record(new(2, true), 1, reason, FileAttributes.Archive);
            batch.Record(new(2, true), 3, 0x80000002, FileAttributes.Archive);
            batch.Record(new(6, true), other, DeleteClose, FileAttributes.Archive);
            batch.Record(new(5, true), 6, DeleteClose, FileAttributes.Directory);
            batch.Locate(new(2, true), "late");
            batch.Locate(new(5, true) { DeletedSubtree = true }, survivor);
            return batch;
        }
        static string Resolve(FileWrite file) => file.Parent + "/" + file.Child;
        static bool Confirm(IReadOnlySet<UInt128> members, ReadBudget _) => members.SetEquals([1, 2, 3]);
        var valid = Sample();
        var plan = Assert.NotNull(valid.CheckIndependentCloses(["late"], Resolve, Confirm));
        List<PathChange> paths = [];
        plan.Apply(paths, _ => Assert.Fail("The journal already withdrew the IDs."));
        Assert.Equal(new PathChange[] { new("late/1", ChangeKind.Modified),
            new("late/3", ChangeKind.Modified) }, paths);
        Assert.Null(valid.CheckIndependentCloses(["late", "cache"], Resolve, Confirm));
        Assert.Null(valid.CheckIndependentCloses(["late"], _ => "late/.gitignore", Confirm));
        Assert.Null(valid.CheckIndependentCloses(["late"], Resolve, (_, _) => false));
        foreach (uint reason in new uint[] { 1, 0x80000000, 0x80000102, LinkClose, DeleteClose })
            Assert.Null(Sample(reason).CheckIndependentCloses(["late"], Resolve, Confirm));
        foreach (var batch in new[] { Sample(other: 1), Sample(other: 2), Sample(survivor: "Late") })
            Assert.Null(batch.CheckIndependentCloses(["late"], Resolve, Confirm));
        valid.RejectIncompleteJournal();
        Assert.Null(valid.CheckIndependentCloses(["late"], Resolve, Confirm));
    }
}
