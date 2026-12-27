using static System.Buffers.Binary.BinaryPrimitives;
using static FastGit.ChangeKind;
using static FastGit.JournalFence;

namespace FastGit;

public sealed partial class JournalFenceTests
{
    private const string Root = "Assets/Cache", Staging = Root + "/build", Current = Root + "/current";
    private const string Original = Staging + "/run1/old";
    private const FileAttributes Dir = FileAttributes.Directory, Archive = FileAttributes.Archive;
    private const FileAttributes Copying = Archive | FileAttributes.SparseFile;
    private const uint Deleted = 0x80000200;
    private static UInt128 Id(uint n) => (UInt128)n << 80;
    private readonly record struct Row(uint Parent, uint Child, uint Reason,
        FileAttributes Attributes = Archive, uint Source = 0, bool Extended = true);

    private static List<Row> RotationRecords(int rounds = 1)
    {
        List<Row> rows = [];
        void Create(uint parent, uint child, FileAttributes attributes)
        {
            rows.Add(new(parent, child, 0x100, attributes));
            if (attributes == Dir) rows.Add(new(parent, child, 0x80000100, Dir));
            else
            {
                rows.Add(new(parent, child, 0x102));
                rows.Add(new(parent, child, 0x80000102));
            }
        }
        void Move(uint child, uint from, uint to, FileAttributes attributes)
        {
            rows.Add(new(from, child, 0x1000, attributes));
            rows.Add(new(to, child, 0x2000, attributes));
            rows.Add(new(to, child, 0x80002000, attributes));
        }

        // Root (1) and build (2) survive. Each new current becomes
        // the old one in the next round, keeping its original file IDs.
        uint current = 3;
        for (uint i = 1; i <= rounds; i++)
        {
            uint stage = 10 * i, obj = stage + 1, temp = stage + 2, next = stage + 3;
            Create(2, stage, Dir);
            Create(stage, obj, Dir);
            Create(obj, temp, Archive);
            Move(temp, obj, obj, Archive);
            Create(stage, next, Dir);
            rows.AddRange([
                new(next, next + 1, 0x100), new(next, next + 1, 0x8100, Copying),
                new(next, next + 1, 0x8102, Copying), new(next, next + 1, 0x8103, Copying),
                new(next, next + 1, 0x80008103)
            ]);
            Create(next, next + 2, Archive);
            Move(current, 1, stage, Dir);
            Move(next, stage, 1, Dir);
            rows.AddRange([
                new(obj, temp, Deleted), new(stage, obj, Deleted, Dir),
                new(current, current + 1, Deleted), new(current, current + 2, Deleted),
                new(stage, current, Deleted, Dir), new(2, stage, Deleted, Dir)
            ]);
            current = next;
        }
        return rows;
    }

    private static string? ResolveRotation(FileWrite file, bool directory)
    {
        foreach (uint n in new uint[] { 13, 23 })
        {
            if (directory && file == new FileWrite(Root, Id(n), Id(1), true)) return Current;
            if (directory || !file.Extended || file.Parent != Current || file.ParentId != Id(n))
                continue;
            if (file.Child == Id(n + 1)) return Current + "/app";
            if (file.Child == Id(n + 2)) return Current + "/data";
        }
        return null;
    }

    private static ImportedDirectories RotationBatch(IEnumerable<Row> rows)
    {
        var batch = new ImportedDirectories();
        batch.Begin();
        foreach (var row in rows)
            batch.Record(new(Id(row.Parent), row.Extended), Id(row.Child), row.Reason,
                row.Attributes, row.Source);
        return batch;
    }

