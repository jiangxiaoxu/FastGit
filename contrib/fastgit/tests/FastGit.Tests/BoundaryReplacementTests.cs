using static System.Buffers.Binary.BinaryPrimitives;
using static FastGit.ImportedDirectories;
using static FastGit.JournalFence;

namespace FastGit;

public sealed partial class JournalFenceTests
{
    private readonly record struct BoundaryRecord(uint Parent, uint Child, uint Reason,
        FileAttributes Attributes = FileAttributes.Archive);

    // An existing sibling disappears in every case. Only parents that
    // participate in the replacement may join the resulting scope.
    private static ImportedDirectories ReplacementBatch(params BoundaryRecord[] rows)
    {
        var batch = new ImportedDirectories();
        foreach (var row in rows)
            batch.Record(new(row.Parent, true), row.Child, row.Reason, row.Attributes);
        batch.Record(new(12, true), 13, DeleteClose, FileAttributes.Archive);
        batch.Record(new(2, true), 12, DeleteClose, FileAttributes.Directory);
        batch.Locate(new(1, true), "source");
        batch.Locate(new(2, true) { DeletedSubtree = true }, "dest");
        batch.Locate(new(3, true), "other");
        batch.Locate(new(4, true), null);
        batch.Locate(new(5, true), ".git/objects");
        return batch;
    }

    [Fact]
    public void DirectoryBoundaryAcceptsOnlyTheCompleteNormalDelete()
    {
        const FileAttributes normal = FileAttributes.Normal;
        BoundaryRecord[] clear =
        [
            new(2, 7, 0x8000, normal), new(2, 7, 0x80008000, normal), new(2, 7, DeleteClose, normal)
        ];
        static BoundaryPlan? Check(params BoundaryRecord[] rows) =>
            ReplacementBatch(rows).CheckBoundaries([], true, BoundaryName, BoundaryChecks);

        Assert.Equal("dest", Assert.Single(Assert.NotNull(Check(clear)).Scopes).Path);
        Assert.NotNull(Check([new(2, 7, 0x80000000), .. clear]));
        Assert.Null(Check([new(2, 7, 0x100), .. clear]));
        Assert.Null(Check([.. clear, new(2, 7, 0x80000000)]));
        Assert.Null(Check([clear[0], clear[1], new(2, 7, 0x80000002, normal), clear[2]]));
        foreach (int i in Enumerable.Range(0, clear.Length))
        {
            Assert.Null(Check([.. clear[..i], .. clear[(i + 1)..]]));
            foreach (var invalid in new[]
            {
                clear[i] with { Parent = 1 }, clear[i] with { Attributes = FileAttributes.Archive },
                clear[i] with { Attributes = normal | FileAttributes.Hidden }
            })
                Assert.Null(Check([.. clear[..i], invalid, .. clear[(i + 1)..]]));
        }
        var malformed = ReplacementBatch(clear[0], clear[2]);
        Assert.Null(malformed.CheckBoundaries([], true, BoundaryName, BoundaryChecks));
        Assert.Equal(GapDetailCode.BoundaryAttributes, malformed.BoundaryFailure);
        var partial = ReplacementBatch(clear[..2]);
        Assert.Null(partial.CheckBoundaries([], true, BoundaryName, BoundaryChecks));
        Assert.Equal(GapDetailCode.BoundarySequence, partial.BoundaryFailure);
    }

    [Fact]
    public void DirectoryBoundaryChecksEachSecurityReasonOnTheSameParent()
    {
        BoundaryRecord[] records =
        [
            new(2, 7, 0x800), new(2, 7, 0x1800), new(2, 7, 0x2800), new(2, 7, 0x80002800)
        ];
        static BoundaryPlan? Check(BoundaryRecord[] rows) =>
            ReplacementBatch(rows).CheckBoundaries([], true, BoundaryName, BoundaryChecks);
        Assert.NotNull(Check(records));
        Assert.NotNull(Check([new(2, 7, 0x100), new(2, 7, 0x80000102), .. records]));
        Assert.Null(Check([records[0], new(2, 7, 0x9800), .. records[2..]]));
        Assert.Null(Check([.. records[..2], new(1, 7, 0x2800), new(1, 7, 0x80002800)]));
        for (int i = 0; i < records.Length; i++)
            Assert.Null(Check([.. records[..i], .. records[(i + 1)..]]));
    }

