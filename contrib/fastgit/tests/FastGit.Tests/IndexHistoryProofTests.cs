using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace FastGit;

public sealed class IndexHistoryProofTests
{
    private const int Size = 112;
    private static readonly UInt128 High = (UInt128)1 << 127;
    private static readonly UInt128 P = High + 4673, A = High + 6118, B = High + 6131;
    private readonly record struct Entry(UInt128 Child, UInt128 Parent, uint Reason,
        string Name, uint Source = 0, uint Attributes = 0x20);

    // The preceding generation is still named at the start of the window.
    // Its deletion and the unrelated same-parent writes can straddle pages.
    private static readonly Entry[] Records =
    [
        new(6114, P, 0x80002000, "index"),
        new(A, P, 0x100, "index.lock"),
        new(A, P, 0x102, "index.lock"),
        new(A, P, 0x80000102, "index.lock"),
        new(6114, P, 0x80000200, "index"),
        new(6038, P, 0x4, "HEAD"),
        new(A, P, 0x1000, "index.lock"),
        new(A, P, 0x2000, "index"),
        new(A, P, 0x80002000, "index"),
        new(6127, P, 0x80000100, "config.lock"),
        new(B, P, 0x100, "index.lock"),
        new(B, P, 0x102, "index.lock"),
        new(B, P, 0x80000102, "index.lock"),
        new(A, P, 0x80010000, "index"),
        new(B, P, 0x1000, "index.lock"),
        new(B, P, 0x2000, "index"),
        new(B, P, 0x80002000, "index"),
        new(A, 0, 0x80000200, ""),
        new(6127, P, 0x80000200, "config.lock")
    ];

    private static long Usn(int i) => (1L << 36) + i * Size;
    private static Span<byte> Record(byte[] page, int i) => page.AsSpan(8 + i * Size, Size);

    private static void Write(byte[] page, int i, Entry item, ushort offset = 76)
    {
        var data = Record(page, i);
        data.Clear();
        WriteInt32LittleEndian(data, Size);
        WriteUInt16LittleEndian(data[4..], 3);
        WriteUInt128LittleEndian(data[8..], item.Child);
        WriteUInt128LittleEndian(data[24..], item.Parent);
        WriteInt64LittleEndian(data[40..], Usn(i));
        WriteUInt32LittleEndian(data[56..], item.Reason);
        WriteUInt32LittleEndian(data[60..], item.Source);
        WriteUInt32LittleEndian(data[68..], item.Attributes);
        WriteUInt16LittleEndian(data[72..], (ushort)Encoding.Unicode.GetBytes(item.Name, data[offset..]));
        WriteUInt16LittleEndian(data[74..], offset);
    }

    internal static (ReFSIndexHistoryRequest Request, byte[] Page) Sample()
    {
        var request = new ReFSIndexHistoryRequest(new Guid("85b68abc-ea1f-4c2b-a469-17a9664fe28c"),
            0xf0123456789abcde, 0xa123456789abcdef, Usn(0), Usn(Records.Length),
            P, A, B, Usn(1), Usn(8), Usn(13), Usn(17), 12);
        var page = new byte[8 + Records.Length * Size];
        WriteInt64LittleEndian(page, request.End);
        for (int i = 0; i < Records.Length; i++) Write(page, i, Records[i]);
        return (request, page);
    }

    private static bool Accepts(ReFSIndexHistoryRequest request, ReadOnlyMemory<byte> page) =>
        IndexHistoryProof.Verify(request, position => position == request.First ? page : default, () => false);

    private static bool Accepts(int i, Entry item)
    {
        var (request, page) = Sample();
        Write(page, i, item);
        return Accepts(request, page);
    }