    // Supply the physical facts independently of the journal. Removing or
    // corrupting a record must not alter which parents and files survived.
    private sealed record RotationTree((uint Number, string? Path, bool Folded)[] Parents,
        uint[] Gone, bool Probe = false)
    {
        internal Func<FileWrite, bool, string?> Resolve { get; init; } = ResolveRotation;

        internal ImportedDirectories.BoundaryPlan? Check(IEnumerable<Row> rows,
            IReadOnlyList<PathChange>? paths = null, HashSet<string>? unmatched = null,
            Func<IReadOnlySet<UInt128>, bool>? confirm = null, TestClock? clock = null,
            UInt128 denied = default, bool gap = false)
        {
            var records = rows.ToList();
            var batch = RotationBatch(records);
            var removed = Gone.Select(Id).ToHashSet();
            var live = new Dictionary<UInt128, string?>();
            if (Probe)
            {
                foreach (var e in TransientRootProbeTests.Journal)
                {
                    batch.Record(e.Parent, e.Child, e.Reason, e.Attributes);
                    if (e.Reason == Deleted) removed.Add(e.Child);
                }
                batch.Locate(new(1, true) { DeletedSubtree = true }, "");
                live.Add(1, "");
            }
            foreach (var (number, path, folded) in Parents)
            {
                batch.Locate(new(Id(number), true) { DeletedSubtree = folded }, path);
                live.Add(Id(number), path);
            }
            foreach (uint id in records.Select(r => r.Parent).Where(p => p is 90 or 99).Distinct())
                batch.Locate(new(Id(id), true), null);
            if (gap) batch.RejectIncompleteJournal();

            var budget = new ReadBudget(clock ?? new TestClock(), largeRead: true);
            budget.Extend(busy: true);
            return batch.CheckBoundaries(unmatched ?? [], true,
                (file, dir) => file.Child == denied ? null : Resolve(file, dir),
                new(id => id != denied && removed.Contains(id),
                    file => file.ParentId != denied && live.GetValueOrDefault(file.ParentId) == file.Parent,
                    _ => false, (ids, _) => confirm?.Invoke(ids) ?? true),
                budget, new(paths ?? [], name => name == "Probe"));
        }

        internal void CheckOmissions(List<Row> rows, List<PathChange> paths,
            HashSet<string>? unmatched = null)
        {
            for (int i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                var missing = rows.ToList();
                missing.RemoveAt(i);
                // A cumulative close still contains CREATE and DATA. An
                // untouched pre-existing leaf may have no journal record
                // in this read. Neither can repair an incomplete rename.
                if (row.Reason is 0x100 or 0x102 or 0x103 ||
                    row.Reason == Deleted && row.Attributes == Archive &&
                    missing.All(r => r.Child != row.Child))
                    Revoke(missing, paths, unmatched);
                else
                    Assert.True(Check(missing, paths, unmatched) == null, row.ToString());
            }
            for (int i = 0; i < paths.Count; i++)
            {
                var missing = paths.ToList();
                missing.RemoveAt(i);
                Revoke(rows, missing, unmatched);
            }
        }

        internal List<PathChange> Revoke(IEnumerable<Row> rows, IReadOnlyList<PathChange> paths,
            HashSet<string>? unmatched = null, string scope = Root,
            Func<IReadOnlySet<UInt128>, bool>? confirm = null)
        {
            var plan = Assert.NotNull(Check(rows, paths, unmatched, confirm));
            Assert.Equal(Probe, plan.RootChanged);
            Assert.Equal(new PathChange(scope, Removed), Assert.Single(plan.Scopes));
            var changes = paths.ToList();
            plan.Apply(changes, _ => Assert.Fail("Unexpected unobserved file"));
            Assert.Equal(paths.Append(new(scope, Removed)), changes);
            return changes;
        }
    }

    private static RotationTree StagedTree(int rounds = 1) => new(
        [(1, Root, false), (2, Staging, true), ((uint)(10 * rounds + 3), Current, false)],
        rounds == 1 ? [3, 4, 5, 10, 11, 12] : [3, 4, 5, 10, 11, 12, 13, 14, 15, 20, 21, 22]);

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void DirectoryRotationVerifiesTheSurvivingTreeAndEveryFormerIdentity(int rounds)
    {
        var rows = RotationRecords(rounds);
        var members = rows.SelectMany(r => new[] { Id(r.Parent), Id(r.Child) }).ToHashSet();
        HashSet<UInt128> resolved = [];
        var tree = StagedTree(rounds) with
        {
            Resolve = (file, dir) =>
            {
                resolved.Add(file.Child);
                return ResolveRotation(file, dir);
            }
        };
        tree.Revoke(rows, RotationPaths(rounds), [Current], confirm: members.SetEquals);
        uint current = (uint)rounds * 10 + 3;
        Assert.True(resolved.SetEquals([Id(current), Id(current + 1), Id(current + 2)]));
        // Independent failures of a parent lookup, a live child reopen, or
        // physical absence must each veto the entire plan.
        foreach (var missing in members)
            Assert.Null(tree.Check(rows, denied: missing));
        Assert.Null(tree.Check(rows, confirm: _ => false));
    }

