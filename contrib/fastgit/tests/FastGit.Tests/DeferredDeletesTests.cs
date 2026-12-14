using static System.Buffers.Binary.BinaryPrimitives;

namespace FastGit;

public sealed class DeferredDeletesTests
{
    private const int Size = 80;
    private static readonly UInt128 Child = ((UInt128)1 << 96) + 7;
    private static readonly UInt128 Parent = Child + 1;

    private readonly record struct Entry(UInt128 Child, UInt128 Parent,
        uint Reason, uint Source = 0, uint Attributes = 0x20);

    private static readonly Entry[] History =
    [
        new(Child, Parent, 0x100),
        new(Child, Parent, 0x102),
        new(Child, Parent, 0x80000102),
        new(Child, Parent, 0x1000),
        new(Child, Parent, 0x2000),
        new(Child, Parent, 0x80002000),
        new(Child, Parent, 0x80010000),
        new(Child, 0, 0x80000200)
    ];

    private static long Usn(int index) => (1L << 36) + index * Size;

    private static byte[] Page(int start, params Entry[] records)
    {
        byte[] page = new byte[8 + records.Length * Size];
        WriteInt64LittleEndian(page, Usn(start + records.Length));
        var data = page.AsSpan(8);
        foreach (var record in records)
        {
            WriteInt32LittleEndian(data, Size);
            WriteUInt16LittleEndian(data[4..], 3);
            WriteUInt128LittleEndian(data[8..], record.Child);
            WriteUInt128LittleEndian(data[24..], record.Parent);
            WriteInt64LittleEndian(data[40..], Usn(start++));
            WriteUInt32LittleEndian(data[56..], record.Reason);
            WriteUInt32LittleEndian(data[60..], record.Source);
            WriteUInt32LittleEndian(data[68..], record.Attributes);
            data = data[Size..];
        }
        return page;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OneFileCanSpanPagesWithOrWithoutARename(bool rename)
    {
        Entry[] records = rename ? History : [.. History[..3], .. History[^2..]];
        var deletes = new DeferredDeletes();
        Assert.True(deletes.Add(Child, Usn(records.Length - 1)));
        long position = Usn(0);
        for (int i = 0; i < records.Length; i++)
        {
            Assert.True(deletes.Replay(Page(i, records[i]), ref position,
                Usn(records.Length)));
            Assert.Equal(Usn(i + 1), position);
        }
        Assert.True(deletes.Confirm(parent => parent == Parent));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InterleavedFilesRequireEveryParentToBeOutside(bool outside)
    {
        var deletes = new DeferredDeletes();
        List<Entry> records = [];
        HashSet<UInt128> parents = [];
        foreach (var entry in History)
            for (int i = 0; i < 4; i++)
            {
                // The low halves of all four IDs are identical.
                UInt128 high = (UInt128)i << 64;
                if (entry.Parent == 0)
                {
                    parents.Add(Parent + high);
                    Assert.True(deletes.Add(Child + high, Usn(records.Count)));
                }
                records.Add(new(Child + high,
                    entry.Parent == 0 ? 0 : Parent + high, entry.Reason));
            }
        long position = Usn(0);
        Assert.True(deletes.Replay(Page(0, records.ToArray()), ref position,
            Usn(records.Count)));
        Assert.Equal(outside, deletes.Confirm(parent =>
            parents.Remove(parent) && (outside || parent != Parent)));
        if (outside)
            Assert.Empty(parents);
    }

    private static bool Accepts(Entry[] records, int? terminal = null,
        int? end = null) => ConfirmPage(Page(0, records),
        terminal ?? records.Length - 1, end ?? records.Length);

    private static bool ConfirmPage(byte[] page, int terminal, int end)
    {
        var deletes = new DeferredDeletes();
        Assert.True(deletes.Add(Child, Usn(terminal)));
        long position = Usn(0);
        return deletes.Replay(page, ref position, Usn(end)) &&
            deletes.Confirm(_ => true);
    }

    [Fact]
    public void MissingOrAlteredRecordsCannotCertifyADelete()
    {
        Assert.False(Accepts([History[0] with { Parent = 0 }, .. History[1..]]));
        for (int i = 0; i < History.Length; i++)
        {
            var entry = History[i];
            Assert.False(Accepts([.. History[..i], .. History[(i + 1)..]]));
            var copy = History.ToArray();
            copy[i] = entry with { Parent = 8 };
            Assert.False(Accepts(copy));
            copy[i] = entry with { Child = 7 };
            Assert.False(Accepts(copy));
            copy[i] = entry with { Reason = entry.Reason | 0x400 };
            Assert.False(Accepts(copy));
            copy[i] = entry with { Source = 1 };
            Assert.False(Accepts(copy));
            copy[i] = entry with { Attributes = 0x420 };
            Assert.False(Accepts(copy));
        }
    }

    [Fact]
    public void ReusedIdsAndAdditionalEventsInvalidateTheHistory()
    {
        Assert.True(Accepts([new(7, 8, 1), .. History]));
        Assert.False(Accepts([new(Child, Parent, 1), .. History]));
        Assert.False(Accepts([new(9, Child, 1), .. History]));
        Assert.False(Accepts([History[0], .. History]));
        Assert.False(Accepts([.. History[..6], .. History[3..]]));
        Assert.False(Accepts([.. History, History[0]], terminal: 7));
        Assert.False(Accepts([.. History, new(9, Child, 1)], terminal: 7));
    }

    [Fact]
    public void OnlyTheRegisteredDeleteWithinTheReadWindowCounts()
    {
        Assert.False(Accepts(History, terminal: 6));
        Assert.False(Accepts(History, end: 7));
        Assert.True(Accepts([.. History, History[0]], terminal: 7, end: 8));
    }

    [Fact]
    public void WiderReadMustReconstructTheWholeSequence()
    {
        var deletes = new DeferredDeletes();
        Assert.True(deletes.Add(Child, Usn(7)));
        long position = Usn(5);
        Assert.False(deletes.Replay(Page(5, History[5..]), ref position, Usn(8)));
        Assert.True(deletes.MissingStart);

        deletes.Rewind();
        Assert.False(deletes.MissingStart);
        position = Usn(0);
        Assert.True(deletes.Replay(Page(0, History), ref position, Usn(8)));
        Assert.True(deletes.Confirm(id => id == Parent));
        Assert.False(deletes.Replay(Page(8, new Entry(Child, Parent, 1)),
            ref position, Usn(9)));
    }

    [Fact]
    public void MovingAnAncestorOrReplacingTheParentInvalidatesItsLocation()
    {
        const uint directory = (uint)FileAttributes.Directory;
        foreach (uint reason in new uint[] { 0x1000, 0x2000, 0x100000 })
        {
            var move = new Entry(5, 6, reason, Attributes: directory);
            Assert.False(Accepts([History[0], move, .. History[1..]]));
            Assert.False(Accepts([.. History, move], terminal: 7));
        }
        Assert.False(Accepts([.. History, new(Parent, 6, 0x80000200,
            Attributes: directory)], terminal: 7));
        Assert.False(Accepts([.. History, new(Parent, 6, 0x100)], terminal: 7));
    }

    [Fact]
    public void TruncationOrOutOfRangeRecordsInvalidateThePage()
    {
        var page = Page(0, History);
        Assert.False(ConfirmPage(page[..^1], 7, 8));
        WriteInt64LittleEndian(page, Usn(7));
        Assert.False(ConfirmPage(page, 7, 8));
        WriteInt64LittleEndian(page, Usn(8));
        WriteInt64LittleEndian(page.AsSpan(8 + 40), Usn(-1));
        Assert.False(ConfirmPage(page, 7, 8));
    }

    [Fact]
    public void CandidatesAreDistinctAndBounded()
    {
        var deletes = new DeferredDeletes();
        Assert.True(deletes.Add(Child, Usn(0)));
        Assert.False(deletes.Add(Child, Usn(1)));
        deletes = new DeferredDeletes();
        for (int i = 0; i < DeferredDeletes.Limit; i++)
            Assert.True(deletes.Add(Child + (uint)i, Usn(i)));
        Assert.False(deletes.Add(Child + (uint)DeferredDeletes.Limit,
            Usn(DeferredDeletes.Limit)));
    }
}
