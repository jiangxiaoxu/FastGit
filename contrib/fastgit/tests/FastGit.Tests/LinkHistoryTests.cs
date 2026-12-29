using static System.Buffers.Binary.BinaryPrimitives;
using static FastGit.ImportedDirectories;
using static FastGit.JournalFence;

namespace FastGit;

public sealed partial class JournalFenceTests
{
    // The previous file is still held open. A second file takes a new
    // name and a third replaces an ordinary sibling under the same parent.
    private static Row[] LinkedReplacement() =>
    [
        .. Written(10, 11), .. Renamed(10, 10, 11),
        .. Written(10, 12), .. Renamed(10, 10, 12),
        .. Written(10, 13), new(10, 14, DeleteClose), .. Renamed(10, 10, 13),
        new(10, 11, LinkClose), new(50, 51, 1)
    ];

    private static ImportedDirectories LinkedBatch(ReadOnlySpan<Row> active)
    {
        var batch = new ImportedDirectories();
        foreach (var row in active)
            batch.Record(new(Id(row.Parent), true), Id(row.Child), row.Reason, row.Attributes, row.Source);
        batch.Locate(new(Id(10), true), "cache");
        batch.Locate(new(Id(50), true), "late");
        return batch;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void LinkHistoryRequiresEveryPlacementAcrossTheDrainBoundary(int split)
    {
        var rows = LinkedReplacement();
        int cut = 6 + split;
        var batch = LinkedBatch(rows.AsSpan(cut));
        var budget = new ReadBudget(new TestClock(), largeRead: true);
        Assert.True(batch.NeedsLinkHistory(["cache"], budget));
        Assert.False(batch.NeedsLinkHistory(["late"], budget));
        Assert.False(LinkBatch().NeedsLinkHistory(["cache"], budget));
        var start = new Watermark(7, 100, 100 + cut);
        var end = start with { Next = 100 + rows.Length };
        var read = new DeleteRead(split == 0 ? 1 : 2, 0, start.Next, end);
        DeferredDeletes? proof = null;
        bool Verify(IReadOnlyDictionary<UInt128, LinkPrefix> targets, ReadBudget limit)
        {
            Assert.Equal(split == 0 ? 1 : 2, targets.Count);
            Assert.Equal(new LinkPrefix(Id(10), true), targets[Id(11)]);
            if (split != 0) Assert.Equal(new LinkPrefix(Id(10), false), targets[Id(12)]);
            proof = DeferredDeletes.ReadLinkedFiles(start, end, targets, limit, read,
                at => ReplayPage(at, rows.AsSpan((int)(at - 100), 1)),
                (child, parent, usn) => child == Id(11) && parent == Id(10) && usn == end.Next - 2);
            return proof != null;
        }
        string? Resolve(FileWrite file, bool _) => (uint)(file.Child >> 80) switch
        {
            12 => "cache/next", 13 => "cache/marker", 51 => "late/value", _ => null
        };
        var checks = new LateWriteChecks(id => id == Id(14), file => file.ParentId == Id(10),
            _ => false, (members, _) => members.SetEquals([Id(10), Id(11), Id(12), Id(13),
                Id(14), Id(50), Id(51)]), new([], (_, _) => null, VerifyHistory: Verify));
        var plan = Assert.NotNull(batch.CheckWrites(["late"], Resolve, budget, checks, checkLinks: true));
        Assert.Equal(new DeleteMetrics(split == 0 ? 1 : 2, 0, 0, 1, rows.Length,
            cut, rows.Length * 80, "link replay"), read.Result);
        var paths = new List<PathChange>();
        plan.Apply(paths, _ => Assert.Fail("The write and LINK were already observed by ID."));
        Assert.Equal([new("cache", ChangeKind.Removed), new("late/value", ChangeKind.Modified)], paths);

        // Keep only the unlinked file. A physically verified loss can
        // survive beyond a rolling journal floor, but never a cursor gap.
        var pending = Assert.IsType<DeferredDeletes>(proof!.RememberLinked(null, start, end));
        Assert.Equal(1, pending.Count);
        var next = end with { First = end.Next, Next = end.Next + 1 };
        Assert.True(pending.Covers(end, next));
        Assert.False(pending.Covers(end, next with { Journal = 8 }));
        Assert.False(pending.Covers(end, next with { First = end.Next + 1 }));
        Assert.True(pending.Continue(ReplayPage(end.Next, [new(50, 51, 1)]), end.Next, next.Next, null));
        Assert.True(pending.Publish(end, next));
        var last = next with { First = next.Next, Next = next.Next + 1 };
        var closes = new DeferredDeletes();
        Assert.True(closes.Add(Id(11), next.Next));
        Assert.True(pending.Continue(ReplayPage(next.Next, [new(0, 11, DeleteClose)]),
            next.Next, last.Next, closes));
        Assert.False(closes.RestoreWindow(pending, next.Next, last with { Journal = 8 }, ReadBudget.MaxHistoryBytes));
        Assert.True(closes.RestoreWindow(pending, next.Next, last, ReadBudget.MaxHistoryBytes));
        Assert.True(closes.Confirm(id => id == Id(10)));
    }

    [Fact]
    public void LinkHistoryRejectsPartialOrContradictoryProofs()
    {
        var rows = LinkedReplacement();
        var batch = LinkedBatch(rows.AsSpan(8));
        var budget = new ReadBudget(new TestClock(), largeRead: true);
        var start = new Watermark(7, 100, 108);
        var end = start with { Next = 100 + rows.Length };
        var checks = new LateWriteChecks(id => id == Id(14), _ => true, _ => false,
            (_, _) => true, new([], (_, _) => null, VerifyHistory: (_, _) => true));
        LateWritePlan? Check(LateWriteChecks proof, string? next = "cache/new") =>
            batch.CheckWrites(["cache", "late"], (file, _) => file.Child == Id(12) ? next :
                file.Child == Id(13) ? "cache/live" : "late/value", budget, proof, checkLinks: true);
        Assert.NotNull(Check(checks));
        Assert.Null(Check(checks with { Watch = null }));
        Assert.Null(Check(checks with { Parent = _ => false }));
        Assert.Null(Check(checks with { Confirm = (_, _) => false }));
        Assert.Null(Check(checks with { Gone = _ => false }));
        foreach (string? bad in new[] { null, "other/file", "cache/LIVE", "cache/.git" })
            Assert.Null(Check(checks, bad));

        string Failure(Row[] records, bool zero = true, uint owner = 10, int skip = 0)
        {
            var read = new DeleteRead(2, 0, start.Next, end);
            Dictionary<UInt128, LinkPrefix> targets = new()
            {
                [Id(11)] = new(Id(owner), true),
                [Id(12)] = new(Id(10), false)
            };
            Assert.Null(DeferredDeletes.ReadLinkedFiles(start, end with { First = 100 + skip },
                targets, budget, read, at => ReplayPage(at, records.AsSpan(skip)), (_, _, _) => zero));
            return read.Result.Stage;
        }
        Assert.Equal("link missing", Failure(rows, skip: 1));
        Assert.Equal("link identity", Failure(rows, zero: false));
        Assert.Equal("link mismatch", Failure(rows, owner: 42));
        foreach (var (index, conflict) in new (int, Row)[]
        {
            (1, new(10, 11, LinkClose)), (2, new(10, 11, 0x80000102, Source: 1)),
            (3, new(10, 11, 0x1000, FileAttributes.Normal)), (4, new(60, 11, 0x2000)),
            (7, new(10, 12, 0x103)), (15, new(11, 14, 1)), (15, new(20, 10, 0x1000, Dir)),
            (15, new(10, 11, LinkClose)), (20, new(10, 11, 0x80000001))
        })
        {
            var changed = rows.ToArray();
            changed[index] = conflict;
            Assert.Equal("link mismatch", Failure(changed));
        }
    }

    [Fact]
    public void LinkHistoryUsesOneLookbackForTheWholeBatchAndSeparatesReadFailures()
    {
        const long at = 8 * 1024 * 1024;
        var start = new Watermark(7, 0, at);
        var end = start with { Next = at + 1 };
        var clock = new TestClock();
        var budget = new ReadBudget(clock, largeRead: true);
        var target = new Dictionary<UInt128, LinkPrefix> { [Id(11)] = new(Id(10), true) };
        var link = ReplayPage(at, [new(10, 11, LinkClose)]);
        var create = ReplayPage(at - 3, Written(10, 11));
        DeleteMetrics Check(Func<long, ReadOnlyMemory<byte>> page, bool valid = false)
        {
            var read = new DeleteRead(1, 0, at, end);
            var result = DeferredDeletes.ReadLinkedFiles(start, end, target, budget, read,
                page, (_, _, _) => true);
            Assert.Equal(valid, result != null);
            return read.Result;
        }
        Assert.Equal(new DeleteMetrics(1, 0, 0, 2, at + 1, DeferredDeletes.Earlier,
            5 * 80, "link replay"), Check(position =>
                position == at - DeferredDeletes.Earlier ? create : link, true));
        Assert.Equal("link missing", Check(_ => link).Stage);
        Assert.Equal("link read", Check(_ => default).Stage);
        clock.Milliseconds = 50;
        Assert.Equal("link timeout", Check(_ => link).Stage);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void DeleteHistoryWindowCannotHideConflictsWhenTheJournalRotates(bool asParent, bool together)
    {
        var before = new Watermark(7, 100, 100);
        var first = before with { Next = 105 };
        var second = first with { Next = 109 };
        Row conflict = asParent ? new(12, 70, 1) : new(10, 12, 1);
        var page = ReplayPage(100, [.. Written(10, 11), new(10, 11, LinkClose), conflict]);
        var pending = Assert.IsType<DeferredDeletes>(new DeferredDeletes.Prefix()
            .Remember(page, 100, 105, false, true, null));
        Assert.True(pending.Publish(before, first));
        var other = ReplayPage(105, [.. Written(10, 12), new(10, 12, LinkClose)]);
        Assert.True(pending.Continue(other, 105, 109, null));
        Assert.Same(pending, new DeferredDeletes.Prefix().Remember(other, 105, 109, false, true, pending));
        Assert.Equal(2, pending.Count);
        Assert.True(pending.Publish(first, second));
        if (!together)
        {
            var older = new DeferredDeletes();
            Assert.True(older.Add(Id(11), 109));
            var next = second with { Next = 110 };
            Assert.True(pending.Continue(ReplayPage(109, [new(0, 11, DeleteClose)]), 109, 110, older));
            Assert.True(older.RestoreWindow(pending, 109, next, ReadBudget.MaxHistoryBytes));
            pending = Assert.IsType<DeferredDeletes>(pending.CopyExcept(older));
            Assert.True(pending.Publish(second, next));
            second = next;
        }
        var end = second with { First = second.Next, Next = 111 };
        var closes = new DeferredDeletes();
        if (together) Assert.True(closes.Add(Id(11), 109));
        Assert.True(closes.Add(Id(12), 110));
        Assert.True(pending.Covers(second, end));
        Row[] terminals = [new(0, 11, DeleteClose), new(0, 12, DeleteClose)];
        Assert.True(pending.Continue(ReplayPage(second.Next, terminals.AsSpan(together ? 0 : 1)),
            second.Next, 111, closes));
        Assert.False(closes.RestoreWindow(pending, second.Next, end, ReadBudget.MaxHistoryBytes));
    }

    [Fact]
    public void DeleteHistoryWindowCoversTheOldestBirthEvenBeyondTheReadLimit()
    {
        const long middle = 8 * 1024 * 1024, close = middle + ReadBudget.MaxHistoryBytes;
        var before = new Watermark(7, 0, 0);
        var first = before with { Next = middle };
        var second = first with { Next = close };
        var page = ReplayPage(0, [.. Written(10, 11), new(10, 11, LinkClose), new(12, 70, 1)]);
        WriteInt64LittleEndian(page, middle);
        var pending = Assert.IsType<DeferredDeletes>(new DeferredDeletes.Prefix()
            .Remember(page, 0, middle, false, true, null));
        Assert.True(pending.Publish(before, first));
        var other = ReplayPage(middle, [.. Written(10, 12), new(10, 12, LinkClose)]);
        WriteInt64LittleEndian(other, close);
        Assert.True(pending.Continue(other, middle, close, null));
        Assert.Same(pending, new DeferredDeletes.Prefix().Remember(other, middle, close, false, true, pending));
        Assert.True(pending.Publish(first, second));
        var end = second with { Next = close + 2 };
        var closes = new DeferredDeletes();
        Assert.True(closes.Add(Id(11), close));
        Assert.True(closes.Add(Id(12), close + 1));
        Assert.True(pending.Continue(ReplayPage(close, [new(0, 11, DeleteClose), new(0, 12, DeleteClose)]),
            close, end.Next, closes));
        Assert.False(closes.RestoreWindow(pending, close, end, ReadBudget.MaxHistoryBytes));
    }

    [Theory]
    [InlineData(DeferredDeletes.Recent)]
    [InlineData(DeferredDeletes.Earlier)]
    public void DeleteHistoryWindowReusesExactlyTheFirstCompleteReplay(int window)
    {
        const long at = 5 * 1024 * 1024;
        long close = at + window + 100;
        var before = new Watermark(7, 0, at);
        var start = before with { Next = close };
        var page = ReplayPage(at, [.. Written(10, 11), new(10, 11, LinkClose)]);
        WriteInt64LittleEndian(page, close);
        var pending = Assert.IsType<DeferredDeletes>(new DeferredDeletes.Prefix()
            .Remember(page, at, close, false, true, null));
        Assert.True(pending.Publish(before, start));
        var end = start with { Next = close + 1 };
        var closes = new DeferredDeletes();
        Assert.True(closes.Add(Id(11), close));
        Assert.True(pending.Continue(ReplayPage(close, [new(0, 11, DeleteClose)]), close, end.Next, closes));
        Assert.False(closes.Restore(pending, close, end, ReadBudget.MaxHistoryBytes));
        Assert.True(closes.RestoreWindow(pending, close, end, ReadBudget.MaxHistoryBytes));
        Assert.True(closes.Confirm(id => id == Id(10)));
    }

    [Fact]
    public void LateWriteAfterIndependentTerminalStillChecksEveryOtherFileAndSuffix()
    {
        var page = ReplayPage(100, [.. Written(10, 11), new(10, 11, LinkClose), new(0, 11, DeleteClose)]);
        long at = 100;
        var closes = new DeferredDeletes();
        Assert.True(closes.Add(Id(11), 104));
        Assert.True(closes.Replay(page, ref at, 105));
        Assert.True(closes.Confirm(id => id == Id(10)));
        var batch = new ImportedDirectories();
        var parent = new ParentId(Id(20), true);
        batch.RecordTerminal(closes);
        var expected = new HashSet<UInt128> { parent.Value };
        for (uint id = 30; id < 42; id++)
        {
            batch.Record(parent, Id(id), 0x80000000, Archive);
            expected.Add(Id(id));
        }
        batch.Locate(parent, "late");
        var budget = new ReadBudget(new TestClock());
        LateWritePlan? Check(bool suffix) => batch.CheckWrites(["late"],
            (file, _) => $"late/{file.Child}", budget,
            new(_ => false, _ => false, _ => false, (all, _) => suffix && all.SetEquals(expected)));
        batch.VerifyLateTerminals(closes, 103);
        Assert.Null(Check(true));
        Assert.False(batch.NeedsFullCloseRead(budget));
        batch.VerifyLateTerminals(closes, 104);
        Assert.True(batch.NeedsFullCloseRead(budget));
        Assert.Null(Check(false));
        Assert.Equal(GapDetailCode.LateWriteConfirmation, batch.LateWriteFailure);
        var plan = Assert.NotNull(Check(true));
        var paths = new List<PathChange>();
        expected.Remove(parent.Value);
        plan.Apply(paths, id => Assert.True(expected.Remove(id)));
        Assert.Empty(expected);
        Assert.Equal(12, paths.Count);
        batch.RecordTerminal(closes);
        Assert.Null(Check(true));
        Assert.Equal(GapDetailCode.LateWriteCapture, batch.LateWriteFailure);
    }
}
