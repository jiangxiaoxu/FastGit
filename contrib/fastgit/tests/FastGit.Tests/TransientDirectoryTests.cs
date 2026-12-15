using static System.Buffers.Binary.BinaryPrimitives;
using static FastGit.JournalFence;

namespace FastGit;

public sealed class TransientDirectoryTests
{
    private const int Size = 80;
    private static readonly UInt128 Outer = (UInt128)1 << 96;
    private static readonly UInt128 Folder = Outer * 2, Leaf = Outer * 3;
    private static readonly ParentId Candidate = new(Folder, true) { FirstChild = Leaf };
    private readonly record struct Entry(UInt128 Child, UInt128 Parent,
        uint Reason, uint Attributes = 0x20, uint Source = 0);

    private static readonly Entry[] Batch =
    [
        new(Folder, Outer, 0x100, 0x10),
        new(Folder, Outer, 0x80000100, 0x10),
        new(Leaf, Folder, 0x100),
        new(Leaf, Folder, 0x102),
        new(Leaf, Folder, 0x80000102),
        new(Leaf, Folder, 0x80000200),
        new(Folder, Outer, 0x80010000, 0x10)
    ];

    private sealed class Clock : TimeProvider
    {
        public long Now { get; set; }
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Now;
    }

    private static long Usn(int i) => (1L << 36) + i * Size;
    private static Watermark Mark(int i) => new(5, Usn(0), Usn(i));

    private static ParentId Pair(int i)
    {
        UInt128 offset = (UInt128)(uint)i << 64;
        return new(Folder + offset, true) { FirstChild = Leaf + offset };
    }

    private static Entry[] Sequence(ParentId id, UInt128 outer) =>
        Batch.Select(item => item.Child == Folder
            ? item with { Child = id.Value, Parent = outer }
            : item with { Child = id.FirstChild, Parent = id.Value }).ToArray();

    private static byte[] Page(int first, ReadOnlySpan<Entry> records)
    {
        var page = new byte[8 + Size * records.Length];
        WriteInt64LittleEndian(page, Usn(first + records.Length));
        var data = page.AsSpan(8);
        foreach (var record in records)
        {
            WriteInt32LittleEndian(data, Size);
            WriteUInt16LittleEndian(data[4..], 3);
            WriteUInt128LittleEndian(data[8..], record.Child);
            WriteUInt128LittleEndian(data[24..], record.Parent);
            WriteInt64LittleEndian(data[40..], Usn(first++));
            WriteUInt32LittleEndian(data[56..], record.Reason);
            WriteUInt32LittleEndian(data[60..], record.Source);
            WriteUInt32LittleEndian(data[68..], record.Attributes);
            data = data[Size..];
        }
        return page;
    }

    private static bool Accepts(Entry[] records, int? end = null,
        int perPage = 100, Func<Watermark?>? query = null,
        Func<UInt128, bool>? outside = null, Clock? clock = null,
        int start = 0, int first = 0, ParentId[]? candidates = null,
        HashSet<UInt128>? anchors = null, Action<ParentId>? failure = null,
        string? expectedDetail = null)
    {
        bool result = VerifyTransientDirectories(candidates ?? [Candidate], Mark(start),
            Mark(end ?? records.Length) with { First = Usn(first) },
            new ReadBudget(clock ?? new Clock()), anchors ?? [],
            position =>
            {
                int i = (int)((position - Usn(0)) / Size);
                Assert.Equal(Usn(i), position);
                return Page(i, records.AsSpan(i, Math.Min(perPage, records.Length - i)));
            }, outside ?? (id => id == Outer), query ?? (() => Mark(records.Length)),
            out var failed, out var detail);
        if (result) Assert.Null(detail);
        else
        {
            Assert.NotNull(detail);
            Assert.Equal(detail, ActivityEntry.SafeGapDetail(detail));
            if (expectedDetail != null) Assert.Equal(expectedDetail, detail);
            failure?.Invoke(failed);
        }
        return result;
    }