    [Fact]
    public void ReadsFromFirstThroughEndWithOneReusableBuffer()
    {
        var (request, page) = Sample();
        Assert.True(Accepts(request, page));
        Assert.True(Accepts(request with { BudgetMs = 1 }, page));
        Assert.True(Accepts(4, Records[5])); // No prior index.
        Assert.True(Accepts(9, Records[9] with { Parent = P ^ High, Name = "index" }));
        Assert.True(Accepts(9, Records[9] with { Child = B ^ High }));

        byte[] shared = new byte[8 + Size * 2];
        int cursor = 0, reads = 0;
        bool single = false;
        ReadOnlyMemory<byte> Read(long position)
        {
            Assert.Equal(Usn(cursor), position);
            reads++;
            int count = !single && cursor == 0 ? 2 : 1;
            shared.AsSpan().Fill(0xff);
            page.AsSpan(8 + Size * cursor, Size * count).CopyTo(shared.AsSpan(8));
            cursor += count;
            WriteInt64LittleEndian(shared, Usn(cursor));
            return shared.AsMemory(0, 8 + Size * count);
        }
        Assert.True(IndexHistoryProof.Verify(request, Read, () => false));
        Assert.Equal(18, reads);
        Assert.Equal(Records.Length, cursor);
        // Reaching A's terminal on the last permitted page is insufficient.
        single = true;
        cursor = reads = 0;
        Assert.False(IndexHistoryProof.Verify(request, Read, () => false));
        Assert.Equal(18, reads);
        Assert.Equal(18, cursor);
    }

    [Fact]
    public void RecordsCanHaveDifferentSizesAndPaddingBetweenUsns()
    {
        var (request, page) = Sample();
        int cursor = 8;
        for (int i = 0; i < Records.Length; i++)
        {
            var record = Record(page, i);
            int length = (76 + ReadUInt16LittleEndian(record[72..]) + 7) & ~7;
            WriteInt32LittleEndian(record, length);
            record[..length].CopyTo(page.AsSpan(cursor));
            cursor += length;
        }
        Assert.True(Accepts(request, page.AsMemory(0, cursor)));
        Assert.False(Accepts(request, page.AsMemory(0, cursor - 1)));
    }

    [Fact]
    public void InvalidRequestsCannotReadEvenOnePage()
    {
        var (r, page) = Sample();
        Assert.True((r with { First = r.End - (1 << 20) }).Valid);
        Assert.True((r with { First = r.Born }).Valid);
        Assert.True((r with { First = 0, Born = 0, Placed = 8, Unlink = 16,
            Terminal = 24, End = 32 }).Valid);
        ReFSIndexHistoryRequest[] invalid =
        [
            default, r with { VolumeGuid = Guid.Empty }, r with { VolumeSerial = 0 }, r with { Journal = 0 },
            r with { Parent = 0 }, r with { OldIndex = 0 }, r with { NewIndex = 0 },
            r with { Parent = A }, r with { Parent = B }, r with { NewIndex = A },
            r with { First = -8 }, r with { First = long.MinValue, End = long.MaxValue - 7 },
            r with { First = r.End - (1 << 20) - 8 }, r with { First = r.Born + 8 },
            r with { Born = r.Placed }, r with { Placed = r.Unlink },
            r with { Unlink = r.Terminal }, r with { Terminal = r.End },
            r with { First = r.First + 1 }, r with { Born = r.Born + 1 },
            r with { Placed = r.Placed + 1 }, r with { Unlink = r.Unlink + 1 },
            r with { Terminal = r.Terminal + 1 }, r with { End = r.End + 1 },
            r with { BudgetMs = -1 }, r with { BudgetMs = 0 }, r with { BudgetMs = 13 }
        ];
        int calls = 0;
        foreach (var item in invalid)
        {
            Assert.False(item.Valid);
            Assert.False(IndexHistoryProof.Verify(item, _ => { calls++; return page; }, () => false));
        }
        Assert.Equal(0, calls);
    }

    [Fact]
    public void AllThreeFullIdsAndFourAnonymousCoordinatesMustAgree()
    {
        var (r, page) = Sample();
        ReFSIndexHistoryRequest[] different =
        [
            r with { Parent = P ^ High }, r with { OldIndex = A ^ High }, r with { NewIndex = B ^ High },
            r with { OldIndex = B, NewIndex = A }, r with { First = r.First + 8 },
            r with { Born = r.Born + 8 }, r with { Placed = r.Placed + 8 },
            r with { Unlink = r.Unlink + 8 }, r with { Terminal = r.Terminal + 8 },
            r with { End = r.End + 8 }, r with { End = r.End - 8 }
        ];
        foreach (var request in different)
        {
            Assert.True(request.Valid);
            Assert.False(Accepts(request, page));
        }
    }

