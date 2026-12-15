using static System.Buffers.Binary.BinaryPrimitives;
using static FastGit.JournalFence;

namespace FastGit;

public sealed class NtfsDeletesTests
{
    private const int Size = 80;
    private static readonly UInt128 Source = (UInt128)1 << 96, Deleted = Source * 2;
    private static readonly UInt128 A = Source * 3, B = Source * 4, C = Source * 5;
    private readonly record struct Entry(UInt128 Child, UInt128 Parent,
        uint Reason, uint Attributes = 0x20, uint Source = 0);

    private static Entry Old(UInt128 id) => new(id, Source, 0x1000);
    private static Entry New(UInt128 id) => new(id, Deleted, 0x2000);
    private static Entry Close(UInt128 id) => new(id, Deleted, 0x80002200);
    private static readonly Entry[] Move = [Old(A), New(A)];
    private static long Usn(int i) => (1L << 36) + i * Size;
    private static Watermark Mark(int i) => new(5, Usn(0), Usn(i));

    private sealed class Clock : TimeProvider
    {
        public long Now { get; set; }
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Now;
    }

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

    private static bool Accepts(Entry[] records, out NtfsDeletes? pending,
        NtfsDeletes? prior = null, int start = 0, int? end = null, int moves = 1,
        bool probe = false, int perPage = 128, Func<UInt128, long, bool>? confirm = null,
        Func<UInt128, bool>? outside = null, Func<Watermark?>? query = null,
        Clock? clock = null, int first = 0, UInt128? target = null)
    {
        bool ok = NtfsDeletes.Verify(target ?? Deleted, Mark(start),
            Mark(end ?? records.Length) with { First = Usn(first) },
            new ReadBudget(clock ?? new Clock()), prior, probe, position =>
            {
                int i = (int)((position - Usn(0)) / Size);
                Assert.Equal(Usn(i), position);
                return Page(i, records.AsSpan(i, Math.Min(perPage, records.Length - i)));
            }, confirm ?? ((_, _) => true), outside ?? (_ => true),
            query ?? (() => Mark(records.Length)), out pending, out int unlinks);
        Assert.Equal(ok ? moves : 0, unlinks);
        if (!ok) Assert.Null(pending);
        return ok;
    }

    [Fact]
    public void EachUnlinkNeedsItsOwnProofEvenWhileEarlierFilesClose()
    {
        Entry[] records = [.. Move, Old(B), New(B), Close(A), Old(C), New(C), Close(C), Close(B)];
        HashSet<(UInt128, long)> expected = [(A, Usn(1)), (B, Usn(3))];
        Assert.True(Accepts(records[..4], out var first, perPage: 1, moves: 2,
            confirm: (id, usn) => expected.Remove((id, usn))));
        Assert.Empty(expected);
        Assert.NotNull(first);
        Assert.Equal(Usn(1), first.First);

        Assert.False(Accepts(records[..7], out _, first, start: 4, confirm: (_, _) => false));
        Assert.True(Accepts(records[..7], out var second, first, start: 4,
            confirm: (id, usn) => id == C && usn == Usn(6)));
        Assert.NotNull(second);
        Assert.Equal(Usn(3), second.First);
        Assert.False(Accepts([.. records[..7], Close(A)], out _, second, start: 7));
        Assert.True(Accepts(records, out var last, second, start: 7, moves: 0));
        Assert.Null(last);
    }

    [Fact]
    public void AScanProbePreservesOnlyTheExactMoveAndNeverConsumesTheClose()
    {
        int checks = 0;
        bool Confirm(UInt128 id, long usn) => id == A && usn == Usn(1) && ++checks == 1;
        Assert.True(Accepts(Move, out var first, probe: true, confirm: Confirm));
        Assert.NotNull(first);
        Assert.False(Accepts([Old(B), new(B, Source, 1), Close(A)], out _, first));
        Assert.False(Accepts([new(B, Source, 1), .. Move], out _, first));
        Assert.False(Accepts([Old(A), New(A) with { Parent = B }], out _, first, target: B));
        Entry[] records = [.. Move, Close(A)];
        Assert.True(Accepts(records, out var next, first, probe: true, confirm: Confirm));
        Assert.NotNull(next);
        Assert.True(Accepts(records, out var last, next, confirm: Confirm));
        Assert.Null(last);
        Assert.Equal(1, checks);
    }

    [Fact]
    public void TheLookupSuffixCanVetoButCannotProveOrConsume()
    {
        Entry[] records = [.. Move, Close(A)];
        Assert.True(Accepts(records, out var proof, end: 2));
        Assert.NotNull(proof);
        Assert.False(Accepts(records, out _, proof, start: 2, first: 2));
        Assert.True(Accepts(records, out var last, proof, start: 2, moves: 0));
        Assert.Null(last);
        for (int end = 2; end <= 4; end++)
            Assert.False(Accepts([.. records, Close(A)], out _, end: end));
        int checks = 0;
        Assert.False(Accepts([.. Move, Old(B), New(B)], out _, end: 2,
            confirm: (_, _) => { checks++; return true; }));
        Assert.Equal(1, checks);
    }

    [Fact]
    public void AnOrdinaryRenameAndDeleteCannotExplainADeniedParent()
    {
        Entry[] records = [.. Move, Close(A)];
        Assert.False(Accepts(records, out _, confirm: (_, _) => false));
        Assert.False(Accepts(records, out _, start: 1));
        Assert.False(Accepts(records, out _, start: 2));
        Assert.False(Accepts([Old(A), new(B, Source, 1), New(A)], out _));
        Assert.False(Accepts([.. records, new(B, Deleted, 1)], out _));
        Assert.False(Accepts([.. Move, new(A, Deleted, 0x80000200)], out _));
        for (int i = 0; i < records.Length; i++)
        {
            var item = records[i];
            foreach (var bad in new Entry[]
            {
                item with { Child = B }, item with { Parent = 0 }, item with { Source = 1 },
                item with { Attributes = 0x10 }, item with { Attributes = 0x420 },
                item with { Reason = item.Reason | 0x8000 }
            })
                Assert.False(Accepts([.. records[..i], bad, .. records[(i + 1)..]], out _));
        }
    }