    [Fact]
    public void DirectoryRotationNeedsEveryRenameStepAndTheSameParents()
    {
        var tree = StagedTree(2);
        var rows = RotationRecords(2);
        for (int i = 0; i < rows.Count; i++)
        {
            if ((rows[i].Reason & 0x3000) == 0) continue;
            var missing = rows.ToList();
            missing.RemoveAt(i);
            Assert.Null(tree.Check(missing));
            var outside = rows.ToList();
            outside[i] = outside[i] with { Parent = 99 };
            Assert.Null(tree.Check(outside));
        }
        // Even a complete rename must stay under the same tree in both directions.
        foreach (uint child in new uint[] { 3, 13 })
            Assert.Null(tree.Check(rows.Select(r => r.Parent == 10 && r.Child == child
                ? r with { Parent = 99 } : r)));
        int split = rows.FindIndex(r => r.Child == 20);
        for (int i = split; i < rows.Count; i++)
            if (rows[i].Child == 13) rows[i] = rows[i] with { Child = 99 };
        Assert.Null(tree.Check(rows));
    }

    [Theory]
    [InlineData(0x10000u)]
    [InlineData(0x800u)]
    [InlineData(0x100000u)]
    [InlineData(0x102u, FileAttributes.ReparsePoint)]
    [InlineData(0x102u, FileAttributes.Device)]
    [InlineData(0x102u, Archive, 1u)]
    [InlineData(0x102u, Archive, 0u, false)]
    public void DirectoryRotationRejectsUnsafeRecordsBeforeAnOrdinaryClose(
        uint reason, FileAttributes attributes = Archive, uint source = 0, bool extended = true)
    {
        var rows = RotationRecords();
        rows.Insert(rows.FindIndex(r => r.Child == 15 && r.Reason == 0x102),
            new(13, 15, reason, attributes, source, extended));
        Assert.Null(StagedTree().Check(rows));
    }

    [Fact]
    public void DirectoryRotationCannotBorrowAnOutsideIdentityOrReuseADeletedOne()
    {
        var rows = RotationRecords();
        var tree = StagedTree();
        Assert.Null(tree.Check([new(99, 14, 1), .. rows]));
        Assert.Null(tree.Check([new(0, 91, Deleted), .. rows]));
        Assert.Null(tree.Check([.. rows, new(99, 1, 0x1000, Dir)]));
        Assert.Null(tree.Check([.. rows, new(99, 4, 0x100)]));
        Assert.Null(StagedTree(2).Check(RotationRecords(2).Select(r =>
            r.Child == 22 ? r with { Child = 12 } : r)));
        Assert.Null(tree.Check(rows.Where(r => r.Child != 12 || r.Reason != Deleted)));
        Assert.Null(tree.Check(rows.Where(r => r.Child != 14 || r.Reason != 0x80008103)));
        foreach (var (id, name) in new[]
        {
            (15u, Current + "/APP"), (14u, Current + "/.gitignore"), (13u, Root + "/BUILD")
        })
        {
            var alias = tree with
            {
                Resolve = (file, dir) => file.Child == Id(id) ? name : ResolveRotation(file, dir)
            };
            Assert.Null(alias.Check(rows));
        }
        Row[] extra = [.. rows, new(2, 30, 0x100, Dir), new(2, 30, 0x80000100, Dir),
            new(2, 30, Deleted, Dir)];
        Assert.Null(tree.Check(extra));
        (tree with { Gone = [.. tree.Gone, 30] }).Revoke(extra, RotationPaths());
    }

