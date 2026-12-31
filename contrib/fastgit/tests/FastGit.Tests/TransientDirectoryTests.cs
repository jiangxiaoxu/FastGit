using static System.Buffers.Binary.BinaryPrimitives;
using static FastGit.GapDetailCode;
using static FastGit.JournalFence;

namespace FastGit;

public sealed partial class TransientDirectoryTests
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

    private static long Usn(int i, int size = Size) => (1L << 36) + i * size;
    private static Watermark Mark(int i, int size = Size) => new(5, Usn(0), Usn(i, size));

    private static ParentId Pair(int i)
    {
        UInt128 offset = (UInt128)(uint)i << 64;
        return new(Folder + offset, true) { FirstChild = Leaf + offset };
    }

    private static Entry[] Sequence(ParentId id, UInt128 outer) =>
        Batch.Select(item => item.Child == Folder
            ? item with { Child = id.Value, Parent = outer }
            : item with { Child = id.FirstChild, Parent = id.Value }).ToArray();

    private static byte[] Page(int first, ReadOnlySpan<Entry> records, int size = Size)
    {
        var page = new byte[8 + size * records.Length];
        WriteInt64LittleEndian(page, Usn(first + records.Length, size));
        var data = page.AsSpan(8);
        foreach (var record in records)
        {
            WriteInt32LittleEndian(data, size);
            WriteUInt16LittleEndian(data[4..], 3);
            WriteUInt128LittleEndian(data[8..], record.Child);
            WriteUInt128LittleEndian(data[24..], record.Parent);
            WriteInt64LittleEndian(data[40..], Usn(first++, size));
            WriteUInt32LittleEndian(data[56..], record.Reason);
            WriteUInt32LittleEndian(data[60..], record.Source);
            WriteUInt32LittleEndian(data[68..], record.Attributes);
            WriteUInt16LittleEndian(data[72..], (ushort)(size - 76));
            WriteUInt16LittleEndian(data[74..], 76);
            for (int offset = 76; offset < size; offset += 2) data[offset] = (byte)'x';
            data = data[size..];
        }
        return page;
    }

    private static bool Accepts(Entry[] records, int? end = null,
        int perPage = 100, Func<Watermark?>? query = null,
        Func<UInt128, bool>? outside = null, Clock? clock = null,
        int start = 0, int first = 0, ParentId[]? candidates = null,
        HashSet<UInt128>? anchors = null, Action<ParentId>? failure = null,
        GapDetailCode? expectedDetail = null, int pagesRead = 0, int size = Size,
        Func<TransientMoves, bool>? confirmMoves = null, TransientScope? scope = null)
    {
        var budget = new ReadBudget(clock ?? new Clock());
        for (int i = 0; i < pagesRead; i++) Assert.True(budget.TryBeginPage());
        bool result = VerifyTransientDirectories(candidates ?? [Candidate], Mark(start, size),
            Mark(end ?? records.Length, size) with { First = Usn(first, size) },
            budget, anchors ?? [],
            position =>
            {
                int i = (int)((position - Usn(0)) / size);
                Assert.Equal(Usn(i, size), position);
                return Page(i, records.AsSpan(i, Math.Min(perPage, records.Length - i)), size);
            }, outside ?? (id => id == Outer), confirmMoves, query ?? (() => Mark(records.Length, size)),
            out var failed, out var detail, scope);
        if (result) Assert.Null(detail);
        else
        {
            var text = Assert.NotNull(detail).Text();
            Assert.Equal(text, ActivityEntry.SafeGapDetail(text));
            if (expectedDetail != null) Assert.Equal(expectedDetail, detail);
            failure?.Invoke(failed);
        }
        return result;
    }

    [Fact]
    public void ALinkCloseDuringParentLookupStillRequiresTheEntireExteriorLifetime()
    {
        Assert.True(Replay(Batch, split: 5));
        Assert.True(Replay(Batch, split: 6));
        Assert.False(Replay(Batch[1..], split: 5));
        Assert.False(Replay([.. Batch[..4], .. Batch[5..]], split: 5));
        Assert.False(Replay([.. Batch[..5], Batch[^1]], split: 5));
        Assert.False(Replay([.. Batch[..6], Batch[^1] with { Parent = Outer + 1 }], split: 6));
        Assert.False(Replay(Batch, split: 6, outside: false));
        Assert.False(Replay(Batch, split: 6, expire: true));
        Assert.False(Replay(Batch, split: 6, suffix: new(8, Folder, 1)));
        Assert.False(Replay(Batch, split: 6, suffix: new(8, 9, 1), truncated: true));

        static bool Replay(Entry[] history, int split, bool outside = true,
            bool expire = false, Entry? suffix = null, bool truncated = false)
        {
            var clock = new Clock();
            var budget = new ReadBudget(clock, largeRead: true);
            var batch = new ParentBatch(stackalloc ParentId[3]);
            long position = Usn(0);
            try
            {
                Assert.True(budget.TryBeginPage());
                Assert.True(batch.Append(Page(0, history.AsSpan(0, split)), ref position, ref budget, out _));
                var failed = batch.Items[1];
                Assert.Equal(Folder, failed.Value);
                Assert.Equal(TransientMissingLinkClose, TransientBlocker(failed));
                clock.Now = 11;
                Assert.True(batch.TryFollowDeletion(failed, ref budget));
                Assert.False(batch.CanResolve);
                Assert.True(budget.TryBeginPage());
                Assert.True(batch.Append(Page(split, history.AsSpan(split)), ref position, ref budget, out _));
                Assert.True(batch.CanResolve);
                Assert.Equal(Folder, batch.RequiredReplay);
                Assert.False(batch.TryFollowDeletion(batch.Items[0], ref budget));
                Assert.True(batch.Items[^1].LinkChanged || batch.Items[0].LinkChanged);
                var id = batch.Items[1];
                Assert.True(batch.CanReplayLink([id], 87));
                Assert.False(batch.CanReplayLink([id], 0));
                Assert.False(batch.CanReplayLink([id], 5));
                Assert.False(batch.CanReplayLink(null, 87));
                Assert.False(batch.CanReplayLink([id, Pair(2)], 87));
                Assert.False(batch.CanReplayLink([id with { DeletedSubtree = true }], 87));
                Assert.False(batch.CanReplayLink([id with { LinkChanged = true }], 87));
                Assert.True(budget.ShortDeadline);

                int queries = 0, end = history.Length;
                var latest = Mark(end + (suffix == null ? 0 : 1));
                return VerifyTransientDirectories([id], Mark(0), Mark(end), budget, [],
                    pos => pos == Usn(0) ? Page(0, history.AsSpan(0, split)) :
                        pos == Usn(split) ? Page(split, history.AsSpan(split)) :
                        Page(end, [suffix!.Value]),
                    parent =>
                    {
                        if (expire) clock.Now = 12;
                        return outside && parent == Outer;
                    }, null, () => ++queries == 2 && truncated
                        ? latest with { First = Usn(1) } : latest,
                    out _, out _);
            }
            finally { batch.Dispose(); }
        }
    }

    [Fact]
    public void OnlyACompleteLifetimeCanProveAnExteriorDirectory()
    {
        Assert.True(Accepts(Batch, perPage: 2));
        Assert.True(Accepts([new(9, Outer, 1), .. Batch[..3],
            new(7, 0, 0x80000200), .. Batch[3..], new(8, Outer, 1)], end: 9));
        Assert.False(Accepts(Batch, outside: _ => false,
            expectedDetail: DeleteParentUnavailable));
        Assert.False(Accepts(Batch, end: Batch.Length - 1,
            expectedDetail: TransientHistoryMismatch));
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
    public void ACreatingHandleCanDeleteOnCloseAlongsideAnOrdinaryDelete()
    {
        UInt128 second = Leaf + 1;
        Entry[] rows =
        [
            .. Batch[..5], new(second, Folder, 0x100), new(second, Folder, 0x101),
            new(second, Folder, 0x103), new(second, Folder, 0x107), Batch[5],
            new(second, Folder, 0x80000307), Batch[6]
        ];
        Assert.True(Accepts(rows, perPage: 5));
        Assert.True(Accepts(rows, start: 9));
        Assert.False(Accepts([.. rows[..7], .. rows[8..]]));
        Assert.False(Accepts([.. rows, rows[5]], end: rows.Length,
            expectedDetail: TransientSuffixChanged));
        var close = rows[^2];
        foreach (var bad in new Entry[]
        {
            close with { Reason = 0x307 }, close with { Reason = 0x80000207 },
            close with { Reason = 0x80000303 }, close with { Reason = 0x80010307 },
            close with { Parent = Outer }, close with { Child = Leaf },
            close with { Source = 1 }, close with { Attributes = 0x420 }
        })
            Assert.False(Accepts([.. rows[..^2], bad, rows[^1]]));
    }

    [Fact]
    public void CombinedDeleteRequiresAnOpenCreationWithDataInTheCurrentDrain()
    {
        var close = new Entry(Leaf, Folder, 0x80000302);
        Entry[] rows = [.. Batch[..4], close, Batch[^1]];
        Assert.True(Accepts(rows, start: 4));
        Assert.False(Accepts(rows, start: 5));
        Assert.False(Accepts([.. Batch[..3], close with { Reason = 0x80000300 }, Batch[^1]]));
        Assert.False(Accepts([.. Batch[..5], close, Batch[^1]]));
        Assert.False(Accepts([.. Batch[..5], new(Leaf, Folder, 2),
            close with { Reason = 0x80000202 }, Batch[^1]]));
        Assert.False(Accepts([.. Batch[..5], new(Leaf, Folder, 2), close, Batch[^1]]));
    }

    private static Entry[] Rename(UInt128 directory, UInt128 from, UInt128 to) =>
    [
        new(directory, from, 0x1000, 0x10), new(directory, to, 0x2000, 0x10),
        new(directory, to, 0x80002000, 0x10)
    ];

    [Fact]
    public void OnlyFreshExteriorParentsCanSeparateEarlierMovesFromLaterRenames()
    {
        Entry[] prior =
        [
            .. Rename(7, 8, 9), new(10, 11, 0x100100, 0x410),
            new(10, 11, 0x80100100, 0x410), new(12, 11, 0x100000, 0x410),
            new(12, 11, 0x80100000, 0x410)
        ];
        Entry[] birth = [new(Outer, 14, 0x100, 0x10), new(Outer, 14, 0x80000100, 0x10)];
        Entry[] life = [.. Batch[..4], new(Leaf, Folder, 0x80000302), Batch[^1]];
        Entry[] later = [.. Rename(13, 15, 15), new(13, 15, 0x80000200, 0x10), .. Rename(Outer, 14, 14)];
        Entry[] rows = [.. prior, .. birth, .. life, .. later];
        int checks = 0;
        bool Confirm(TransientMoves proof)
        {
            checks++;
            Assert.Equal((UInt128)14, proof.Outers[Outer]);
            Assert.True(proof.Parents.SetEquals([14, 15]));
            Assert.True(proof.Changed.IsSupersetOf([7, 10, 12, 13, Outer, Folder]));
            return true;
        }
        Assert.True(Accepts(rows, perPage: 8, confirmMoves: Confirm));
        Assert.Equal(1, checks);
        Assert.False(Accepts(rows, confirmMoves: _ => false));
        Assert.False(Accepts(rows, confirmMoves: _ => true, outside: _ => false));
        Assert.False(Accepts(rows, confirmMoves: _ => true, anchors: [15]));
        Assert.False(Accepts(rows, confirmMoves: _ => true, start: 12));
        Assert.False(Accepts([.. rows, .. Rename(7, 8, 8)], end: rows.Length,
            confirmMoves: _ => true, expectedDetail: TransientSuffixChanged));
        Assert.False(Accepts([.. rows, new(16, Outer, 0x100, 0x10)], end: rows.Length,
            confirmMoves: _ => true, expectedDetail: TransientSuffixChanged));

        bool Verify(Entry[] records) => Accepts(records, confirmMoves: _ => true);
        Assert.False(Verify([.. birth, .. prior, .. life]));
        Assert.False(Verify([.. prior, new(Outer, 16, 1), .. birth, .. life]));
        Assert.False(Verify([.. prior, birth[0], birth[1] with { Parent = 15 }, .. life]));
        Assert.False(Verify([.. birth, .. life[..3], .. Rename(7, 8, 8), .. life[3..]]));
        Assert.False(Verify([.. birth, .. life, .. Rename(Outer, 15, 15)]));
        Assert.False(Verify([.. birth, .. life, .. Rename(13, 14, 15)]));
        Assert.False(Verify([.. birth, .. life, .. prior[3..5]]));
        Assert.False(Verify([.. rows, new(14, 17, 0x80000200, 0x10)]));
        Assert.False(Verify([new(14, 17, 2), .. rows]));
        Assert.False(Verify([.. rows, new(15, 17, 2)]));
        foreach (int i in new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, rows.Length - 2, rows.Length - 1 })
        {
            Assert.False(Verify([.. rows[..i], .. rows[(i + 1)..]]));
            Assert.False(Verify([.. rows[..i], rows[i] with { Source = 1 }, .. rows[(i + 1)..]]));
        }
    }

    [Fact]
    public void ExteriorRenamesRequireEveryCandidateAndOuterBirth()
    {
        var second = Pair(1);
        Entry[] birth = [new(Outer, 14, 0x100, 0x10), new(Outer, 14, 0x80000100, 0x10)];
        bool Verify(Entry[] rows) => Accepts(rows, candidates: [Candidate, second],
            outside: _ => true, confirmMoves: _ => true);
        Assert.True(Verify([.. birth, .. Batch, .. Sequence(second, Outer), .. Rename(Outer, 14, 14)]));
        Assert.False(Verify([.. birth, .. Batch, .. Rename(Outer, 14, 14), .. Sequence(second, Outer)]));
        Assert.False(Verify([.. birth, .. Batch, .. Sequence(second, 18), .. Rename(Outer, 14, 14)]));
        Entry[] next = [new(18, 14, 0x100, 0x10), new(18, 14, 0x80000100, 0x10)];
        Assert.True(Verify([.. birth, .. next, .. Batch, .. Sequence(second, 18), .. Rename(Outer, 14, 14)]));
        Assert.False(Verify([.. birth, .. next, .. Batch, new(18, 14, 0x80000200, 0x10),
            .. next, .. Sequence(second, 18), .. Rename(Outer, 14, 14)]));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    [InlineData(11)]
    public void InterleavedChildrenCanReopenAndRenameInsideOneExteriorDirectory(int start)
    {
        UInt128 second = Leaf + 1, third = Leaf + 2;
        Entry[] rows =
        [
            .. Batch[..4], new(Leaf, Folder, 0x103), new(Leaf, Folder, 0x8103),
            new(Leaf, Folder, 0x80008103), new(second, Folder, 0x100),
            new(third, Folder, 0x100), new(second, Folder, 0x102),
            new(second, Folder, 0x80000102), new(Leaf, Folder, 4),
            new(Leaf, Folder, 6), new(Leaf, Folder, 0x80000006),
            new(third, Folder, 0x102), Batch[5], new(second, Folder, 0x1000),
            new(third, Folder, 0x80000102), new(second, Folder, 0x2000),
            new(second, Folder, 0x80002000), new(second, Folder, 0x80000200),
            new(third, Folder, 0x1000), new(third, Folder, 0x2000),
            new(third, Folder, 0x80002000), new(third, Folder, 0x80000200), Batch[6]
        ];
        Assert.True(Accepts(rows, perPage: 8, start: start));
        foreach (int index in new[] { 7, 10, 13, 15, 16, 18, 19, 20, 24, 25 })
            Assert.False(Accepts([.. rows[..index], .. rows[(index + 1)..]], start: start));
        foreach (var bad in new[]
        {
            rows[18] with { Parent = 8 }, rows[18] with { Child = third },
            rows[18] with { Reason = 0x80010000 }, rows[18] with { Source = 1 },
            rows[18] with { Attributes = 0x10 }
        })
            Assert.False(Accepts([.. rows[..18], bad, .. rows[19..]], start: start));
        foreach (var conflict in new Entry[] { new(second, 7, 1), new(7, second, 1) })
        {
            Assert.False(Accepts([conflict, .. rows], start: start));
            Assert.False(Accepts([.. rows, conflict], start: start, end: rows.Length,
                expectedDetail: TransientSuffixChanged));
        }
        Assert.False(Accepts(rows, start: start, anchors: [third]));
        Assert.False(Accepts([.. rows[..21], new(second, Folder, 0x100), .. rows[21..]],
            start: start));
    }

    [Fact]
    public void APreviousDrainMayContainTheBirthButNeverTheTwoTerminalEvents()
    {
        for (int start = 1; start <= 5; start++)
        {
            Assert.True(Accepts(Batch, start: start, perPage: 2));
            Assert.False(Accepts(Batch, start: start, first: 1,
                expectedDetail: TransientHistoryWindow));
            Assert.False(Accepts(Batch, start: start, end: 6));
        }
        Assert.False(Accepts(Batch, start: 6));
        Assert.False(Accepts([new(Leaf, 9, 1), .. Batch], start: 6));
        Assert.True(Accepts([new(9, 8, 0x2000, 0x10), .. Batch], start: 6));
        Assert.False(Accepts([.. Batch[..3], new(8, Folder, 1), .. Batch[3..]],
            start: 6, expectedDetail: TransientHistoryMismatch));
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
    public void IdsAreExclusiveAcrossTheGroup()
    {
        foreach (var bad in new ParentId[]
        {
            Candidate, Candidate with { Extended = false }, Candidate with { Value = 0 },
            Candidate with { FirstChild = 0 }, Candidate with { FirstChild = Folder },
            Pair(1) with { FirstChild = Leaf }, Pair(1) with { Value = Leaf },
            Pair(1) with { FirstChild = Folder }
        })
            Assert.False(Accepts(Batch, candidates: [Candidate, bad]));
    }

    [Theory]
    [InlineData(64, 128)]
    [InlineData(65, 128)]
    [InlineData(65, 100)]
    [InlineData(1024, 128)]
    public void SiblingsShareOneLookupAndReplayDrainedPages(
        int count, int perPage)
    {
        var candidates = Enumerable.Range(0, count).Select(Pair).ToArray();
        var records = candidates.SelectMany(id => Sequence(id, Outer)).ToArray();
        int pages = (records.Length + perPage - 1) / perPage;
        int lookups = 0;
        Assert.True(Accepts(records, perPage: perPage, pagesRead: pages,
            candidates: candidates,
            outside: id => id == Outer && ++lookups == 1));
        Assert.Equal(1, lookups);
        if (pages > 4)
            Assert.False(Accepts(records, perPage: perPage,
                pagesRead: pages - 1, candidates: candidates,
                expectedDetail: TransientHistoryWindow));
        Assert.False(Accepts(records, perPage: perPage, pagesRead: pages,
            candidates: [.. candidates, candidates[0]],
            expectedDetail: TransientHistoryMismatch));
        records[^1] = records[^1] with { Parent = 9 };
        Assert.False(Accepts(records, perPage: perPage, pagesRead: pages,
            candidates: candidates,
            failure: id => Assert.Equal(candidates[^1], id),
            expectedDetail: TransientHistoryMismatch));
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
                expectedDetail: TransientSuffixChanged));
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
            expectedDetail: DeleteParentInScope));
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
            GapDetailCode expected = bad == null
                ? TransientInputUnavailable : TransientSuffixChanged;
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
            expectedDetail: TransientSuffixChanged));
        var clock = new Clock();
        Assert.False(Accepts(Batch, start: 5, clock: clock,
            query: () => { clock.Now = 12; return Mark(7); },
            expectedDetail: TransientTimeLimit));
    }

    [Fact]
    public void ReplayRequiresStrictV3PagesAndSharesOneBudget()
    {
        bool Verify(byte[] page)
        {
            bool verified = VerifyTransientDirectories([Candidate], Mark(0),
                Mark(7), new ReadBudget(new Clock()), [], _ => page, _ => true, null,
                () => Mark(7), out _, out var detail);
            Assert.Equal(TransientInputUnavailable, detail);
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

        Assert.False(Accepts(Batch, perPage: 1, expectedDetail: TransientHistoryWindow));
        Assert.True(Accepts([.. Batch, new(7, 8, 1)], end: 7, perPage: 2));
        Assert.False(Accepts(Batch, query: () => Mark(7) with
            { Next = Usn(7) + 8 * 1024 * 1024 + 8 }, expectedDetail: TransientHistoryWindow));
        var clock = new Clock();
        Assert.False(Accepts(Batch, outside: _ => { clock.Now = 100; return true; },
            clock: clock, expectedDetail: TransientTimeLimit));
    }

    [Fact]
    public void CompletingAReadAtTheDeadlinePreservesTheFailure()
    {
        void Reject(int end, GapDetailCode expected, params byte[][] pages)
        {
            var clock = new Clock();
            int reads = 0;
            Assert.False(VerifyTransientDirectories([Candidate], Mark(0),
                Mark(end), new ReadBudget(clock), [], _ =>
                {
                    if (++reads == pages.Length) clock.Now = 12;
                    return pages[reads - 1];
                }, _ => true, null, () => Mark(8), out _, out var detail));
            Assert.Equal(pages.Length, reads);
            Assert.Equal(expected, detail);
        }

        Reject(7, TransientInputUnavailable, Page(0, Batch)[..^1]);
        var partial = Page(0, Batch[..^1]);
        Reject(6, TransientHistoryMismatch, partial);
        Reject(7, TransientTimeLimit, partial);
        Reject(7, TransientSuffixChanged, Page(0, Batch),
            Page(7, [new(Outer, 8, 0x200, 0x10)]));
        Reject(7, TransientInputUnavailable, Page(0, Batch), Page(7, [new(8, 9, 1)])[..^1]);
        Reject(7, TransientTimeLimit, Page(0, Batch), Page(7, [new(8, 9, 1)]));

        var lookupClock = new Clock();
        Assert.False(Accepts(Batch, clock: lookupClock,
            outside: _ => { lookupClock.Now = 12; return false; },
            expectedDetail: DeleteParentUnavailable));
    }

    [Theory]
    [InlineData(0, "transient time limit")]
    [InlineData(5, "transient history window")]
    public void OnlyAnAvailableLookbackCanTimeOut(int first, string reason)
    {
        var clock = new Clock();
        var end = Mark(7) with { First = Usn(first) };
        Assert.False(VerifyTransientDirectories([Candidate], Mark(5), end,
            new ReadBudget(clock), [], position =>
            {
                Assert.Equal(Usn(5), position);
                clock.Now = 12;
                return Page(5, Batch[5..]);
            }, _ => true, null, () => end, out _, out var detail));
        Assert.Equal(reason, detail?.Text());
    }

    [Theory]
    [InlineData(8, 2)] // 1 initial page + 15 replayed pages.
    [InlineData(7, 5)] // 4 initial pages + 14 replayed pages.
    [InlineData(22, 20)] // 19 initial pages + 29 replayed pages.
    public void ALookbackCountsTheFirstAttemptButLeavesRoomForTheLookupSuffix(
        int padding, int pages)
    {
        var other = new Entry(8, 9, 1);
        Entry[] history = [.. Batch[..5],
            .. Enumerable.Repeat(other, padding), .. Batch[5..]];
        int start = history.Length - pages;
        Assert.True(Accepts(history, start: start, perPage: 1,
            pagesRead: pages));
        Assert.False(Accepts([other, .. history], start: start + 1, perPage: 1, pagesRead: pages,
            expectedDetail: TransientHistoryWindow));
        Entry[] extended = [.. history, .. Enumerable.Repeat(other, 5)];
        Assert.True(Accepts(extended, start: start, end: history.Length, perPage: 1, pagesRead: pages));
        extended[^1] = new(8, Folder, 1);
        Assert.False(Accepts(extended, start: start, end: history.Length, perPage: 1, pagesRead: pages,
            expectedDetail: TransientSuffixChanged));
        var clock = new Clock();
        Assert.False(Accepts(history, start: start, perPage: 1,
            pagesRead: pages, clock: clock,
            outside: _ => { clock.Now = 12; return true; },
            expectedDetail: TransientTimeLimit));
    }

    [Theory]
    [InlineData(80, 6553)]
    [InlineData(88, 5953)]
    public void ALookbackAccountsForPageHeadersAndWholeRecords(int size, int start)
    {
        // The prefix exceeds eight pages by one record. With five full
        // pages in the drain, only the final record is on page fourteen.
        int perPage = (PageSize - sizeof(long)) / size;
        int padding = start + 5 * perPage - Batch.Length;
        Entry[] history = [.. Batch[..5],
            .. Enumerable.Repeat(new Entry(8, 9, 1), padding), .. Batch[5..]];
        bool Verify(Entry[] records, GapDetailCode? detail = null) =>
            Accepts(records, start: start, perPage: perPage, pagesRead: 5, size: size,
                expectedDetail: detail);

        Assert.True(Verify(history));
        Assert.False(Verify(history[..^1], TransientHistoryMismatch));
        Assert.False(Verify([.. history[..^2], history[^1]], TransientHistoryMismatch));
        history[^1] = history[^1] with { Parent = 9 };
        Assert.False(Verify(history, TransientHistoryMismatch));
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
            }, _ => true, null, () => end, out _, out var detail);
        Assert.Equal<GapDetailCode?>(covered ? null : TransientInputUnavailable, detail);
        Assert.Equal(Usn(0) + (padding & ~4095L), earliest);
        Assert.Equal(covered, result);
    }
}
