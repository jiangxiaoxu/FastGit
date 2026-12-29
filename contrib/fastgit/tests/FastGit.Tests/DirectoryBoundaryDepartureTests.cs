using static FastGit.ImportedDirectories;
using static FastGit.IndexFixture;
using static FastGit.JournalFence;

namespace FastGit;

public sealed partial class JournalFenceTests
{
    [Fact]
    public void DirectoryBoundaryRequiresOneMoveFromANewDirectoryToItsStableParent()
    {
        BoundaryRecord[] rows =
        [
            new(2, 6, 0x100, Dir), new(2, 6, 0x80000100, Dir),
            new(6, 7, 0x100), new(6, 7, 0x102), new(6, 7, 0x80000102),
            new(6, 7, 0x1000), new(2, 7, 0x2000), new(2, 7, 0x80002000),
            new(2, 6, DeleteClose, Dir)
        ];
        static BoundaryPlan? Check(BoundaryRecord[] entries) =>
            ReplacementBatch(entries).CheckBoundaries([], true, BoundaryName, BoundaryChecks);
        var batch = ReplacementBatch(rows);
        var checks = BoundaryChecks with
        {
            Gone = id => id == 6 || id == 12 || id == 13,
            Confirm = (ids, _) => ids.SetEquals([2, 6, 7, 12, 13])
        };
        var plan = Assert.NotNull(batch.CheckBoundaries([], true, BoundaryName, checks));
        Assert.Equal(new PathChange("dest", ChangeKind.Removed), Assert.Single(plan.Scopes));
        for (int i = 0; i < rows.Length; i++)
            Assert.Null(Check([.. rows[..i], .. rows[(i + 1)..]]));
        Assert.Null(Check([.. rows[..6], new(1, 7, 0x2000), new(1, 7, 0x80002000), rows[^1]]));
        Assert.Null(Check([new(4, 7, 0x80000002), .. rows]));
        Assert.Null(Check([.. rows, new(2, 7, DeleteClose)]));
        Assert.Null(Check([new(1, 2, 0x100, Dir), new(1, 2, 0x80000100, Dir), .. rows]));
        Assert.Null(batch.CheckBoundaries([], true, (_, _) => null, checks));
        Assert.Null(batch.CheckBoundaries([], true, BoundaryName, checks with { Gone = id => id != 6 }));
        Assert.Null(batch.CheckBoundaries([], true, BoundaryName, checks with { Confirm = (_, _) => false }));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(64)]
    public void DirectoryBoundaryCombinesDeparturesWithLocalReplacementsAndWriters(int pageSize)
    {
        // Fold an old tree, export one new file, replace a local sibling
        // and repopulate the deleted name. The database and log stay open.
        Row[] rows =
        [
            new(11, 12, Deleted), new(10, 11, Deleted, Dir),
            new(30, 31, 1), new(30, 32, 0x100), new(30, 33, 0x100), new(30, 33, 0x102),
            .. Written(10, 13), new(20, 22, Deleted), .. Renamed(10, 20, 13),
            .. Written(10, 41), new(40, 42, Deleted), .. Renamed(10, 40, 41),
            new(10, 14, 0x100, Dir), new(10, 14, 0x80000100, Dir), .. Written(14, 15)
        ];
        var cache = new ReplayCache(GitIndex.Parse(Create(2, [
            Entry("Saved/db/item"), Entry("Saved/old"), Entry("alias/create"),
            Entry("alias/delete"), Entry("alias/export"), Entry("alias/write"), Entry("keep")
        ])), SeedReplay(81, 82, 32, 12, 13, 31, 86));
        var budget = new ReadBudget(new TestClock(), largeRead: true);
        budget.Extend(busy: true);
        var batch = new ImportedDirectories();
        var start = new Watermark(1, 100, 100);
        var end = start with { Next = start.Next + rows.Length };
        var parents = ReadReplay(rows, start.Next, pageSize, ref budget, cache.Observe, batch,
            out var closing);
        Assert.Null(closing);
        byte byId = cache.Bits;
        foreach (var parent in parents)
            batch.Locate(parent, (uint)(parent.Value >> 80) switch
            {
                10 => "Saved", 14 => "Saved/new", 20 => null, 30 => "Saved/db", 40 => "Saved/config",
                _ => throw new InvalidOperationException()
            });
        string? Resolve(FileWrite file, bool directory) => directory ? "Saved/new" :
            file.Child == Id(13) ? null : BoundaryName(file, false);
        var expected = new uint[] { 10, 11, 12, 13, 14, 15, 20, 30, 31, 32, 33, 40, 41, 42 };
        BoundaryPlan? Check(Row suffix) => batch.CheckBoundaries([], true, Resolve, BoundaryChecks with
        {
            Gone = id => id == Id(11) || id == Id(12) || id == Id(42),
            Confirm = (ids, deadline) => ids.SetEquals(expected.Select(Id)) &&
                CheckRotationSuffix(start, end, deadline, ids, at => ReplayPage(at, [suffix]),
                    () => end with { Next = end.Next + 1 })
        }, budget, departed: (parent, child) => parent == Id(20) && child == Id(13));

        var plan = Assert.NotNull(Check(new(90, 91, 1)));
        Assert.Equal(new PathChange("Saved", ChangeKind.Removed), Assert.Single(plan.Scopes));
        Assert.Equal(Id(32), Assert.Single(plan.Unseen));
        List<PathChange> paths = [new("Saved/old", ChangeKind.Removed)];
        plan.Apply(paths, cache.Observe);
        Assert.Equal(new ReplayResult("scoped", 0b1000111, 0b1000000, 0b1000000),
            cache.Finish("scoped", paths, byId));
        foreach (var suffix in new Row[]
        {
            new(20, 90, 1), new(90, 20, 0x100, Dir), new(90, 13, 1), new(10, 90, 1),
            new(30, 31, 0x80000000), new(30, 32, 0x80000100), new(90, 91, 0x1000, Dir)
        })
        {
            Assert.Null(Check(suffix));
            Assert.Equal(GapDetailCode.BoundarySuffix, batch.BoundaryFailure);
        }
    }