    [Fact]
    public void OnlyACompleteLifetimeCanProveAnExteriorDirectory()
    {
        Assert.True(Accepts(Batch, perPage: 2));
        Assert.True(Accepts([new(9, Outer, 1), .. Batch[..3],
            new(7, 0, 0x80000200), .. Batch[3..], new(8, Outer, 1)], end: 9));
        Assert.False(Accepts(Batch, outside: _ => false,
            expectedDetail: "delete parent unavailable"));
        Assert.False(Accepts(Batch, end: Batch.Length - 1,
            expectedDetail: "transient history mismatch"));
        for (int i = 0; i < Batch.Length; i++)
        {
            Assert.False(Accepts([.. Batch[..i], .. Batch[(i + 1)..]]));
            var item = Batch[i];
            foreach (var changed in new Entry[]
            {
                item with { Parent = 9 }, item with { Child = 8 },
                item with { Source = 1 }, item with { Attributes = item.Attributes | 0x400 },
                item with { Reason = item.Reason | 0x8000 }
            })
                Assert.False(Accepts([.. Batch[..i], changed, .. Batch[(i + 1)..]]));
        }
    }

    [Fact]
    public void APreviousDrainMayContainTheBirthButNeverTheTwoTerminalEvents()
    {
        for (int start = 1; start <= 5; start++)
        {
            Assert.True(Accepts(Batch, start: start, perPage: 2));
            Assert.False(Accepts(Batch, start: start, first: 1,
                expectedDetail: "transient history window"));
            Assert.False(Accepts(Batch, start: start, end: 6));
        }
        Assert.False(Accepts(Batch, start: 6));
        Assert.False(Accepts([new(Leaf, 9, 1), .. Batch], start: 6));
        Assert.True(Accepts([new(9, 8, 0x2000, 0x10), .. Batch], start: 6));
        Assert.False(Accepts([.. Batch[..3], new(8, Folder, 1), .. Batch[3..]],
            start: 6, expectedDetail: "transient history mismatch"));
        Assert.False(Accepts([.. Batch[..3], new(9, 8, 0x2000, 0x10), .. Batch[3..]], start: 6));

        // Both watermark checks must cover the prefix, not just this drain.
        Assert.False(Accepts(Batch, start: 5,
            query: () => Mark(7) with { First = Usn(1) }));
        int queries = 0;
        Assert.False(Accepts([.. Batch, new(8, 9, 1)], start: 5, end: 7,
            query: () => ++queries == 1 ? Mark(8) : Mark(8) with { First = Usn(1) }));
        Assert.Equal(2, queries);
    }

    [Fact]
    public void AnEarlierTailAndElevenSiblingsShareOneOuterLookup()
    {
        var candidates = Enumerable.Range(0, 12).Select(Pair).ToArray();
        var batches = candidates.SelectMany(id => Sequence(id, Outer));
        // Two empty directories overlap. A third sibling stays alive.
        Entry[] records = [.. batches, new(10, Outer, 0x100, 0x10),
            new(11, Outer, 0x100, 0x10), new(10, Outer, 0x80000100, 0x10),
            new(11, Outer, 0x80000100, 0x10), new(11, Outer, 0x80010000, 0x10),
            new(10, Outer, 0x80010000, 0x10), new(12, Outer, 0x100, 0x10),
            new(12, Outer, 0x80000100, 0x10), new(13, 0, 0x80000200)];
        int lookups = 0;
        Assert.True(Accepts(records, perPage: 24, start: 5, candidates: candidates,
            outside: id => id == Outer && ++lookups == 1));
        Assert.Equal(1, lookups);
        Assert.False(Accepts(records, start: 5, first: 1, candidates: candidates));
        Assert.False(Accepts([.. records, new(14, candidates[8].Value, 1)],
            start: 5, end: records.Length, candidates: candidates));
    }

    [Fact]
    public void InterleavedGroupsIdentifyTheFailedDirectory()
    {
        var second = Pair(1);
        ParentId[] pair = [Candidate, second];
        var other = Sequence(second, 9);
        var records = Batch.Zip(other).SelectMany(p => new[] { p.First, p.Second }).ToArray();
        HashSet<UInt128> expected = [Outer, 9];
        Assert.True(Accepts(records, candidates: pair, outside: expected.Remove));
        Assert.Empty(expected);
        ParentId failed = default;
        Assert.False(Accepts(records, candidates: pair, failure: id => failed = id));
        Assert.Equal(second, failed);
        failed = default;
        Assert.False(Accepts(records, end: records.Length - 1, candidates: pair,
            outside: _ => true, failure: id => failed = id));
        Assert.Equal(second, failed);
        Assert.False(Accepts([.. Batch, .. Sequence(second, Folder)],
            candidates: pair, outside: _ => true));
        Assert.False(Accepts([.. Batch, .. Sequence(second, Leaf)],
            candidates: pair, outside: _ => true));
    }

