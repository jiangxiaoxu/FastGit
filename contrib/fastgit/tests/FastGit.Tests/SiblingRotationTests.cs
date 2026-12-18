using static FastGit.ChangeKind;
using static FastGit.JournalFence;

namespace FastGit;

public sealed partial class JournalFenceTests
{
    private const string Guard = Root + "/guard", Release = Root + "/release", Backup = Root + "/backup";

    private static (List<Row> Rows, List<PathChange> Paths) SiblingEvents(bool grow = true)
    {
        List<Row> rows = [];
        List<PathChange> paths = [];
        void Create(uint parent, uint child, string path, FileAttributes attributes = Archive)
        {
            rows.Add(new(parent, child, 0x100, attributes));
            if (attributes == Dir) rows.Add(new(parent, child, 0x80000100, Dir));
            else rows.AddRange([new(parent, child, 0x102), new(parent, child, 0x80000102)]);
            paths.Add(new(path, Added));
        }
        void Rename(uint parent, uint child, string from, string to, FileAttributes attributes = Dir)
        {
            rows.AddRange([new(parent, child, 0x1000, attributes), new(parent, child, 0x2000, attributes),
                new(parent, child, 0x80002000, attributes)]);
            paths.AddRange([new(from, RenamedFrom), new(to, RenamedTo)]);
        }
        void Delete(uint parent, uint child, string path, FileAttributes attributes = Archive)
        {
            rows.Add(new(parent, child, Deleted, attributes));
            paths.Add(new(path, Removed));
        }

        Create(1, 10, Guard, Dir);
        Create(10, 11, Guard + "/tmp");
        Rename(10, 11, Guard + "/tmp", Guard + "/owner", Archive);
        Create(1, 13, Staging, Dir);
        Create(13, 14, Staging + "/app");
        if (grow) Create(13, 15, Staging + "/data");
        Rename(1, 3, Current, Backup);
        Rename(1, 13, Staging, Current);
        Delete(3, 4, Backup + "/old");
        if (!grow) Delete(3, 5, Backup + "/other");
        Delete(1, 3, Backup, Dir);
        Rename(1, 10, Guard, Release);
        Delete(10, 11, Release + "/owner");
        Delete(1, 10, Release, Dir);
        return (rows, paths);
    }