    [Fact]
    public void DirectoryRotationCannotRecoverFromAGapOrRestartTheClock()
    {
        var rows = RotationRecords();
        var tree = StagedTree();
        var clock = new TestClock();
        var unanchored = tree with
        {
            Parents = [(1, "", false), (2, Staging, true), (13, Current, false)],
            Resolve = (_, _) => throw new InvalidOperationException()
        };
        Assert.Null(unanchored.Check(rows));
        Assert.Null(tree.Check(rows, gap: true));
        var slow = tree with
        {
            Resolve = (file, dir) =>
            {
                if (!dir) clock.Milliseconds = 1001;
                return ResolveRotation(file, dir);
            }
        };
        Assert.Null(slow.Check(rows, clock: clock));
        Assert.Null(tree.Check(rows, clock: clock, confirm: _ =>
        {
            clock.Milliseconds += 1001;
            return true;
        }));
        // Account for both the live reopen and the suffix on the same clock.
        clock.Milliseconds = 0;
        var delayed = tree with
        {
            Resolve = (file, dir) =>
            {
                if (!dir) clock.Milliseconds = 35;
                return ResolveRotation(file, dir);
            }
        };
        Assert.NotNull(delayed.Check(rows, clock: clock));
        clock.Milliseconds = 0;
        Assert.Null(delayed.Check(rows, clock: clock, confirm: _ =>
        {
            clock.Milliseconds += 35;
            return true;
        }));
    }