    [Fact]
    public void NeitherGenerationCanChangeRolesNamesOrWriteShape()
    {
        var (request, page) = Sample();
        for (int i = 0; i < Records.Length; i++)
        {
            var e = Records[i];
            if (e.Child != A && e.Child != B) continue;
            Assert.False(Accepts(i, e with { Child = e.Child == A ? B : A }));
            Assert.False(Accepts(i, e with { Parent = e.Parent == 0 ? P : P ^ High }));
            Assert.False(Accepts(i, e with { Source = 1 }));
            Assert.False(Accepts(i, e with { Attributes = 0x30 }));
            Assert.False(Accepts(i, e with { Attributes = 0x80 }));
            Assert.False(Accepts(i, e with { Reason = e.Reason ^ 0x10000 }));
            Assert.False(Accepts(i, e with { Name = e.Name == "" ? "index" : e.Name.ToUpperInvariant() }));
            Assert.False(Accepts(i, Records[5]));
            if (e.Name != "")
                Write(page, i, e with { Name = e.Name == "index" ? "config" : "config.lock" });
        }
        Assert.False(Accepts(request, page));
        Assert.False(Accepts(13, Records[13] with { Reason = 0x10000 }));
        Assert.False(Accepts(13, Records[13] with { Name = "shadow" }));
    }

    [Fact]
    public void OnlyOneOrdinaryNamedDeletionCanPrecedeTheFirstRename()
    {
        var previous = Records[4];
        foreach (int i in new[] { 3, 6 })
        {
            var (request, page) = Sample();
            Write(page, 4, Records[i]);
            Write(page, i, previous);
            Assert.False(Accepts(request, page));
        }
        Assert.False(Accepts(5, previous));
        Assert.False(Accepts(9, previous));
        Assert.False(Accepts(18, previous));
        Assert.False(Accepts(4, previous with { Child = 0 }));
        Assert.False(Accepts(4, previous with { Child = P }));
        Assert.False(Accepts(4, previous with { Child = A }));
        Assert.False(Accepts(4, previous with { Child = B }));
        Assert.False(Accepts(4, previous with { Reason = 0x200 }));
        Assert.False(Accepts(4, previous with { Source = 1 }));
        Assert.False(Accepts(4, previous with { Attributes = 0x10 }));
        Assert.False(Accepts(4, previous with { Name = "Index" }));
        Assert.False(Accepts(4, previous with { Name = "index.lock" }));
    }

    [Fact]
    public void CorrectPerFileHistoriesCannotBeReorderedAcrossGenerations()
    {
        var (request, page) = Sample();
        Write(page, 13, Records[14]);
        Write(page, 14, Records[13]);
        Assert.False(Accepts(request with { Unlink = Usn(14) }, page));
    }

    [Fact]
    public void PrefixInterleavingAndSuffixCannotReuseIdsOrMoveDirectories()
    {
        foreach (int i in new[] { 0, 9, 18 })
        {
            foreach (UInt128 id in new[] { A, B })
            {
                Assert.False(Accepts(i, new(id, P, 0x1000, "other")));
                Assert.False(Accepts(i, new(id, P, 0x80010000, "other")));
                Assert.False(Accepts(i, new(5, id, 0x100, "child")));
            }
            Assert.False(Accepts(i, new(P, 1, 0x80000200, ".git", Attributes: 0x10)));
            Assert.False(Accepts(i, new(P, 1, 0x100, ".git", Attributes: 0x10)));
            Assert.False(Accepts(i, new(2, 1, 0x1000, "ancestor", Attributes: 0x10)));
            Assert.False(Accepts(i, new(2, 1, 0x80002000, "ancestor", Attributes: 0x10)));
        }
        foreach (int i in new[] { 9, 18 })
        {
            foreach (string name in new[] { "index", "index.lock", "InDeX", "INDEX.LOCK", "index. " })
                Assert.False(Accepts(i, new(4, P, 0x100, name)));
            Assert.False(Accepts(i, new(4, P, 0x100, "index", Attributes: 0x10)));
            Assert.False(Accepts(i, new(4, P, 0x80010002, "alias")));
            Assert.False(Accepts(i, new(4, 0, 0x80000200, "")));
        }
    }