    [Fact]
    public void DirectoryBoundaryRequiresOneCompleteDepartureToAStableExteriorParent()
    {
        BoundaryRecord[] transfer =
        [
            new(2, 7, 0x100), new(2, 7, 0x102), new(2, 7, 0x80000102),
            new(2, 7, 0x1000), new(4, 7, 0x2000), new(4, 7, 0x80002000)
        ];
        static BoundaryPlan? Check(BoundaryRecord[] rows, bool live = true) =>
            ReplacementBatch(rows).CheckBoundaries([], true, BoundaryName, BoundaryChecks,
                departed: (parent, child) => live && parent == 4 && child == 7);

        Assert.NotNull(Check(transfer));
        Assert.Null(Check(transfer, live: false));
        Assert.Null(ReplacementBatch(transfer).CheckBoundaries([], true, BoundaryName, BoundaryChecks));
        for (int i = 0; i < transfer.Length; i++)
        {
            Assert.Null(Check([.. transfer[..i], .. transfer[(i + 1)..]]));
            Assert.Null(Check([.. transfer[..i], transfer[i] with { Attributes = Copying },
                .. transfer[(i + 1)..]]));
        }
        foreach (var row in new BoundaryRecord[]
        {
            new(4, 7, 0x80000002), new(3, 7, 0x80000000), new(4, 7, LinkClose),
            new(4, 7, DeleteClose), new(4, 7, 0x2000), new(4, 7, 0x80002000),
            new(3, 4, 0x80000100, Dir), new(3, 2, 0x80000100, Dir)
        })
        {
            Assert.Null(Check([row, .. transfer]));
            Assert.Null(Check([.. transfer, row]));
        }
        Assert.Null(Check([.. transfer, new(4, 7, 0x1000), new(2, 7, 0x2000), new(2, 7, 0x80002000)]));
        Assert.Null(Check([.. transfer[..5], new(5, 7, 0x80002000)]));
        Assert.Null(Check([.. transfer[..4], new(5, 7, 0x2000), new(5, 7, 0x80002000)]));
    }

    [Fact]
    public void DirectoryBoundaryReopensOnlyAnIndependentUnfinishedWriter()
    {
        static BoundaryPlan? Check(params uint[] reasons) =>
            ReplacementBatch(reasons.Select(r => new BoundaryRecord(2, 7, r)).ToArray())
                .CheckBoundaries([], true, BoundaryName, BoundaryChecks);
        Assert.NotNull(Check(1));
        Assert.NotNull(Check(0x100, 0x102));
        Assert.Null(Check(0x102));
        Assert.Null(Check(0x100, 0x103));
        Assert.Null(Check(1, 1));
        Assert.Null(Check(0x8000));
        Assert.Null(Check(0x100, 0x80000100, 2));
        Assert.Null(Check(0x1000, 0x2000, 0x80002000, 1));
        var batch = ReplacementBatch(new BoundaryRecord(2, 7, 1));
        foreach (string? name in new[] { null, "dest/.gitignore", "Dest/file", "dest/other/file" })
            Assert.Null(batch.CheckBoundaries([], true, (_, _) => name, BoundaryChecks));
        Assert.Null(ReplacementBatch([new(3, 2, 0x100, Dir), new(3, 2, 0x80000100, Dir), new(2, 7, 1)])
            .CheckBoundaries([], true, BoundaryName, BoundaryChecks));
    }

    [Fact]
    public void DirectoryBoundaryReopensDeparturesOutsideWorktreeAndGitInputs()
    {
        var temp = Directory.CreateTempSubdirectory("fastgit-departure-");
        try
        {
            if (GetVolumeFormat(temp.FullName) != "ReFS") return;
            string Folder(string path) => temp.CreateSubdirectory(path).FullName;
            string root = Folder("repo"), git = Folder("metadata"), common = Folder("shared");
            string index = Folder("indices"), other = Folder("other");
            using var journal = TryOpen(root, new(root, git, common, Path.Combine(index, "index"), 20));
            if (journal == null) return;
            static UInt128 Identity(string path) => FileIdentity.At(path)!.Value.Id;
            string file = Path.Combine(other, "target.ini");
            File.WriteAllText(file, "data");
            UInt128 child = Identity(file), parent = Identity(other);
            Assert.True(journal.ConfirmDeparture(parent, child));
            Assert.False(journal.ConfirmDeparture(Identity(temp.FullName), child));
            string alias = Path.Combine(root, "alias");
            Assert.NotEqual(0, CreateHardLinkW(alias, file, 0));
            Assert.False(journal.ConfirmDeparture(parent, child));
            File.Delete(alias);
            foreach (string dir in new[] { root, git, common, index, other })
            {
                string target = Path.Combine(dir, dir == other ? ".gitignore" : "target.ini");
                File.Move(file, target);
                Assert.False(journal.ConfirmDeparture(Identity(dir), child));
                File.Move(target, file);
            }
            Directory.Move(other, Path.Combine(temp.FullName, "moved"));
            Directory.CreateDirectory(other);
            Assert.False(journal.ConfirmDeparture(Identity(other), child));
        }
        finally { temp.Delete(recursive: true); }
    }
}
