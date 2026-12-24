using static FastGit.GapDetailCode;
using static FastGit.JournalFence;

namespace FastGit;

public sealed partial class TransientDirectoryTests
{
    private static readonly UInt128 Origin = Outer * 4;
    private static Entry[] Transfer(UInt128 file, UInt128 destination) =>
    [
        new(file, Origin, 0x100), new(file, Origin, 0x102), new(file, Origin, 0x103),
        new(file, Origin, 0x80000103), new(file, Origin, 1), new(file, Origin, 0x80000001),
        new(file, Origin, 0x1000), new(file, destination, 0x2000),
        new(file, destination, 0x80002000)
    ];

    private static Entry[] MoveBack(UInt128 file) =>
    [
        new(file, Folder, 0x1000), new(file, Origin, 0x2000), new(file, Origin, 0x80002000),
        new(file, Origin, 0x8000, 0x80), new(file, Origin, 0x80008000, 0x80),
        new(file, Origin, 0x80000200, 0x80)
    ];

    private static bool Exterior(UInt128 id) => id == Outer || id == Origin;

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(12)]
    public void ATransferRechecksBothParentsAndEveryLossAcrossPages(int start)
    {
        UInt128 second = Leaf + 1;
        var replacement = Transfer(second, Folder);
        var prior = MoveBack(Leaf);
        Entry[] rows =
        [
            .. Batch[..2], .. Transfer(Leaf, Folder), new(Leaf, Folder, 0x80000000),
            .. replacement[..6], .. prior[..3], .. replacement[6..], .. prior[3..],
            new(second, Folder, 4), new(second, Folder, 6), new(second, Folder, 0x80000006),
            new(second, Folder, 0x8000), new(second, Folder, 0x80008000),
            new(second, Folder, 0x80000000), new(second, Folder, 0x80000200), Batch[^1]
        ];
        HashSet<UInt128> parents = [Outer, Origin], lost = [Folder, Leaf, second];
        var scope = new TransientScope(lost.Remove);
        Assert.True(Accepts(rows, start: start, perPage: 10, scope: scope, outside: parents.Remove));
        Assert.Empty(parents);
        Assert.Empty(lost);
        Assert.True(scope.Gone.SetEquals([Folder, Leaf, second]));
        Assert.Empty(scope.Parents);
        foreach (var id in new[] { Outer, Origin, Folder, Leaf, second })
        {
            Assert.False(Accepts(rows, start: start, outside: p => p != id, scope: new(p => p != id)));
            Assert.False(Accepts(rows, start: start, outside: Exterior, scope: new(_ => true),
                anchors: [id]));
            foreach (var conflict in new Entry[] { new(id, 8, 1), new(8, id, 1) })
                Assert.False(Accepts([.. rows, conflict], start: start, end: rows.Length,
                    outside: Exterior, scope: new(_ => true), expectedDetail: TransientSuffixChanged));
        }
    }

    [Fact]
    public void BothEndsOfEveryMoveAndTheExactNormalDeleteAreMandatory()
    {
        Entry[] rows = [.. Batch[..2], .. Transfer(Leaf, Folder), .. MoveBack(Leaf), Batch[^1]];
        static bool Valid(Entry[] records) =>
            Accepts(records, outside: Exterior, scope: new(_ => true));
        Assert.True(Valid(rows));
        Assert.False(Accepts(rows, outside: Exterior));
        for (int i = 0; i < rows.Length; i++)
        {
            Assert.False(Valid([.. rows[..i], .. rows[(i + 1)..]]));
            foreach (var bad in new Entry[]
            {
                rows[i] with { Parent = 9 }, rows[i] with { Source = 1 },
                rows[i] with { Attributes = rows[i].Attributes | 0x400 },
                rows[i] with { Reason = rows[i].Reason ^ 0x10000 }
            })
                Assert.False(Valid([.. rows[..i], bad, .. rows[(i + 1)..]]));
        }
        Assert.False(Valid([.. rows[..8], new(Leaf, Origin, 0x80010000), .. rows[8..]]));
        Assert.False(Valid([.. rows[..7], new(8, Leaf, 0x100), .. rows[7..]]));
        Assert.False(Valid([new(Leaf, 8, 1), .. rows]));
        Assert.False(Valid([new(Origin, 8, 0x100, 0x10), .. rows]));
        Assert.False(Valid([.. rows, .. Rename(7, 8, 8)]));
        Assert.False(Valid([.. rows[..11], new(Leaf, Folder, 4),
            new(Leaf, Folder, 0x80000000), .. rows[11..]]));
        Assert.False(Accepts(rows, start: rows.Length - 1, outside: Exterior, scope: new(_ => true)));
    }

    [Fact]
    public void ADeletedSubtreeNeedsItsOwnCreationTransferAndRemoval()
    {
        UInt128 nested = Leaf + 1, child = Leaf + 2;
        Entry[] rows =
        [
            .. Batch[..5], new(nested, Folder, 0x100, 0x10), new(nested, Folder, 0x80000100, 0x10),
            .. Transfer(child, nested), Batch[5], new(child, nested, 0x80000200),
            new(nested, Folder, 0x80000200, 0x10), Batch[^1]
        ];
        var parents = new ParentId[4];
        int count = 0;
        long cursor = Usn(0);
        var budget = new ReadBudget(new Clock());
        Assert.True(ParsePage(Page(0, rows), ref cursor, parents, ref count, ref budget, out _));
        var candidate = Assert.Single(parents[..count], item => item.Value == Folder);
        Assert.True(candidate.DeletedSubtree);
        Assert.Null(TransientBlocker(candidate));
        bool Valid(Entry[] records) => Accepts(records, outside: Exterior,
            candidates: [candidate], scope: new(_ => true));
        Assert.True(Valid(rows));
        Assert.False(Valid(Batch));
        Assert.False(Accepts(rows, outside: Exterior, scope: new(_ => true)));
        foreach (int i in new[] { 5, 6, 7, 13, 14, 15, 17, 18 })
            Assert.False(Valid([.. rows[..i], .. rows[(i + 1)..]]));
        Assert.False(Valid([.. rows[..17], rows[18], rows[17], rows[19]]));
        Assert.False(Valid([.. rows[..18], new(nested, Folder, 0x80010000, 0x10), rows[^1]]));
        Assert.False(Valid([.. rows[..7], new(8, nested, 0x100, 0x10), .. rows[7..]]));
    }

    [Fact]
    public void ALocalTransferRequiresBothScopesEvenAfterTheWatchMatched()
    {
        Entry[] rows = [.. Batch[..2], .. Transfer(Leaf, Folder), Batch[5], Batch[^1]];
        const string root = @"\\?\G:\tree";
        bool Local(TransientScope proof, UInt128 id) =>
            proof.TryScope(root, root + (id == Origin ? @"\source" : @"\target\work"), id);
        var partial = new TransientScope(_ => true);
        Assert.False(Accepts(rows, outside: id => id == Outer || Local(partial, id),
            scope: partial, expectedDetail: DeleteParentInScope));
        var scope = new TransientScope(_ => true);
        Assert.True(Accepts(rows, outside: id => Local(scope, id), scope: scope));

        ImportedDirectories Capture(string source = "source", Entry? other = null)
        {
            var capture = new ImportedDirectories();
            void Append(Entry entry) => capture.Record(new(entry.Parent, true), entry.Child,
                entry.Reason, (FileAttributes)entry.Attributes, entry.Source);
            foreach (var entry in rows) Append(entry);
            if (other is { } extra) Append(extra);
            capture.Locate(new(Origin, true), source);
            capture.Locate(new(Outer, true), "target/work");
            return capture;
        }
        var complete = Capture();
        Assert.True(complete.PrepareTransients(scope, default));
        var checks = new ImportedDirectories.LateWriteChecks(_ => false, _ => true, _ => false,
            (members, _) => members.SetEquals([Folder, Leaf, Outer, Origin]));
        var verified = Assert.NotNull(complete.CheckBoundaries([], true, (_, _) => null, checks));
        Assert.Equal(2, verified.Scopes.Count);
        Assert.Contains(new("target/work", ChangeKind.Removed), verified.Scopes);
        Assert.Contains(new("source", ChangeKind.Removed), verified.Scopes);
        Assert.Null(complete.CheckBoundaries([], true, (_, _) => null,
            checks with { Parent = parent => parent.ParentId != Origin }));
        Assert.Null(complete.CheckBoundaries([], true, (_, _) => null,
            checks with { Confirm = (_, _) => false }));
        Assert.False(Capture("Source").PrepareTransients(scope, default));
        foreach (var extra in new Entry[]
        {
            new(8, Origin, 0x80010000), new(8, 9, 0x80010000), new(8, Folder, 1),
            new(8, Origin, 0x1000, 0x10), new(8, 9, 0x100000, 0x410), new(8, Outer, 1, Source: 1)
        })
            Assert.False(Capture(other: extra).PrepareTransients(scope, default));
        var sibling = Capture(other: new(8, Origin, 0x80000200));
        Assert.True(sibling.PrepareTransients(scope, default));
        Assert.Null(sibling.CheckBoundaries([], true, (_, _) => null, checks));
        complete.Begin();
        Assert.Null(complete.CheckBoundaries([], true, (_, _) => null, checks));
    }
}
