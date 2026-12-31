using static System.Buffers.Binary.BinaryPrimitives;
using static FastGit.JournalFence;

namespace FastGit;

public sealed class RemovedParentTests
{
    private readonly record struct Entry(UInt128 Child, UInt128 Parent,
        uint Reason, uint Attributes = 0x20, uint Source = 0);

    private const int Size = 80;
    private static readonly UInt128 Outer = (UInt128)1 << 96;
    private static readonly UInt128 Parent = Outer + 1, Leaf = Outer + 2;
    private static readonly Entry[] Timestamped =
    [
        new(Parent, Outer, 0x100, 0x10), new(Parent, Outer, 0x80000100, 0x10),
        new(Leaf, Parent, 0x100), new(Leaf, Parent, 0x102),
        new(Leaf, Parent, 0x8102), new(Leaf, Parent, 0x80008102),
        new(Leaf, Parent, 0x80010000), new(Parent, Outer, 0x80000200, 0x10),
        new(Leaf, 0, 0x80000200)
    ];

    private static Entry[] RenameOnCreate(UInt128 child, UInt128 parent) =>
    [
        new(child, parent, 0x100), new(child, parent, 0x102),
        new(child, parent, 0x1102), new(child, parent, 0x2102), new(child, parent, 0x80002102)
    ];

    private static readonly UInt128 Sibling = Leaf + 1;
    private static readonly Entry[] Renamed =
        [.. Timestamped[..2], .. RenameOnCreate(Leaf, Parent), .. Timestamped[6..]];
    private static readonly Entry[] NamedSibling =
        [.. RenameOnCreate(Sibling, Parent), new(Sibling, Parent, 0x80000200)];

    private static byte[] Page(int start, ReadOnlySpan<Entry> records)
    {
        byte[] buffer = new byte[8 + records.Length * Size];
        WriteInt64LittleEndian(buffer, (start + records.Length) * Size);
        var data = buffer.AsSpan(8);
        foreach (var record in records)
        {
            WriteInt32LittleEndian(data, Size);
            WriteUInt16LittleEndian(data[4..], 3);
            WriteUInt128LittleEndian(data[8..], record.Child);
            WriteUInt128LittleEndian(data[24..], record.Parent);
            WriteInt64LittleEndian(data[40..], start++ * Size);
            WriteUInt32LittleEndian(data[56..], record.Reason);
            WriteUInt32LittleEndian(data[60..], record.Source);
            WriteUInt32LittleEndian(data[68..], record.Attributes);
            data = data[Size..];
        }
        return buffer;
    }

    private sealed class Clock : TimeProvider
    {
        public long Now;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Now;
    }