    [Fact]
    public void IdsAreExclusiveAcrossTheBoundedGroup()
    {
        foreach (var bad in new ParentId[]
        {
            Candidate, Candidate with { Extended = false }, Candidate with { Value = 0 },
            Candidate with { FirstChild = 0 }, Candidate with { FirstChild = Folder },
            Pair(1) with { FirstChild = Leaf }, Pair(1) with { Value = Leaf },
            Pair(1) with { FirstChild = Folder }
        })
            Assert.False(Accepts(Batch, candidates: [Candidate, bad]));

        var candidates = Enumerable.Range(0, TransientLimit).Select(Pair).ToArray();
        var records = candidates.SelectMany(id => Sequence(id, Outer)).ToArray();
        Assert.True(Accepts(records, perPage: 128, candidates: candidates));
        var extra = Pair(TransientLimit);
        Assert.False(Accepts([.. records, .. Sequence(extra, Outer)],
            perPage: 128, candidates: [.. candidates, extra]));
    }

    [Fact]
    public void ConflictsVetoTheProofEvenDuringTheExteriorLookup()
    {
        foreach (var conflict in new Entry[]
        {
            new(Leaf, 8, 1), new(8, Leaf, 1), new(8, Folder, 1),
            new(Folder, Outer, 0x80000200, 0x10), Batch[0], Batch[^1],
            new(8, 9, 0x1000, 0x10), new(8, 9, 0x2000, 0x10),
            new(8, 9, 0x100000, 0x10)
        })
        {
            Assert.False(Accepts([conflict, .. Batch]));
            Assert.False(Accepts([.. Batch, conflict], end: Batch.Length,
                expectedDetail: "transient suffix changed"));
        }
        foreach (uint change in new uint[] { 0x100, 0x200, 0x800, 0x10000 })
            Assert.False(Accepts([.. Batch, new(Outer, 8, change, 0x10)],
                end: Batch.Length));
    }

    [Fact]
    public void ANewSiblingCanHideAConfiguredInputDirectory()
    {
        var sibling = new Entry(Outer * 4, Outer, 0x100, 0x10);
        var nested = new Entry(Outer * 5, sibling.Child, 0x100, 0x10);
        Assert.True(Accepts([.. Batch[..1], sibling, .. Batch[1..]], anchors: [8]));
        Assert.True(Accepts([.. Batch, sibling, nested], anchors: [8]));
        Assert.False(Accepts([.. Batch, sibling], anchors: [sibling.Child]));
        Assert.False(Accepts([.. Batch, sibling, nested], anchors: [nested.Child]));
        Assert.False(Accepts(Batch, anchors: [Outer],
            expectedDetail: "delete parent in scope"));
        foreach (var anchor in new[] { Folder, Leaf })
            Assert.False(Accepts(Batch, anchors: [anchor]));
        foreach (uint reason in new uint[] { 0x100, 0x200, 0x800, 0x10000 })
            Assert.False(Accepts([.. Batch, nested with { Reason = reason }],
                end: Batch.Length, anchors: [nested.Child]));
        Assert.False(Accepts([.. Batch, sibling with { Reason = 0x80000100 }],
            end: Batch.Length));
        Assert.True(Accepts([.. Batch, sibling with { Parent = 7 },
            sibling with { Child = 8, Attributes = 0x20 }], end: Batch.Length));
    }