    private static DirectoryRotation? RotateSiblings(IEnumerable<Row> rows,
        Func<FileWrite, bool, string?>? resolve = null,
        Func<IReadOnlySet<UInt128>, bool>? confirm = null, TestClock? clock = null)
    {
        var budget = new ReadBudget(clock ?? new TestClock(), largeRead: true);
        budget.Extend(busy: true);
        return RotationBatch(rows).TrySiblingRotation(Root, Id(1), budget,
            resolve ?? ResolveRotation, confirm ?? (_ => true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SiblingRotationVerifiesThePublicationAndKeepsIndependentEdits(bool grow)
    {
        var (rows, paths) = SiblingEvents(grow);
        if (grow)
        {
            // A copy may temporarily be sparse while another writer opens.
            int write = rows.IndexOf(new(13, 14, 0x102));
            rows[write] = new(13, 14, 0x8102, Copying);
            rows[write + 1] = new(13, 14, 0x80008102);
            (rows[write + 1], rows[write + 2]) = (rows[write + 2], rows[write + 1]);
        }
        var members = rows.Select(r => Id(r.Child)).Append(Id(1)).ToHashSet();
        rows.Insert(2, new(90, 91, 1));
        paths.InsertRange(1, [new(Root, Modified), new("Code/edit", Modified)]);
        var original = paths.ToArray();
        HashSet<UInt128> resolved = [];
        var rotation = Assert.IsType<DirectoryRotation>(RotateSiblings(rows, (file, dir) =>
        {
            resolved.Add(file.Child);
            return ResolveRotation(file, dir);
        }, ids => members.SetEquals(ids)));
        Assert.True(resolved.SetEquals(grow ? [Id(13), Id(14), Id(15)] : [Id(13), Id(14)]));
        HashSet<string> unmatched = grow ? [Current] : [];
        bool rules = false;
        Assert.True(rotation.Match(paths, unmatched, ref rules, new() { StructuralParents = ["Code"] }));
        Assert.Empty(unmatched);
        Assert.False(rules);
        Assert.Equal(original, paths.Take(original.Length));
        Assert.Contains(new PathChange(Root, Removed), paths);
        Assert.Contains(new PathChange("Code", Modified), paths);
    }

    [Fact]
    public void SiblingRotationNeedsEveryStructuralRecordAndNotification()
    {
        var (rows, paths) = SiblingEvents();
        var rotation = Assert.IsType<DirectoryRotation>(RotateSiblings(rows));
        bool rules = false;
        for (int i = 0; i < rows.Count; i++)
        {
            if (rows[i].Reason == 0x102) continue;
            var missing = rows.ToList();
            missing.RemoveAt(i);
            var candidate = RotateSiblings(missing);
            Assert.False(candidate != null && candidate.Match([.. paths], [Current], ref rules, default),
                rows[i].ToString());
        }
        for (int i = 0; i < paths.Count; i++)
        {
            var missing = paths.ToList();
            missing.RemoveAt(i);
            Assert.False(rotation.Match(missing, [Current], ref rules, default), paths[i].ToString());
        }
    }

    [Fact]
    public void SiblingRotationRejectsUnrelatedNamesAliasesAndRulesWithinTheParent()
    {
        var (rows, paths) = SiblingEvents(grow: false);
        var rotation = Assert.IsType<DirectoryRotation>(RotateSiblings(rows));
        bool rules = false;
        bool Matches(List<PathChange> changes) => rotation.Match(changes, [Current], ref rules, default);
        Assert.False(rotation.Match([.. paths], [Current, "Code"], ref rules, default));
        Assert.False(rotation.Match([.. paths], [Root + "/Current"], ref rules, default));
        Assert.False(Matches([.. paths, new("Assets", Removed)]));
        Assert.False(Matches([.. paths, new(Root + "/extra", Added)]));
        Assert.False(Matches([.. paths, new(Current + "/.gitignore", Modified)]));
        foreach (var (from, to) in new[]
        {
            (Staging + "/app", Staging + "/other"), (Backup + "/other", Backup + "/OLD"),
            (Backup + "/old", Backup + "/.gitattributes"), (Backup + "/old", Backup + "/sub/old"),
            (Release + "/owner", Guard + "/owner"), (Release + "/owner", Release + "/tmp"),
            (Guard + "/owner", Root + "2/owner"), (Current, Root + "/Current"),
            (Backup, Root + "/GUARD"), (Release, Staging)
        })
            Assert.False(Matches(paths.ConvertAll(p => p with
                { Path = p.Path.Replace(from, to, StringComparison.Ordinal) })), to);
    }

    [Fact]
    public void SiblingRotationRejectsBorrowedIdentitiesAndUnverifiedFiles()
    {
        var (rows, _) = SiblingEvents();
        Assert.Null(RotateSiblings([new(99, 14, 1), .. rows]));
        Assert.Null(RotateSiblings([new(3, 98, 1), .. rows]));
        Assert.Null(RotateSiblings([.. rows, new(99, 1, 0x1000, Dir)]));
        Assert.Null(RotateSiblings([.. rows, new(10, 12, Deleted)]));
        Assert.Null(RotateSiblings(rows.Select(r => r.Child == 4 ? r with { Child = 11 } : r)));
        Assert.Null(RotateSiblings(rows.Select(r => r.Child == 15 ? r with { Child = 14 } : r)));
        Assert.Null(RotateSiblings(rows.Select(r => r.Child == 11 && r.Reason == 0x2000
            ? r with { Parent = 99 } : r)));
        var write = new Row(13, 14, 0x102);
        foreach (var bad in new[]
        {
            write with { Source = 1 }, write with { Extended = false }, write with { Reason = 0x10102 },
            write with { Attributes = Dir }, write with { Attributes = FileAttributes.ReparsePoint }
        })
            Assert.Null(RotateSiblings(rows.Select(r => r == write ? bad : r)));
        foreach (var missing in new[] { Id(13), Id(14), Id(15) })
            Assert.Null(RotateSiblings(rows, (file, dir) =>
                file.Child == missing ? null : ResolveRotation(file, dir)));
        foreach (string name in new[] { "/APP", "/sub/data", "/.gitignore" })
            Assert.Null(RotateSiblings(rows, (file, dir) =>
                file.Child == Id(15) ? Current + name : ResolveRotation(file, dir)));
    }

    [Fact]
    public void SiblingRotationHonorsGapsAnchorsAndTheJournalSuffix()
    {
        var (rows, _) = SiblingEvents();
        var batch = RotationBatch(rows);
        batch.RejectIncompleteJournal();
        Assert.Null(batch.TrySiblingRotation(Root, Id(1), new(new TestClock()), ResolveRotation, _ => true));
        Assert.Null(RotateSiblings(rows, confirm: ids => !ids.Overlaps([Id(11)])));
        var start = new Watermark(7, 0, 100);
        var end = start with { Next = 200 };
        var page = ChildPage(200, 3, Id(90), Id(3), 1, false);
        Assert.Null(RotateSiblings(rows, confirm: ids =>
            CheckRotationSuffix(start, end, new(new TestClock()), ids,
                _ => page, () => end with { Next = 300 })));
        var clock = new TestClock();
        Assert.Null(RotateSiblings(rows, confirm: _ =>
        {
            clock.Milliseconds = 40;
            return true;
        }, clock: clock));
    }
}