    [Fact]
    public void TheOriginalDirectoryMustStayOutsideTheWorktree()
    {
        var created = new Entry(Source, C, 0x100, 0x10);
        Assert.True(Accepts([created, .. Move], out _, outside: id => id == Source));
        Assert.False(Accepts(Move, out _, outside: _ => false));
        Assert.False(Accepts([.. Move, Old(B) with { Parent = C }, New(B)], out _,
            outside: id => id == Source));
        Assert.False(Accepts([.. Move, new(Source, C, 1)], out _, end: 2));
        foreach (uint reason in new uint[] { 0x100, 0x80000200, 0x800, 0x10000 })
        {
            var changed = created with { Reason = reason };
            Assert.False(Accepts([.. Move, changed], out _));
            Assert.False(Accepts([.. Move, changed], out _, end: 2));
        }
        foreach (var change in new Entry[]
        {
            new(Source, C, 0x1000, 0x10), new(C, B, 0x1000, 0x10),
            new(C, B, 0x2000, 0x10), new(C, B, 0x100000, 0x410)
        })
        {
            Assert.False(Accepts([change, .. Move], out _));
            Assert.False(Accepts([.. Move, change], out _, end: 2));
        }
    }

    [Fact]
    public void ReusingEitherIdInvalidatesTheProofEvenOnAnUnrelatedPage()
    {
        Assert.True(Accepts(Move, out var proof));
        Assert.NotNull(proof);
        Assert.False(proof.Conflicts(Source, A, Usn(0), 0x1000));
        Assert.False(proof.Conflicts(Deleted, A, Usn(2), 0x80002200));
        foreach (var bad in new Entry[]
        {
            new(Deleted, Source, 0x1000, 0x10), new(B, A, 1), new(A, Source, 1),
            Close(A) with { Parent = Source }, new(A, Deleted, 0x10000)
        })
        {
            Assert.True(proof.Conflicts(bad.Parent, bad.Child, Usn(2), bad.Reason));
            Assert.False(Accepts([.. Move, bad], out _, end: 2));
            Assert.False(Accepts([.. Move, Close(A), bad], out _, end: 3));
        }
    }

    [Fact]
    public void ReplayRequiresCompleteV3PagesAndContinuousCoverageWithinBudget()
    {
        bool Verify(byte[] page) => NtfsDeletes.Verify(Deleted, Mark(0), Mark(2),
            new ReadBudget(new Clock()), null, false, _ => page, (_, _) => true,
            _ => true, () => Mark(2), out _, out _);
        Assert.False(Verify([]));
        Assert.False(Verify(Page(0, Move)[..^1]));
        foreach (int offset in new[] { 4, 6 })
        {
            var page = Page(0, Move);
            WriteUInt16LittleEndian(page.AsSpan(8 + offset), 2);
            if (offset == 4) WriteInt64LittleEndian(page.AsSpan(8 + 24), Usn(0));
            Assert.False(Verify(page));
        }
        var duplicate = Page(0, Move);
        WriteInt64LittleEndian(duplicate.AsSpan(8 + Size + 40), Usn(0));
        Assert.False(Verify(duplicate));

        Assert.False(Accepts(Move, out _, query: () => null));
        Assert.False(Accepts(Move, out _, query: () => Mark(2) with { Journal = 6 }));
        int queries = 0;
        Assert.False(Accepts([.. Move, Close(A)], out _, end: 2,
            query: () => ++queries == 1 ? Mark(3) : Mark(3) with { First = Usn(1) }));
        Assert.Equal(2, queries);
        Assert.False(Accepts([.. Move, Old(B), New(B), Close(A)], out _, end: 4, perPage: 1));
        var clock = new Clock();
        Assert.False(Accepts(Move, out _, clock: clock,
            confirm: (_, _) => { clock.Now = 12; return true; }));

        var full = Enumerable.Range(0, NtfsDeletes.Limit)
            .SelectMany(i => new[] { Old(A + (uint)i), New(A + (uint)i) }).ToArray();
        Assert.True(Accepts(full, out var proof, moves: NtfsDeletes.Limit));
        Assert.False(Accepts([.. full, Old(B), New(B)], out _, proof, start: full.Length));
    }

    [Fact]
    public void OnlyDirectChildrenOfTheProtectedDirectoryOnThisVolumeQualify()
    {
        const string root = @"\\?\D:\Repo";
        const string directory = @"\\?\D:\$Extend\$Deleted\";
        Assert.True(IsNtfsDeletePath(root, directory + "123"));
        Assert.False(IsNtfsDeletePath(@"\\?\D:", directory + "123"));
        Assert.False(IsNtfsDeletePath(@"\\?\D:\$Extend", directory + "123"));
        foreach (string path in new[]
        {
            "", @"\\?\C:\$Extend\$Deleted\123", @"\\?\D:\Repo\$Extend\$Deleted\123",
            @"\\?\D:\$Extend\$Deleted2\123", @"\\?\D:\$extend\$Deleted\123",
            directory, directory + ".", directory + "..", directory + @"sub\123",
            directory + "sub/123", directory + "123:stream"
        })
            Assert.False(IsNtfsDeletePath(root, path));
    }
}
