using static FastGit.ImportedDirectories;

namespace FastGit;

public sealed partial class JournalFenceTests
{
    private static BoundaryRecord[] Sequence(uint child, params uint[] reasons) =>
        reasons.Select(reason => new BoundaryRecord(2, child, reason)).ToArray();

    [Fact]
    public void DirectoryBoundaryRequiresTheExactCreateAndDeleteOnClose()
    {
        BoundaryRecord[] rows =
        [
            .. Sequence(7, 0x100, 0x80000300),
            .. Sequence(8, 0x100, 0x102, 0x103, 0x80000303)
        ];
        var checks = BoundaryChecks with
        {
            Gone = id => id == 7 || id == 8 || id == 12 || id == 13,
            Confirm = (ids, _) => ids.SetEquals([2, 7, 8, 12, 13])
        };
        var batch = ReplacementBatch(rows);
        var plan = Assert.NotNull(batch.CheckBoundaries([], true, (_, _) => null, checks));
        Assert.Equal("dest", Assert.Single(plan.Scopes).Path);
        Assert.Empty(plan.Unseen);
        Assert.Null(batch.CheckBoundaries([], true, BoundaryName, checks with { Gone = id => id != 7 }));
        Assert.Null(batch.CheckBoundaries([], true, BoundaryName, checks with { Confirm = (_, _) => false }));
        foreach (uint[] bad in new uint[][]
        {
            [0x80000300], [0x100, 0x80000302], [0x100, 0x103, 0x80000303],
            [0x100, 0x102, 0x80000300], [0x100, 0x100, 0x80000300],
            [0x100, 0x80000100, 0x80000300], [0x100, 0x80000300, 0x100],
            [0x100, 0x80010300], [0x100, 0x80000b00], [0x100, 0x300]
        })
            Assert.Null(ReplacementBatch(Sequence(7, bad)).CheckBoundaries([], true, BoundaryName, BoundaryChecks));
        for (int i = 0; i < rows.Length; i++)
            foreach (var bad in new[] { rows[i] with { Parent = 4 }, rows[i] with { Attributes = Dir } })
                Assert.Null(ReplacementBatch([.. rows[..i], bad, .. rows[(i + 1)..]])
                    .CheckBoundaries([], true, BoundaryName, BoundaryChecks));
    }

    [Fact]
    public void DirectoryBoundaryChecksSecurityAndRenameOnTheSameWritingHandle()
    {
        static BoundaryPlan? Check(params BoundaryRecord[] rows) =>
            ReplacementBatch(rows).CheckBoundaries([], true, BoundaryName, BoundaryChecks);
        BoundaryRecord[] rename = Sequence(7, 0x1103, 0x2103, 0x80002103);
        var batch = ReplacementBatch([
            .. rename, .. Sequence(8, 0x100, 0x900, 0x902, 0x80000902,
                0x8000, 0x8800, 0x9800, 0xa800, 0x8000a800),
            .. Sequence(9, 0x100, 0x900, 0x80000900),
            .. Sequence(10, 0x100, 0x102, 0x80000102, 0x800, 0x80000800)
        ]);
        var plan = Assert.NotNull(batch.CheckBoundaries([], true, BoundaryName, BoundaryChecks));
        Assert.Equal("dest", Assert.Single(plan.Scopes).Path);
        Assert.Empty(plan.Unseen);
        Assert.Null(batch.CheckBoundaries([], true, (_, _) => null, BoundaryChecks));
        Assert.Null(Check(rename[0], rename[1] with { Parent = 1 }, rename[2] with { Parent = 1 }));
        foreach (uint[] bad in new uint[][]
        {
            [0x1103, 0x2103], [0x2103, 0x80002103], [0x1103, 0x80002103],
            [0x1103, 0x2102, 0x80002102], [0x1103, 0x2103, 0x80002000],
            [0x100, 0x1103, 0x2103, 0x80002103], [0x900, 0x80000900],
            [0x100, 0x900, 0x80000100], [0x100, 0x900, 0x903, 0x80000903],
            [0x100, 0x900, 0x902, 0x80000900], [0x100, 0x900, 0x80010900]
        })
            Assert.Null(Check(Sequence(7, bad)));
    }