    private static List<PathChange> RotationPaths(int rounds = 1)
    {
        List<PathChange> paths =
            [new(Root, Modified), new(Current, Modified), new("Code/edited", Modified),
             new(Root + "2/log", Added)];
        for (int i = 1; i <= rounds; i++)
        {
            string stage = Staging + "/run" + i;
            paths.AddRange([
                new(stage, Added), new(stage + "/obj", Added),
                new(stage + "/obj/tmp", Added), new(stage + "/obj/tmp", RenamedFrom),
                new(stage + "/obj/out", RenamedTo), new(stage + "/new", Added),
                new(stage + "/new/app", Added), new(stage + "/new/data", Added),
                new(Current, Removed), new(stage + "/old", Added),
                new(stage + "/new", Removed), new(Current, Added),
                new(stage + "/obj/out", Removed), new(stage + "/obj", Removed),
                new(stage + "/old/app", Removed), new(stage + "/old/data", Removed),
                new(stage + "/old", Removed), new(stage, Removed)
            ]);
            if (i == 1) paths.Add(new(Staging, Modified));
        }
        return paths;
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void DirectoryRotationPreservesUnrelatedChangesAndRelistsStructuralParents(int rounds)
    {
        var rows = RotationRecords(rounds);
        var tree = StagedTree(rounds);
        var paths = RotationPaths(rounds);
        // A notification that disagrees with the surviving file name
        // still invalidates both names underneath the proven parent.
        var mismatch = paths.ToList();
        mismatch[mismatch.IndexOf(new(Staging + "/run1/new/data", Added))] =
            new(Staging + "/run1/new/draft", Added);
        tree.Revoke(rows, mismatch, [Current]);
        var changes = tree.Revoke(rows, paths, [Current]);
        Assert.False(Observation.RelistParents(changes, ["Code"]));
        Assert.Contains(new PathChange("Code", Modified), changes);
        Assert.True(Observation.RelistParents(changes, [""]));
    }

    [Fact]
    public void DirectoryRotationCoversCoalescedAndReorderedNotificationsWithinTheParent()
    {
        var tree = StagedTree(2);
        var rows = RotationRecords(2);
        var paths = RotationPaths(2);
        void Revoke(List<PathChange> changes) => tree.Revoke(rows, changes, [Current]);
        Revoke([]);
        Assert.Null(tree.Check(rows, paths, [Current, "Code"]));
        Assert.Null(tree.Check(rows, paths, [Root + "/Current"]));
        for (int i = 0; i < paths.Count; i++)
        {
            var item = paths[i];
            if (item.Kind == Modified || !item.Path.StartsWith(Root + "/", StringComparison.Ordinal))
                continue;
            var missing = paths.ToList();
            missing.RemoveAt(i);
            Revoke(missing);
        }
        int end = paths.IndexOf(new(Staging + "/run1", Removed));
        int next = paths.IndexOf(new(Staging + "/run2", Added));
        (paths[end], paths[next]) = (paths[next], paths[end]);
        Revoke(paths);

        paths = RotationPaths(2);
        int target = paths.FindIndex(p => p.Kind == RenamedTo);
        paths[target] = new(Root + "2/out", RenamedTo);
        Revoke(paths);
        paths[target] = new(Staging + "/run1/new/out", RenamedTo);
        Revoke(paths);
        Revoke(RotationPaths(2).ConvertAll(p =>
            p with { Path = p.Path.Replace("/run2", "/run1", StringComparison.Ordinal) }));
    }

    [Theory]
    [InlineData("Assets", (int)Removed)]
    [InlineData(Root, (int)Added)]
    [InlineData("Assets/cache/current", (int)Modified)]
    [InlineData(Staging + "/run1/late", (int)Added)]
    [InlineData(Current + "/.gitignore", (int)Modified)]
    public void DirectoryRotationKeepsAncestorChangesAliasesAndRuleEdits(string path, int kind)
    {
        StagedTree().Revoke(RotationRecords(), [.. RotationPaths(), new(path, (ChangeKind)kind)], [Current]);
    }

    [Fact]
    public void DirectoryRotationRetainsEveryRuleNotificationAcrossBothRounds()
    {
        var tree = StagedTree(2);
        var rows = RotationRecords(2);
        void Revoke(List<PathChange> changes) => tree.Revoke(rows, changes, [Current]);
        var paths = RotationPaths(2);
        int slot = paths.IndexOf(new(Original + "/app", Removed));
        var rule = new PathChange(Original + "/.gitignore", Removed);
        paths[slot] = rule;
        Revoke(paths);
        Revoke([.. paths, new(rule.Path, Modified)]);
        Revoke(paths.ConvertAll(item => item.Path == Staging + "/run1/obj/tmp"
            ? item with { Path = Staging + "/run1/obj/.gitignore" } : item));
        foreach (string name in new[] { Original + "/.GITIGNORE", Original + "/.gitattributes",
            Original + "/sub/.gitignore", Staging + "/run1/Old/.gitignore",
            Staging + "/run1/new/.gitignore", Current + "/.gitignore" })
        {
            var other = paths.ToList();
            other[slot] = new(name, Removed);
            Revoke(other);
        }

        var duplicate = paths.ToList();
        duplicate[slot + 1] = rule;
        Revoke(duplicate);
        var swapped = paths.ToList();
        int temp = paths.IndexOf(new(Staging + "/run1/obj/out", Removed));
        (swapped[slot], swapped[temp]) = (swapped[temp], swapped[slot]);
        Revoke(swapped);
        paths[paths.IndexOf(new(Staging + "/run2/old/app", Removed))] =
            new(Staging + "/run2/old/.gitignore", Removed);
        Revoke(paths);
    }

    [Fact]
    public void DirectoryRotationCoversIgnoreRuleRetiredBeforeInstallation()
    {
        var rows = RotationRecords();
        var leaf = new Row(3, 4, Deleted);
        rows.Remove(leaf);
        rows.Insert(rows.IndexOf(new(10, 13, 0x1000, Dir)), leaf);
        var paths = RotationPaths();
        paths.Remove(new(Original + "/app", Removed));
        int install = paths.IndexOf(new(Staging + "/run1/new", Removed));
        paths.Insert(install, new(Original + "/.gitignore", Removed));
        StagedTree().Revoke(rows, paths, [Current]);
        paths[install] = new(Original + "/app", Removed);
        StagedTree().Revoke(rows, paths, [Current]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DirectoryRotationRevokesCaseAliasesAndLateFillsButSparesPrefixNeighbors(bool rule)
    {
        string[] names = [rule ? Current + "/.gitignore" : Root + "/stale",
            Root + "2/keep", "Assets/cache/alias", "Code/edited"];
        var index = GitIndex.Parse(IndexFixture.Create(2,
            names.Select(name => IndexFixture.Entry(name)).ToArray()));
        var cache = new TrackedCache(index);
        var records = new byte[20 * names.Length];
        for (int i = 0; i < names.Length; i++)
        {
            WriteInt32LittleEndian(records.AsSpan(20 * i), i);
            WriteUInt128LittleEndian(records.AsSpan(20 * i + 4), Id((uint)i + 100));
        }
        Assert.True(cache.Apply(records, []));
        Assert.Equal(4, cache.Count);
        var fills = new CacheFills();
        var stat = fills.Begin(1, CacheKind.Tracked, "stat", false);
        var walk = fills.Begin(1, CacheKind.Directory, "all", false);
        var paths = RotationPaths();
        if (rule)
            paths[paths.IndexOf(new(Original + "/app", Removed))] = new(Original + "/.gitignore", Removed);
        paths = StagedTree().Revoke(RotationRecords(), paths, [Current]);
        cache.Invalidate(paths);
        fills.Observe(paths);
        Assert.Equal(new byte[] { 2 }, cache.Bitmap());
        Assert.NotNull(fills.Take(1, stat, out var ids, out var delta));
        Assert.True(cache.Apply(records, ids, delta));
        Assert.Equal(new byte[] { 2 }, cache.Bitmap());
        Assert.NotNull(fills.Take(1, walk, out _, out var concurrent));
        var directories = new DirectoryCache();
        Assert.True(directories.Put("all", [1], concurrent));
        Assert.NotNull(directories.Get("all", out var dirty));
        Assert.Contains(Root, System.Text.Encoding.UTF8.GetString(dirty).Split('\0'));
    }

    [Theory]
    [InlineData(90u, 91u, 1u, false, true)]
    [InlineData(4u, 91u, 1u, false, false)] // A deleted leaf reappears outside the tree.
    [InlineData(90u, 3u, 1u, false, false)] // The retired directory is a parent again.
    [InlineData(90u, 0u, Deleted, false, false)]
    [InlineData(0u, 91u, 1u, false, false)]
    [InlineData(90u, 91u, 0x1000u, true, false)]
    [InlineData(90u, 91u, 0x2000u, true, false)]
    [InlineData(90u, 91u, 0x800u, true, false)]
    [InlineData(90u, 91u, 0x10000u, true, false)]
    [InlineData(90u, 91u, 0x100000u, true, false)]
    public void DirectoryRotationSuffixCanVetoAnOtherwiseVerifiedSwap(
        uint child, uint parent, uint reason, bool directory, bool accepted)
    {
        var start = new Watermark(7, 0, 100);
        var end = start with { Next = 200 };
        var page = ChildPage(200, 3, Id(child), Id(parent), reason, directory);
        Assert.Equal(accepted, StagedTree().Check(RotationRecords(), confirm: members =>
            CheckRotationSuffix(start, end, new(new TestClock()), members,
                _ => page, () => end with { Next = 300 })) != null);
    }

    [Fact]
    public void DirectoryRotationSuffixOnlyConfirmsTheQueriedInterval()
    {
        var start = new Watermark(7, 0, 100);
        var end = start with { Next = 200 };
        var mark = start with { Next = 700 };
        var final = start with { Next = 800 };
        var members = new HashSet<UInt128> { Id(1) };
        bool Check(Watermark? first, Watermark? last, bool expire = false)
        {
            var clock = new TestClock();
            int queries = 0;
            return CheckRotationSuffix(start, end, new(clock), members, position =>
            {
                Assert.InRange(position, end.Next, mark.Next - 1);
                var page = ChildPage(position, 3, Id(90), Id(91), 1, false);
                if (position + 100 != mark.Next) return page;
                // A conflicting record at the upper bound belongs to the next drain.
                var late = ChildPage(mark.Next, 3, Id(1), Id(91), 1, false);
                byte[] combined = [.. page, .. late.AsSpan(8)];
                WriteInt64LittleEndian(combined, final.Next);
                return combined;
            }, () =>
            {
                if (++queries == 1) return first;
                if (expire) clock.Milliseconds = 12;
                return last;
            });
        }

        Assert.True(Check(end, null));
        Assert.True(Check(mark, final));
        Assert.False(Check(null, final));
        Assert.False(Check(mark, null));
        Assert.False(Check(mark with { First = 101 }, final));
        Assert.False(Check(mark, final with { First = 101 }));
        Assert.False(Check(mark, final with { Journal = 8 }));
        Assert.False(Check(mark, end));
        Assert.False(Check(mark, final, expire: true));
    }
}