    [Fact]
    public void CoverageMustSurviveBothWatermarkChecks()
    {
        foreach (Watermark? bad in new Watermark?[]
        {
            null, Mark(6), Mark(8) with { First = Usn(1) },
            Mark(8) with { Journal = 6 }
        })
        {
            string expected = bad == null
                ? "transient input unavailable" : "transient suffix changed";
            Assert.False(Accepts(Batch, query: () => bad, expectedDetail: expected));
            int queries = 0;
            Assert.False(Accepts([.. Batch, new(7, 8, 1)], end: Batch.Length,
                query: () => ++queries == 1 ? Mark(8) : bad, expectedDetail: expected));
            Assert.Equal(2, queries);
        }
    }

    [Fact]
    public void ALookbackCannotMaskALaterFailure()
    {
        Assert.False(Accepts([.. Batch, new(8, Folder, 1)], start: 5, end: 7,
            expectedDetail: "transient suffix changed"));
        var clock = new Clock();
        Assert.False(Accepts(Batch, start: 5, clock: clock,
            query: () => { clock.Now = 12; return Mark(7); },
            expectedDetail: "transient time limit"));
    }

    [Fact]
    public void ReplayRequiresStrictV3PagesAndSharesOneBudget()
    {
        bool Verify(byte[] page)
        {
            bool verified = VerifyTransientDirectories([Candidate], Mark(0),
                Mark(7), new ReadBudget(new Clock()), [], _ => page, _ => true,
                () => Mark(7), out _, out var detail);
            Assert.Equal("transient input unavailable", detail);
            return verified;
        }
        Assert.False(Verify([]));
        Assert.False(Verify(Page(0, Batch)[..^1]));
        foreach (int offset in new[] { 4, 6 })
        {
            var page = Page(0, Batch);
            WriteUInt16LittleEndian(page.AsSpan(8 + offset), 2);
            Assert.False(Verify(page));
        }
        var duplicate = Page(0, Batch);
        WriteInt64LittleEndian(duplicate.AsSpan(8 + Size + 40), Usn(0));
        Assert.False(Verify(duplicate));

        Assert.False(Accepts(Batch, perPage: 1, expectedDetail: "transient history window"));
        Assert.False(Accepts([.. Batch, new(7, 8, 1)], end: 7, perPage: 2,
            expectedDetail: "transient history window"));
        var clock = new Clock();
        Assert.False(Accepts(Batch, outside: _ => { clock.Now = 100; return true; },
            clock: clock, expectedDetail: "transient time limit"));
    }

    [Fact]
    public void ALookbackStillCountsTheFirstAttemptAndTheLookupSuffix()
    {
        Entry[] history = [.. Batch[..5], .. Enumerable.Repeat(new Entry(8, 9, 1), 8),
            .. Batch[5..]];
        Assert.True(Accepts(history, start: 13, perPage: 1));
        Assert.False(Accepts([.. history, new(8, 9, 1)], start: 13,
            end: history.Length, perPage: 1, expectedDetail: "transient history window"));
        var clock = new Clock();
        Assert.False(Accepts(history, start: 13, perPage: 1, clock: clock,
            outside: _ => { clock.Now = 12; return true; },
            expectedDetail: "transient time limit"));
    }

    [Theory]
    [InlineData(4088, true)]
    [InlineData(4096, false)]
    public void ALookbackIsLimitedToAnAlignedHalfMebibyte(int padding, bool covered)
    {
        long cut = Usn(0) + 512 * 1024 + padding;
        var start = Mark(0) with { Next = cut };
        var end = start with { Next = cut + 2 * Size };
        var prefix = Page(0, Batch[..5]);
        WriteInt64LittleEndian(prefix, cut);
        var tail = Page(5, Batch[5..]);
        WriteInt64LittleEndian(tail, end.Next);
        WriteInt64LittleEndian(tail.AsSpan(8 + 40), cut);
        WriteInt64LittleEndian(tail.AsSpan(8 + Size + 40), cut + Size);
        long earliest = cut;
        bool result = VerifyTransientDirectories([Candidate], start, end,
            new ReadBudget(new Clock()), [], position =>
            {
                earliest = Math.Min(earliest, position);
                if (position == cut) return tail;
                return position == Usn(0) ? prefix : default;
            }, _ => true, () => end, out _, out var detail);
        Assert.Equal(covered ? null : "transient input unavailable", detail);
        Assert.Equal(Usn(0) + (padding & ~4095L), earliest);
        Assert.Equal(covered, result);
    }
}