    [Fact]
    public void UsesByteLengthsAndRuntimeOffsetsForEveryName()
    {
        var (request, page) = Sample();
        Write(page, 1, Records[1], Size - 20);
        Write(page, 8, Records[8], Size - 10);
        Write(page, 17, Records[17], 0);
        Assert.True(Accepts(request, page));
        Assert.False(Accepts(5, Records[5] with { Name = "foo\0bar" }));
        Assert.False(Accepts(5, Records[5] with { Name = "" }));
        foreach (ushort offset in new ushort[] { 0, 2, 74, 75, 77, 110, 114, ushort.MaxValue })
        {
            Write(page, 5, Records[5]);
            WriteUInt16LittleEndian(Record(page, 5)[74..], offset);
            Assert.False(Accepts(request, page));
        }
        foreach (ushort length in new ushort[] { 1, 7, 10, 38, ushort.MaxValue })
        {
            Write(page, 5, Records[5]);
            WriteUInt16LittleEndian(Record(page, 5)[72..], length);
            Assert.False(Accepts(request, page));
        }
        Write(page, 5, Records[5]);
        foreach (ushort offset in new ushort[] { 2, 75, 77, 114 })
        {
            WriteUInt16LittleEndian(Record(page, 17)[74..], offset);
            Assert.False(Accepts(request, page));
        }
        Write(page, 17, Records[17]);
        Record(page, 1)[Size - 19] = 1;
        Assert.False(Accepts(request, page));
    }

    [Fact]
    public void V3FramingAndMonotonicUsnsAreRequiredOnUnrelatedRecordsToo()
    {
        var (request, page) = Sample();
        var data = Record(page, 9);
        foreach (int size in new[] { int.MinValue, -1, 0, 72, 76, Size - 1, Size + 8, int.MaxValue })
        {
            WriteInt32LittleEndian(data, size);
            Assert.False(Accepts(request, page));
        }
        WriteInt32LittleEndian(data, Size);
        foreach (uint version in new uint[] { 0, 2, 4, 0x10003, 0xffff0003 })
        {
            WriteUInt32LittleEndian(data[4..], version);
            Assert.False(Accepts(request, page));
        }
        WriteUInt32LittleEndian(data[4..], 3);
        foreach (long usn in new[] { -8, Usn(8), Usn(8) + 8, Usn(9) + 1, Usn(10), request.End, long.MaxValue - 7 })
        {
            WriteInt64LittleEndian(data[40..], usn);
            Assert.False(Accepts(request, page));
        }
        WriteInt64LittleEndian(data[40..], Usn(9));
        Assert.True(Accepts(request, page));
    }

    [Fact]
    public void RejectsEmptyTruncatedExtraOrStalePagesAndLateResults()
    {
        var (request, page) = Sample();
        foreach (int length in new[] { 0, 7, 8, 9, 80, page.Length - 1, page.Length - Size + 8 })
            Assert.False(Accepts(request, page.AsMemory(0, length)));
        Assert.False(Accepts(request, new byte[65537]));
        foreach (long next in new[] { -8, request.First, request.End - 1, request.End + 8 })
        {
            WriteInt64LittleEndian(page, next);
            Assert.False(Accepts(request, page));
        }
        WriteInt64LittleEndian(page, request.Terminal + Size);
        Assert.False(Accepts(request, page.AsMemory(0, page.Length - Size)));
        WriteInt64LittleEndian(page, request.End);
        Assert.False(IndexHistoryProof.Verify(request, _ => throw new IOException(), () => false));
        int calls = 0;
        Assert.False(IndexHistoryProof.Verify(request, _ => { calls++; return page; }, () => true));
        Assert.Equal(0, calls);
        Assert.False(IndexHistoryProof.Verify(request, _ => { calls++; return page; }, () => calls > 0));
        Assert.Equal(1, calls);
    }
}