    [Fact]
    public void DirectoryBoundaryAllowsOnlyRepeatedClosesOfAnIdenticalVerifiedLiveFile()
    {
        const uint close = 0x80000000;
        BoundaryRecord repeat = new(2, 7, close);
        BoundaryPlan? Check(BoundaryRecord suffix, uint original = close, uint source = 0,
            bool strict = false, bool live = true)
        {
            var batch = ReplacementBatch(repeat with { Reason = original });
            var closed = new Dictionary<UInt128, UInt128> { [99] = 2 };
            var start = new Watermark(1, 0, 100);
            var end = start with { Next = 200 };
            bool Confirm(IReadOnlySet<UInt128> ids, ReadBudget budget)
            {
                Assert.True(live);
                return CheckRotationSuffix(start, end, budget, ids, position =>
                {
                    // The second page can still veto a valid first close.
                    var row = position == end.Next ? repeat : suffix;
                    var page = ChildPage(position, 3, row.Child, row.Parent, row.Reason, false);
                    WriteUInt32LittleEndian(page.AsSpan(8 + 68), (uint)row.Attributes);
                    if (position != end.Next) WriteUInt32LittleEndian(page.AsSpan(8 + 60), source);
                    return page;
                }, () => end with { Next = 400 }, strict ? null : closed);
            }
            var plan = batch.CheckBoundaries([], true, (file, dir) => live ? BoundaryName(file, dir) : null,
                BoundaryChecks with { Confirm = Confirm }, new(new TestClock(), largeRead: true), closed: closed);
            Assert.Empty(closed);
            return plan;
        }
        Assert.Equal((UInt128)7, Assert.Single(Assert.NotNull(Check(repeat)).Unseen));
        Assert.Null(Check(repeat, strict: true));
        Assert.Null(Check(repeat, live: false));
        Assert.Null(Check(repeat, source: 1));
        foreach (uint original in new uint[] { 0x80000100, 0x80002000, 0x80000002, 2 })
            Assert.Null(Check(repeat, original));
        foreach (var bad in new[]
        {
            repeat with { Parent = 1 }, repeat with { Child = 99 }, repeat with { Child = 13 },
            repeat with { Attributes = FileAttributes.Directory },
            repeat with { Attributes = FileAttributes.Archive | FileAttributes.Hidden },
            repeat with { Reason = close | 2 }, repeat with { Reason = close | 0x2000 },
            repeat with { Reason = DeleteClose }
        })
            Assert.Null(Check(bad));
    }

    [Fact]
    public void DirectoryBoundaryVerifiesEveryIntermediateParentOfAFile()
    {
        BoundaryRecord[] trip =
        [
            new(1, 7, 0x1000), new(2, 7, 0x2000), new(2, 7, 0x80002000),
            new(2, 7, 0x1000), new(3, 7, 0x2000), new(3, 7, 0x80002000),
            new(3, 7, 0x1000), new(1, 7, 0x2000), new(1, 7, 0x80002000)
        ];
        var batch = ReplacementBatch(trip);
        var checks = BoundaryChecks with
        {
            Gone = id => id == 12 || id == 13,
            Confirm = (ids, _) => ids.SetEquals([1, 2, 3, 7, 12, 13])
        };
        var plan = Assert.NotNull(batch.CheckBoundaries([], true, BoundaryName, checks));
        Assert.Equal(["dest", "other", "source"], plan.Scopes.Select(p => p.Path).Order().ToArray());
        Assert.Null(batch.CheckBoundaries([], true, BoundaryName, checks with
            { Parent = file => file.ParentId != 3 }));
        Assert.Equal(GapDetailCode.BoundaryParent, batch.BoundaryFailure);
        Assert.Null(batch.CheckBoundaries([], true, (_, _) => null, checks));
        Assert.Equal(GapDetailCode.BoundaryLive, batch.BoundaryFailure);
        foreach (uint outside in new uint[] { 4, 5 })
        {
            Assert.Null(ReplacementBatch([new(outside, 7, 0x80000002), .. trip])
                .CheckBoundaries([], true, BoundaryName, BoundaryChecks));
            var escape = trip.Select(e => e.Parent == 3 ? e with { Parent = outside } : e).ToArray();
            Assert.Null(ReplacementBatch(escape).CheckBoundaries([], true, BoundaryName, BoundaryChecks));
        }
    }

