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
    private static Watermark Mark(int i) => new(5, 0, Usn(i));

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
        Func<UInt128, bool>? outside = null, Clock? clock = null)
    {
        return VerifyTransientDirectory(Candidate, Mark(0),
            Mark(end ?? records.Length), new ReadBudget(clock ?? new Clock()),
            position =>
            {
                int i = (int)((position - Usn(0)) / Size);
                Assert.Equal(Usn(i), position);
                return Page(i, records.AsSpan(i, Math.Min(perPage, records.Length - i)));
            }, outside ?? (id => id == Outer), query ?? (() => Mark(records.Length)));
    }

    [Fact]
    public void OnlyTheOriginalRangeCanProveAnExteriorDirectory()
    {
        Assert.True(Accepts(Batch, perPage: 2));
        Assert.True(Accepts([new(9, Outer, 1), .. Batch[..3],
            new(7, 0, 0x80000200), .. Batch[3..], new(8, Outer, 1)], end: 9));
        Assert.False(Accepts(Batch, outside: _ => false));
        Assert.False(Accepts(Batch, end: Batch.Length - 1));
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
            Assert.False(Accepts([.. Batch, conflict], end: Batch.Length));
        }
        foreach (uint change in new uint[] { 0x100, 0x200, 0x10000 })
            Assert.False(Accepts([.. Batch, new(Outer, 8, change, 0x10)],
                end: Batch.Length));
    }

    [Fact]
    public void ANewSiblingCanHideAConfiguredInputDirectory()
    {
        var sibling = new Entry(Outer * 4, Outer, 0x100, 0x10);
        Assert.False(Accepts([.. Batch[..1], sibling, .. Batch[1..]]));
        Assert.False(Accepts([.. Batch, sibling]));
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
            Assert.False(Accepts(Batch, query: () => bad));
            int queries = 0;
            Assert.False(Accepts([.. Batch, new(7, 8, 1)], end: Batch.Length,
                query: () => ++queries == 1 ? Mark(8) : bad));
            Assert.Equal(2, queries);
        }
    }

    [Fact]
    public void ReplayRequiresStrictV3PagesAndSharesOneBudget()
    {
        bool Verify(byte[] page) => VerifyTransientDirectory(Candidate, Mark(0),
            Mark(7), new ReadBudget(new Clock()), _ => page, _ => true, () => Mark(7));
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

        Assert.False(Accepts(Batch, perPage: 1));
        Assert.False(Accepts([.. Batch, new(7, 8, 1)], end: 7, perPage: 2));
        var clock = new Clock();
        Assert.False(Accepts(Batch, outside: _ => { clock.Now = 100; return true; },
            clock: clock));
    }
}
