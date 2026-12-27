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

    private static RotationTree SiblingTree(bool grow = true) => new(
        [(1, Root, true), (13, Current, false)], grow ? [3, 4, 10, 11] : [3, 4, 5, 10, 11]);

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
        HashSet<UInt128> resolved = [];
        var tree = SiblingTree(grow) with
        {
            Resolve = (file, dir) =>
            {
                resolved.Add(file.Child);
                return ResolveRotation(file, dir);
            }
        };
        var changes = tree.Revoke(rows, paths, grow ? [Current] : [], confirm: members.SetEquals);
        Assert.True(resolved.SetEquals(grow ? [Id(13), Id(14), Id(15)] : [Id(13), Id(14)]));
        Assert.False(Observation.RelistParents(changes, ["Code"]));
        Assert.Contains(new PathChange("Code", Modified), changes);
        foreach (var id in members)
            Assert.Null(tree.Check(rows, paths, denied: id));
    }

    [Fact]
    public void SiblingRotationRequiresCompleteRenamesButAllowsCoalescedNotifications()
    {
        var (rows, paths) = SiblingEvents();
        SiblingTree().CheckOmissions(rows, paths, [Current]);
    }

    [Fact]
    public void SiblingRotationKeepsUnrelatedNamesAliasesAndRulesWithinTheParent()
    {
        var (rows, paths) = SiblingEvents(grow: false);
        var tree = SiblingTree(grow: false);
        void Revoke(List<PathChange> changes) => tree.Revoke(rows, changes, [Current]);
        Assert.Null(tree.Check(rows, paths, [Current, "Code"]));
        Assert.Null(tree.Check(rows, paths, [Root + "/Current"]));
        Revoke([.. paths, new("Assets", Removed)]);
        Revoke([.. paths, new(Root + "/extra", Added)]);
        Revoke([.. paths, new(Current + "/.gitignore", Modified)]);
        foreach (var (from, to) in new[]
        {
            (Staging + "/app", Staging + "/other"), (Backup + "/other", Backup + "/OLD"),
            (Backup + "/old", Backup + "/.gitattributes"), (Backup + "/old", Backup + "/sub/old"),
            (Release + "/owner", Guard + "/owner"), (Release + "/owner", Release + "/tmp"),
            (Guard + "/owner", Root + "2/owner"), (Current, Root + "/Current"),
            (Backup, Root + "/GUARD"), (Release, Staging)
        })
            Revoke(paths.ConvertAll(p => p with
                { Path = p.Path.Replace(from, to, StringComparison.Ordinal) }));
    }

    [Fact]
    public void SiblingRotationRejectsBorrowedIdentitiesAndUnverifiedFiles()
    {
        var (rows, _) = SiblingEvents();
        var tree = SiblingTree();
        Assert.Null(tree.Check([new(99, 14, 1), .. rows]));
        Assert.Null(tree.Check([new(3, 98, 1), .. rows]));
        Assert.Null(tree.Check([.. rows, new(99, 1, 0x1000, Dir)]));
        Assert.Null(tree.Check([.. rows, new(10, 12, Deleted)]));
        Assert.Null(tree.Check(rows.Select(r => r.Child == 4 ? r with { Child = 11 } : r)));
        Assert.Null(tree.Check(rows.Select(r => r.Child == 15 ? r with { Child = 14 } : r)));
        Assert.Null(tree.Check(rows.Select(r => r.Child == 11 && r.Reason == 0x2000
            ? r with { Parent = 99 } : r)));
        var write = new Row(13, 14, 0x102);
        foreach (var bad in new[]
        {
            write with { Source = 1 }, write with { Extended = false }, write with { Reason = 0x10102 },
            write with { Attributes = Dir }, write with { Attributes = FileAttributes.ReparsePoint }
        })
            Assert.Null(tree.Check(rows.Select(r => r == write ? bad : r)));
        foreach (string name in new[] { "/APP", "/sub/data", "/.gitignore" })
        {
            var alias = tree with
            {
                Resolve = (file, dir) => file.Child == Id(15) ? Current + name : ResolveRotation(file, dir)
            };
            Assert.Null(alias.Check(rows));
        }
    }

    [Fact]
    public void SiblingRotationHonorsGapsAnchorsAndTheJournalSuffix()
    {
        var (rows, _) = SiblingEvents();
        var tree = SiblingTree();
        Assert.Null(tree.Check(rows, gap: true));
        Assert.Null(tree.Check(rows, confirm: ids => !ids.Overlaps([Id(11)])));
        var start = new Watermark(7, 0, 100);
        var end = start with { Next = 200 };
        var page = ChildPage(200, 3, Id(90), Id(3), 1, false);
        Assert.Null(tree.Check(rows, confirm: ids =>
            CheckRotationSuffix(start, end, new(new TestClock()), ids,
                _ => page, () => end with { Next = 300 })));
        var clock = new TestClock();
        Assert.Null(tree.Check(rows, confirm: _ =>
        {
            clock.Milliseconds = 1001;
            return true;
        }, clock: clock));
    }
}