    [Fact]
    public void DirectoryBoundaryRequiresOneCompleteTemporaryStopAndTheEntireFileLifetime()
    {
        const FileAttributes dir = FileAttributes.Directory, normal = FileAttributes.Normal;
        BoundaryRecord[] create = [new(2, 6, 0x100, dir), new(2, 6, 0x80000100, dir)];
        BoundaryRecord[] file = [new(1, 7, 0x100), new(1, 7, 0x80000102)];
        BoundaryRecord[] enter = [new(1, 7, 0x1000), new(6, 7, 0x2000), new(6, 7, 0x80002000)];
        BoundaryRecord[] leave = [new(6, 7, 0x1000), new(1, 7, 0x2000), new(1, 7, 0x80002000)];
        BoundaryRecord[] end =
        [
            new(1, 7, 0x8000, normal), new(1, 7, 0x80008000, normal), new(1, 7, DeleteClose, normal)
        ];
        BoundaryRecord gone = new(2, 6, DeleteClose, dir);
        static BoundaryPlan? Check(BoundaryRecord[] rows) =>
            ReplacementBatch(rows).CheckBoundaries([], true, BoundaryName, BoundaryChecks);
        var batch = ReplacementBatch([.. create, .. file, .. enter, new(6, 7, 0x80000000),
            .. leave, .. end, gone]);
        var checks = BoundaryChecks with
        {
            Confirm = (ids, _) => ids.SetEquals([1, 2, 6, 7, 12, 13])
        };
        Assert.NotNull(batch.CheckBoundaries([], true, BoundaryName, checks));
        Assert.NotNull(Check([.. create, .. file, .. enter, new(6, 7, DeleteClose), gone]));
        Assert.Null(Check([.. file, .. enter, .. leave, .. end, gone]));
        Assert.Null(Check([.. create, .. enter, .. leave, .. end, gone]));
        Assert.Null(Check([create[0], .. file, .. enter, create[1], .. leave, .. end, gone]));
        Assert.Null(Check([.. create, .. file, .. enter, .. leave, gone]));
        Assert.Null(Check([.. create, .. file, .. enter, gone, .. leave, .. end]));
        Assert.Null(Check([.. create, .. file, .. enter, .. leave, .. enter, .. leave, .. end, gone]));
        Assert.Null(Check([.. create, .. file, .. enter, .. leave, gone,
            new(2, 8, 0x100, dir), new(2, 8, 0x80000100, dir),
            new(1, 7, 0x1000), new(8, 7, 0x2000), new(8, 7, 0x80002000),
            new(8, 7, 0x1000), new(1, 7, 0x2000), new(1, 7, 0x80002000),
            .. end, new(2, 8, DeleteClose, dir)]));
        foreach (uint id in new uint[] { 6, 7 })
        {
            Assert.Null(batch.CheckBoundaries([], true, BoundaryName, checks with { Gone = x => x != id }));
            Assert.Equal(GapDetailCode.BoundaryGone, batch.BoundaryFailure);
        }
        Assert.Null(batch.CheckBoundaries([], true, BoundaryName, checks with { Confirm = (_, _) => false }));
        Assert.Equal(GapDetailCode.BoundarySuffix, batch.BoundaryFailure);
        Assert.NotNull(batch.CheckBoundaries([], true, BoundaryName, checks));
        Assert.Null(batch.BoundaryFailure);
    }