    [Fact]
    public void DirectoryBoundaryReopensNewDirectoriesAndIndependentWriters()
    {
        BoundaryRecord[] folder =
        [
            new(2, 6, 0x100, Dir), new(2, 6, 0x80000100, Dir),
            new(2, 6, 0x800, Dir), new(2, 6, 0x80000800, Dir)
        ];
        static ImportedDirectories Sample(params BoundaryRecord[] rows)
        {
            var batch = ReplacementBatch(rows);
            batch.Locate(new(6, true), "dest/6");
            return batch;
        }
        static BoundaryPlan? Check(params BoundaryRecord[] rows) =>
            Sample(rows).CheckBoundaries([], true, BoundaryName, BoundaryChecks);
        BoundaryRecord[] write =
        [
            new(6, 7, 0x100), new(6, 7, 0x102), new(6, 7, 0x80000102), new(6, 7, 1), new(6, 7, 3)
        ];
        var batch = Sample([.. folder, .. folder[2..], .. write, .. Sequence(8, 4, 5, 7, 0x8007),
            .. Sequence(9, 0x100, 0x900, 0x902)]);
        var checks = BoundaryChecks with { Confirm = (ids, _) => ids.SetEquals([2, 6, 7, 8, 9, 12, 13]) };
        var plan = Assert.NotNull(batch.CheckBoundaries([], true, BoundaryName, checks));
        Assert.Equal("dest", Assert.Single(plan.Scopes).Path);
        Assert.Null(batch.CheckBoundaries([], true, (file, dir) => dir ? null : BoundaryName(file, dir), checks));
        Assert.Null(batch.CheckBoundaries([], true, (file, dir) => file.Child == 7 ? null : BoundaryName(file, dir), checks));
        Assert.Null(batch.CheckBoundaries([], true, BoundaryName, checks with { Confirm = (_, _) => false }));
        Assert.Null(Check([.. folder[..3], .. write]));
        Assert.Null(Check([.. folder[1..], .. write]));
        Assert.Null(Check([.. folder[..2], folder[3], .. write]));
        Assert.Null(Check([folder[0], write[0], .. folder[1..], .. write[1..]]));
        Assert.Null(Check([.. folder, .. write[3..]]));
        Assert.Null(Check([.. folder, .. write, write[4]]));
        Assert.Null(Check([.. folder, .. write, new(6, 7, 0x80000003), new(6, 7, 1)]));
        Assert.Null(Check([.. folder, .. write, new(6, 7, 0x80000000)]));
        Assert.Null(Check([.. folder, new(6, 7, 0x100), new(6, 7, 0x8100, Copying)]));
        batch.RejectIncompleteJournal();
        Assert.Null(batch.CheckBoundaries([], true, BoundaryName, checks));
    }

    [Fact]
    public void DirectoryBoundaryRequiresAnIndependentWriterOutsideEveryMovedBranch()
    {
        static BoundaryPlan? Check(string folder = "active", bool created = true,
            bool move = true, bool watch = true, bool suffix = true)
        {
            var batch = new ImportedDirectories();
            batch.Locate(new(7, true), folder);
            if (created) batch.Record(new(7, true), 8, 0x100, FileAttributes.Archive);
            batch.Record(new(7, true), 8, created ? 0x102u : 4u, FileAttributes.Archive);
            if (move)
            {
                batch.Locate(new(2, true), "top");
                foreach (uint reason in new uint[] { 0x1000, 0x2000, 0x80002000 })
                    batch.Record(new(2, true), 6, reason, Dir);
            }
            return batch.CheckBoundaries([folder], false, BoundaryName, BoundaryChecks with
            {
                Confirm = (ids, _) => suffix && ids.SetEquals(move ? [2, 6, 7, 8] : [7, 8])
            }, watch: watch ? new([], _ => false) : null);
        }
        Assert.Equal(2, Assert.NotNull(Check()).Scopes.Count);
        Assert.Null(Check("top/6/sub"));
        Assert.Null(Check("TOP/6/sub"));
        Assert.Null(Check(created: false));
        Assert.Null(Check(suffix: false));
        Assert.NotNull(Check(move: false, created: false));
        Assert.Null(Check(move: false, watch: false));
        Assert.Null(Check(move: false, suffix: false));
    }
}