    private static bool Accepts(Entry[] records, int start = 0, int first = 0,
        HashSet<UInt128>? anchors = null, Func<UInt128, bool>? outside = null,
        Entry[]? suffix = null, Func<Watermark?>? query = null, Clock? clock = null,
        Action<int>? onRead = null, bool expectTimeout = false)
    {
        var closes = new DeferredDeletes();
        for (int i = start; i < records.Length; i++)
            if (records[i].Parent == 0 && records[i].Reason == 0x80000200 &&
                !closes.Add(records[i].Child, i * Size)) return false;
        var end = new Watermark(5, 0, records.Length * Size);
        long at = first * Size;
        for (int i = first; i < records.Length; i += 3)
            if (!closes.Replay(Page(i, records.AsSpan(i, Math.Min(3, records.Length - i))),
                ref at, end.Next, collectRemoved: true)) return false;
        if (!closes.CheckRemoved) return false;
        Assert.False(closes.Confirm(_ => true));
        Assert.False(closes.DirectOnly);
        Entry[] all = [.. records, .. suffix ?? []];
        var budget = new ReadBudget(clock ?? new Clock(), true);
        int maxHistory = budget.BeginHistory();
        bool accepted = closes.VerifyRemovedParents(first * Size, start * Size, end,
            budget, maxHistory, anchors ?? [], Read,
            ids => ids.All(outside ?? (id => id == Outer)),
            query ?? (() => end with { Next = all.Length * Size }), out bool timedOut);
        Assert.Equal(expectTimeout, timedOut);
        return accepted;

        ReadOnlyMemory<byte> Read(long position)
        {
            int i = (int)(position / Size);
            onRead?.Invoke(i);
            return Page(i, all.AsSpan(i, Math.Min(3, all.Length - i)));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void InterleavedTreesAndLiveParentsNeedEveryExteriorIdentity(
        bool closeFirst, bool createSurvivor)
    {
        UInt128 other = Outer + ((UInt128)1 << 64), second = other + 2;
        Entry[] born = createSurvivor
            ? [new(other, 9, 0x100, 0x10), new(other, 9, 0x80000100, 0x10)] : [];
        Entry[] live =
        [
            new(second, other, 0x100), new(second, other, 0x102),
            new(second, other, 0x80000102), new(second, other, 1),
            new(second, other, 0x80000001), new(second, other, 0x80010000),
            new(second, 0, 0x80000200)
        ];
        Entry[] prefix =
        [
            .. Timestamped[..3], .. born, .. live[..2], .. Timestamped[3..6], live[2],
            new(Leaf, Parent, 4), live[3], new(Leaf, Parent, 6), live[4],
            new(Leaf, Parent, 0x80000006), Timestamped[6], live[5]
        ];
        Entry[] records = closeFirst
            ? [.. prefix, live[6], Timestamped[8], Timestamped[7]]
            : [.. prefix, Timestamped[7], Timestamped[8], live[6]];
        HashSet<UInt128> exterior = [Outer, other];
        Assert.True(Accepts(records, start: prefix.Length, outside: exterior.Remove));
        Assert.Empty(exterior);
        Assert.False(Accepts(records, outside: id => id == other));
        Assert.False(Accepts(records, outside: id => id == Outer));
        foreach (var id in new[] { Outer, Parent, Leaf, other, second })
            Assert.False(Accepts(records, anchors: [id], outside: _ => true));
        foreach (var conflict in new Entry[]
        {
            new(other, 9, 0x80000200, 0x10), new(other, 9, 0x100, 0x10),
            new(second, other, 1), new(9, second, 0x100), new(9, other, 0x100, 0x10),
            new(Parent, Outer, 0x100, 0x10), new(9, Parent, 0x100),
            new(Leaf, Parent, 1), new(9, 8, 0x2000, 0x10)
        })
            Assert.False(Accepts(records, outside: _ => true, suffix: [conflict]));

        // No additional alias, move or writer is safe, even in a different
        // branch from the first disappearing parent.
        foreach (var edit in new Entry[]
        {
            live[3] with { Parent = Parent }, live[3] with { Source = 1 },
            live[3] with { Attributes = 0x420 }, new(second, other, 0x80010000),
            new(Leaf, Parent, 0x80010000), new(Leaf, other, 0x1000)
        })
            Assert.False(Accepts([.. records[..(prefix.Length - 4)], edit,
                .. records[(prefix.Length - 4)..]], outside: _ => true));
    }

    [Fact]
    public void AnEarlierSurvivingFileCannotHideAnAncestorMoveBeforeTheDeletedTree()
    {
        UInt128 second = Leaf + 9;
        Entry[] early =
        [
            new(second, Outer, 0x100), new(second, Outer, 0x102),
            new(second, Outer, 0x80000102), new(second, Outer, 0x80010000)
        ];
        Entry[] late = [.. Timestamped, new(second, 0, 0x80000200)];
        int start = early.Length + late.Length - 2;
        Assert.True(Accepts([.. early, .. late], start: start));
        Assert.False(Accepts([.. early, new(8, 7, 0x1000, 0x10), .. late], start: start + 1));
        Assert.False(Accepts([.. early, new(8, 7, 0x80000200, 0x10), .. late],
            start: start + 1, anchors: [8]));
    }

    [Fact]
    public void ADeletedDirectoryNeedsItsOwnBirthEvenWhenEveryFileIsComplete()
    {
        var closes = new DeferredDeletes();
        Assert.True(closes.Add(Leaf, 8 * Size));
        var end = new Watermark(5, 0, 9 * Size);
        foreach (int first in new[] { 2, 1, 0 })
        {
            closes.Rewind();
            long at = first * Size;
            Assert.True(closes.Replay(Page(first, Timestamped.AsSpan(first)),
                ref at, end.Next, collectRemoved: true));
            var budget = new ReadBudget(new Clock(), true);
            int maxHistory = budget.BeginHistory();
            bool verified = closes.VerifyRemovedParents(first * Size, 8 * Size, end,
                budget, maxHistory, [],
                _ => Page(first, Timestamped.AsSpan(first)), ids => ids.SetEquals([Outer]),
                () => end, out bool timedOut);
            Assert.False(timedOut);
            Assert.Equal(first == 0, verified);
            Assert.Equal(first != 0, closes.MissingStart);
        }
    }

    [Fact]
    public void OnlyCompleteUnlinksCanOutliveTheirDirectory()
    {
        foreach (Entry[] records in new Entry[][]
        {
            Timestamped, Renamed,
            [.. Renamed[..2], .. NamedSibling, .. Renamed[2..]],
            [.. Timestamped[..4], new(Leaf, Parent, 0x103), new(Leaf, Parent, 0x80000103),
                .. Timestamped[6..]],
            [.. Timestamped[..4], new(Leaf, Parent, 0x80000102), .. Timestamped[6..]],
            [.. Timestamped[..3], new(Leaf, Parent, 0x8100, 0x220),
                new(Leaf, Parent, 0x8102, 0x220), new(Leaf, Parent, 0x8103, 0x220),
                new(Leaf, Parent, 0x80008103), .. Timestamped[6..]]
        })
        {
            Assert.True(Accepts(records));
            Assert.True(Accepts(records, start: records.Length - 1));
            Assert.False(Accepts(records, start: records.Length - 1, first: 1));
            for (int i = 0; i < records.Length; i++)
            {
                Assert.False(Accepts([.. records[..i], .. records[(i + 1)..]]));
                Assert.False(Accepts(Replace(records[i] with { Parent = 88 })));
                Assert.False(Accepts(Replace(records[i] with { Source = 1 })));
                Assert.False(Accepts(Replace(records[i] with { Attributes = 0x420 })));
                Entry[] Replace(Entry e) => [.. records[..i], e, .. records[(i + 1)..]];
            }
        }
    }

    [Fact]
    public void RenamingOnCreateCannotProveALiveParentOrSeedAPrefix()
    {
        Entry[] file = [.. RenameOnCreate(Leaf, Parent), Timestamped[6], Timestamped[8]];
        int terminal = (file.Length - 1) * Size;
        Assert.Null(new DeferredDeletes.Prefix().Remember(Page(0, file[..^1]),
            0, terminal, false, true, null));
        var closes = new DeferredDeletes();
        Assert.True(closes.Add(Leaf, terminal));
        long at = 0;
        Assert.False(closes.Replay(Page(0, file), ref at, file.Length * Size,
            collectRemoved: true) && closes.Confirm(_ => true));
        Assert.False(closes.DirectOnly);
        Assert.False(closes.TryScope(@"E:\Repo", @"E:\Repo\Code", 1));
        Assert.Null(closes.IndexReplacement(Parent));
    }

    [Fact]
    public void EveryRenameOnCreateNeedsItsOwnRemovedParentAndMatchingBatch()
    {
        UInt128 folder = Sibling + 1, child = folder + 1;
        Entry[] second = [.. RenameOnCreate(child, folder), new(child, folder, 0x80010000),
            new(child, 0, 0x80000200)];
        Entry[] nested = [new(folder, Parent, 0x100, 0x10), new(folder, Parent, 0x80000100, 0x10),
            .. second, new(folder, Parent, 0x80000200, 0x10)];
        Assert.True(Accepts([.. Renamed[..2], .. nested, .. Renamed[2..]]));
        Assert.False(Accepts([.. Renamed, .. second], outside: _ => true));
        Assert.False(Accepts([.. Renamed[..2], .. nested, .. Timestamped[2..]]));
        Assert.False(Accepts([.. Timestamped[..2], .. NamedSibling, .. Timestamped[2..]]));

        // Sharing a disappearing ancestor is insufficient for a named sibling.
        Assert.True(Accepts([.. Renamed[..2], .. nested, Renamed[^2]]));
        Assert.False(Accepts([.. Renamed[..2], .. NamedSibling, .. nested, Renamed[^2]]));
        Assert.True(Accepts([new(7, 8, 0x1102), .. Timestamped]));
    }

    [Fact]
    public void RenameIdentitiesMustBeExclusiveFromLookbackThroughSuffix()
    {
        Entry[] rows = [.. Renamed[..2], .. NamedSibling, .. Renamed[2..]];
        Assert.False(Accepts(rows, outside: _ => false));
        foreach (var id in new[] { Outer, Parent, Leaf, Sibling })
            Assert.False(Accepts(rows, anchors: [id]));
        foreach (var id in new[] { Leaf, Sibling })
        foreach (var conflict in new Entry[] { new(id, 8, 1), new(7, id, 1) })
        {
            Assert.False(Accepts([conflict, .. rows], start: rows.Length));
            Assert.False(Accepts(rows, suffix: [conflict]));
        }
        Assert.False(Accepts([.. Renamed[..2], .. NamedSibling[..^1],
            new(Sibling, Parent, 0x80010000), NamedSibling[^1], .. Renamed[2..]]));
    }

    [Fact]
    public void ShortCopiesRequireAnOutsideParentEvenForAnObservedIndex()
    {
        foreach (uint write in new uint[] { 0x103, 0x8102 })
        {
            Entry[] rows = [.. Timestamped[2..4], new(Leaf, Parent, write),
                new(Leaf, Parent, write | 0x80000000), Timestamped[6], Timestamped[8]];
            var closes = new DeferredDeletes();
            Assert.True(closes.Add(Leaf, 5 * Size));
            long position = 0;
            var end = new Watermark(5, 0, 6 * Size);
            Assert.True(closes.Replay(Page(0, rows), ref position, end.Next));
            Assert.False(closes.Confirm(_ => false));
            Assert.True(closes.Confirm(id => id == Parent));
            Assert.False(closes.TryScope(@"E:\Repo", @"E:\Repo\Code", 1));
            var directory = new FileIdentity(10, Parent);
            var indexes = new IndexUnlinks(directory);
            var stamp = end with { Next = 4 * Size };
            indexes.Remember(new(10, Leaf), stamp, stamp);
            Assert.False(closes.KnownMetadata(directory, null, end, indexes, new(10, Leaf + 1)));
        }
    }

    [Fact]
    public void NestedLifetimesRequireOneSurvivingOutsideAncestor()
    {
        UInt128 nested = Parent + 8, other = Leaf + 8;
        var sub = Timestamped.Select(r => r.Child == Parent
            ? r with { Child = nested, Parent = Parent }
            : r with { Child = other, Parent = r.Parent == 0 ? 0 : nested }).ToArray();
        Entry[] rows = [.. Timestamped[..6], .. sub[..7], Timestamped[6],
            sub[7], Timestamped[7], sub[8], Timestamped[8]];
        int requests = 0;
        Assert.True(Accepts(rows, outside: id => ++requests == 1 && id == Outer));
        Assert.Equal(1, requests);
        Assert.False(Accepts(rows, outside: _ => false));
        foreach (var anchor in new[] { Parent, Leaf, nested, other, Outer })
            Assert.False(Accepts(rows, anchors: [anchor]));
        Assert.False(Accepts([.. rows[..14], rows[15], rows[14], .. rows[16..]]));
        Assert.False(Accepts([.. rows[..13], rows[14], rows[15], rows[13], .. rows[16..]]));
    }

    [Fact]
    public void AConflictingPrefixOrSuffixCannotBeIgnored()
    {
        foreach (var conflict in new Entry[]
        {
            new(7, Leaf, 1), new(Leaf, Parent, 0x80010000), new(8, Parent, 0x80010000),
            new(Parent, Outer, 0x100, 0x10), new(Parent, Outer, 0x80000200, 0x10),
            new(Outer, 7, 0x80000200, 0x10), new(7, 8, 0x1000, 0x10),
            new(7, 8, 0x100000, 0x10)
        })
        {
            Assert.False(Accepts([conflict, .. Timestamped]));
            Assert.False(Accepts(Timestamped, suffix: [conflict]));
        }
        Assert.False(Accepts([.. Timestamped[..6], new(7, Parent, 0x80010000),
            .. Timestamped[6..]]));
        Assert.False(Accepts(Timestamped, suffix: [new(7, Outer, 0x100, 0x10)]));
        Assert.True(Accepts(Timestamped, suffix: [new(7, 8, 1)]));
        Assert.False(Accepts(Timestamped, query: () => new(4, 0, 9 * Size)));
        Assert.False(Accepts(Timestamped, query: () => new(5, 1, 9 * Size)));
        int queries = 0;
        Assert.False(Accepts(Timestamped, suffix: [new(7, 8, 1)],
            query: () => ++queries == 1 ? new(5, 0, 10 * Size) : null));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ATimeoutCannotHideAFailedLookupOrConflictingRecord(bool valid)
    {
        var clock = new Clock();
        Assert.False(Accepts(Timestamped, clock: clock, expectTimeout: valid,
            outside: _ =>
            {
                clock.Now = 1000;
                return valid;
            }));
        clock.Now = 0;
        Assert.False(Accepts(Timestamped, clock: clock, expectTimeout: valid,
            query: () =>
            {
                clock.Now = 1000;
                return valid ? new(5, 0, 9 * Size) : null;
            }));
        clock.Now = 0;
        Assert.False(Accepts(Timestamped, clock: clock, expectTimeout: valid,
            suffix: [new(valid ? 7 : Leaf, 8, 1)], onRead: i =>
            {
                if (i == Timestamped.Length) clock.Now = 1000;
            }));
        Assert.Equal(1000, clock.Now);
    }
}