    [Fact]
    public void DirectoryBoundaryChecksAllFilesSharingOneTemporaryParentAndItsLiveSibling()
    {
        const FileAttributes dir = FileAttributes.Directory, normal = FileAttributes.Normal;
        BoundaryRecord[] rewrite = [new(6, 8, 4), new(6, 8, 6), new(6, 8, 0x80000006)];
        // File 7 returns to its original parent. Its replacement stays
        // in 6 until deletion. A new sibling and its child survive.
        var batch = ReplacementBatch([
            new(2, 6, 0x100, dir), new(2, 6, 0x80000100, dir),
            new(1, 7, 0x100), new(1, 7, 0x80000102),
            new(1, 7, 0x1000), new(6, 7, 0x2000), new(6, 7, 0x80002000),
            new(1, 8, 0x100), new(1, 8, 0x80000102),
            new(6, 7, 0x1000), new(1, 7, 0x2000), new(1, 7, 0x80002000),
            new(1, 8, 0x1000), new(6, 8, 0x2000), new(6, 8, 0x80002000),
            new(1, 7, 0x8000, normal), new(1, 7, 0x80008000, normal), new(1, 7, DeleteClose, normal),
            .. rewrite, .. rewrite, .. rewrite, new(6, 8, DeleteClose), new(2, 6, DeleteClose, dir),
            new(2, 9, 0x100, dir), new(2, 9, 0x80000100, dir), new(9, 10, 0x80000100)
        ]);
        batch.Locate(new(9, true), "dest/9");
        var checks = BoundaryChecks with
        {
            Gone = id => id == 6 || id == 7 || id == 8 || id == 12 || id == 13,
            Confirm = (ids, _) => ids.SetEquals([1, 2, 6, 7, 8, 9, 10, 12, 13])
        };
        var plan = Assert.NotNull(batch.CheckBoundaries([], true, BoundaryName, checks));
        Assert.Equal(["dest", "source"], plan.Scopes.Select(p => p.Path).Order().ToArray());
        Assert.Equal((UInt128)10, Assert.Single(plan.Unseen));
        Assert.Null(batch.CheckBoundaries([], true,
            (file, directory) => directory ? "dest/old" : BoundaryName(file, false), checks));
        Assert.Equal(GapDetailCode.BoundaryLive, batch.BoundaryFailure);
    }

    [Fact]
    public void DirectoryBoundaryRejectsAMovingAncestorOfAClearedReplacement()
    {
        const FileAttributes dir = FileAttributes.Directory, normal = FileAttributes.Normal;
        var batch = new ImportedDirectories();
        BoundaryRecord[] rows =
        [
            new(1, 7, 0x1000), new(2, 7, 0x2000), new(2, 7, 0x80002000),
            new(2, 7, 0x8000, normal), new(2, 7, 0x80008000, normal), new(2, 7, DeleteClose, normal),
            new(3, 2, 0x1000, dir), new(3, 2, 0x2000, dir), new(3, 2, 0x80002000, dir)
        ];
        foreach (var row in rows)
            batch.Record(new(row.Parent, true), row.Child, row.Reason, row.Attributes);
        batch.Locate(new(1, true), "source");
        batch.Locate(new(2, true), "outer/2");
        batch.Locate(new(3, true), "outer");
        Assert.Null(batch.CheckBoundaries([], true, BoundaryName, BoundaryChecks,
            watch: new([], _ => false)));
        Assert.Equal(GapDetailCode.BoundaryAncestry, batch.BoundaryFailure);
    }
}
