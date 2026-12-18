using static System.Buffers.Binary.BinaryPrimitives;
using static FastGit.JournalFence;
using static FastGit.NtfsDeletes;

namespace FastGit;

public sealed class NtfsDeletesTests
{
    private const int Size = 80;
    private const ulong Volume = (1UL << 48) + 9;
    private static readonly UInt128 Source = (UInt128)1 << 96, Deleted = Source * 2;
    private static readonly UInt128 A = Source * 3, B = Source * 4, C = Source * 5;
    private readonly record struct Entry(UInt128 Child, UInt128 Parent,
        uint Reason, uint Attributes = 0x20, uint Source = 0);

    private static Entry Old(UInt128 id) => new(id, Source, 0x1000);
    private static Entry New(UInt128 id) => new(id, Deleted, 0x2000);
    private static Entry Close(UInt128 id) => new(id, Deleted, 0x80002200);
    private static readonly Entry[] Move = [Old(A), New(A)];
    private static readonly Entry[] Closed = [.. Move, Close(A), Old(B), New(B), Close(B)];
    private static readonly Destination Seed = new(Volume, 5, Deleted, A, Usn(1));
    private static readonly Recovery Inferred = new(null, null, 1, 1);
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

    // Production reads overwrite the same buffer, including a read of the
    // prefix used to verify an earlier destination.
    private static Func<long, ReadOnlyMemory<byte>> Reader(Entry[] records, int perPage = 128)
    {
        var buffer = new byte[8 + Size * Math.Min(perPage, records.Length)];
        return position =>
        {
            int i = (int)((position - Usn(0)) / Size);
            Assert.Equal(Usn(i), position);
            var page = Page(i, records.AsSpan(i, Math.Min(perPage, records.Length - i)));
            page.CopyTo(buffer, 0);
            return buffer.AsMemory(0, page.Length);
        };
    }

    private static Recovery? Replay(Entry[] records, Destination? known, int start = 3,
        int? end = null, bool probe = false, int perPage = 128,
        Func<UInt128, long, FileState>? confirm = null, Func<UInt128, bool, bool>? outside = null,
        Func<Watermark?>? query = null, Clock? clock = null, int first = 0, int startFirst = 0,
        NtfsDeletes? prior = null, UInt128? target = null, Func<long, ReadOnlyMemory<byte>>? read = null,
        int drainPages = 0, bool largeRead = false, bool expectTimeout = false)
    {
        var budget = new ReadBudget(clock ?? new Clock(), largeRead);
        for (int i = 0; i < drainPages; i++) Assert.True(budget.TryBeginPage());
        bool verified = NtfsDeletes.Verify(target ?? Deleted, Volume,
            Mark(start) with { First = Usn(startFirst) },
            Mark(end ?? records.Length) with { First = Usn(first) },
            budget, prior, known, probe, closedBeforeWatch: null,
            read ?? Reader(records, perPage),
            confirm ?? ((_, _) => FileState.Gone), outside ?? ((_, _) => true),
            query ?? (() => Mark(records.Length)), out var recovery, out bool timedOut);
        Assert.Equal(expectTimeout, timedOut);
        if (verified) return recovery;
        Assert.Equal(default, recovery);
        return null;
    }

    private static bool Accepts(Entry[] records, out NtfsDeletes? pending,
        NtfsDeletes? prior = null, int start = 0, int? end = null, int moves = 1,
        bool probe = false, int perPage = 128, Func<UInt128, long, bool>? confirm = null,
        Func<UInt128, bool>? outside = null, Func<Watermark?>? query = null,
        int first = 0, UInt128? target = null)
    {
        var result = Replay(records, null, start, end, probe, perPage,
            (id, usn) => confirm?.Invoke(id, usn) == false ? FileState.Invalid : FileState.Verified,
            (id, _) => outside?.Invoke(id) != false, query, first: first, prior: prior, target: target);
        pending = result?.Pending;
        if (result is not { } recovery) return false;
        Assert.Equal(moves, recovery.Unlinks);
        Assert.Equal(0, recovery.FromHistory);
        if (probe || moves == 0) Assert.Null(recovery.Verified);
        return true;
    }

    private sealed class LfsHistory : IDisposable
    {
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("fastgit-lfs-");
        private readonly FileIdentity temp;
        internal string DirectoryPath { get; }
        internal LfsSnapshots Snapshots { get; }

        internal LfsHistory()
        {
            DirectoryPath = root.CreateSubdirectory("tmp").FullName;
            temp = Assert.NotNull(FileIdentity.At(DirectoryPath));
            Snapshots = new(DirectoryPath, temp, Assert.NotNull(FileIdentity.At(root.FullName)));
        }

        public void Dispose() => root.Delete(recursive: true);

        internal Entry[] Unlink(UInt128 id) =>
            [new(id, temp.Id, 0x100), new(id, temp.Id, 0x102), new(id, temp.Id, 0x80000102),
                new(id, temp.Id, 0x1000), New(id)];

        internal NtfsDeletes? Capture(Entry[] records, int perPage = 128,
            Func<UInt128, UInt128, long, FileState>? confirm = null,
            Func<Watermark?>? query = null, Clock? clock = null,
            Func<long, ReadOnlyMemory<byte>>? read = null) =>
            CaptureLfs(Snapshots, Mark(records.Length), new(clock ?? new Clock()),
                read ?? Reader(records, perPage), confirm ?? ((_, _, _) => FileState.Verified),
                query ?? (() => Mark(records.Length)));
    }

    [Fact]
    public void OnlyTheLiveLfsMoveAtStartupCanSupplyTheLaterClose()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var lfs = new LfsHistory();
        // The startup replay must not consume or replace an in-progress
        // journal sequence from the current watch.
        var live = lfs.Unlink(C);
        void Observe(Entry entry) => lfs.Snapshots.Observe(entry.Parent, entry.Child,
            entry.Reason, (FileAttributes)entry.Attributes, entry.Source);
        foreach (var entry in live[..2]) Observe(entry);
        Entry[] history = [.. lfs.Unlink(A), Close(A), .. lfs.Unlink(B)];
        int checks = 0;
        // Split the second OLD/NEW pair across two reads of the same buffer.
        var prior = lfs.Capture(history, perPage: 5, confirm: (target, child, usn) =>
        {
            Assert.Equal((Deleted, B, Usn(10)), (target, child, usn));
            checks++;
            return FileState.Verified;
        });
        Assert.NotNull(prior);
        Assert.Equal(Usn(10), prior.First);
        Assert.Equal(1, checks);
        Assert.Equal(0, lfs.Snapshots.PendingUnlinks);
        foreach (var entry in live[2..]) Observe(entry);
        Assert.Equal(1, lfs.Snapshots.PendingUnlinks);
        Assert.True(lfs.Snapshots.IsUnlinkSource(live[0].Parent, Deleted));

        Recovery? Drain(Entry close, UInt128? target = null) =>
            Replay([.. history, close], null, start: history.Length, prior: prior, target: target);
        Assert.Null(Drain(Close(A)));
        Assert.Null(Drain(Close(B) with { Parent = C }, C));
        Assert.Equal(new Recovery(null, null, 0, 0), Drain(Close(B)));
        Assert.Null(Replay([.. history, Close(B), Close(B)], null,
            start: history.Length, prior: prior));
    }

    [Fact]
    public void StartupChecksEveryPendingLfsUnlinkAtTheSameDestination()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var lfs = new LfsHistory();
        Entry[] history = [.. lfs.Unlink(A), .. lfs.Unlink(B)];
        HashSet<(UInt128, long)> expected = [(A, Usn(4)), (B, Usn(9))];
        var prior = lfs.Capture(history, perPage: 4, confirm: (target, child, usn) =>
            target == Deleted && expected.Remove((child, usn)) ? FileState.Verified : FileState.Invalid);
        Assert.NotNull(prior);
        Assert.Empty(expected);
        Assert.Equal(new Recovery(null, null, 0, 0),
            Replay([.. history, Close(B), Close(A)], null, start: history.Length, prior: prior));
        Assert.Null(lfs.Capture(history, confirm: (_, id, _) =>
            id == A ? FileState.Verified : FileState.Gone));
        Assert.Null(lfs.Capture([.. history[..^1], New(B) with { Parent = C }]));
        Assert.Null(lfs.Capture(history[1..]));
    }

    [Theory]
    [InlineData(16)]
    [InlineData(17)]
    public void StartupRetainsEveryVerifiedLfsMoveUntilItsOwnClose(int count)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var lfs = new LfsHistory();
        var files = Enumerable.Range(0, count).Select(i => A + (uint)i).ToArray();
        var history = files.SelectMany(lfs.Unlink).ToArray();
        var expected = files.Select((id, i) => (id, Usn(i * 5 + 4))).ToHashSet();
        var prior = lfs.Capture(history, confirm: (target, child, usn) =>
            target == Deleted && expected.Remove((child, usn)) ? FileState.Verified : FileState.Invalid);
        Assert.NotNull(prior);
        Assert.Empty(expected);
        Assert.Null(lfs.Capture(history, confirm: (_, id, _) =>
            id == files[^1] ? FileState.Gone : FileState.Verified));
        Entry[] records = [.. history, .. files.Select(Close)];
        Assert.Equal(new Recovery(null, null, 0, 0),
            Replay(records, null, start: history.Length, prior: prior));
        Assert.Null(Replay([.. records[..^1], Close(B)], null, start: history.Length, prior: prior));
    }

    [Fact]
    public void OnlyCompleteSiblingUnlinksBeforeStartupAreOutsideTheWatch()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var lfs = new LfsHistory();
        // A moved before B, C after B. Both closed before the watch.
        Entry[] history = [.. lfs.Unlink(A), .. lfs.Unlink(B), .. lfs.Unlink(C), Close(A), Close(C)];
        var prior = lfs.Capture(history, confirm: (target, child, usn) =>
            (target, child, usn) == (Deleted, B, Usn(9)) ? FileState.Verified : FileState.Invalid);
        Assert.NotNull(prior);
        Assert.Equal(Usn(9), prior.First);
        Assert.Equal(new Recovery(null, null, 0, 0),
            Replay([.. history, Close(B)], null, start: history.Length, prior: prior));
        Assert.Null(Replay([.. history, Close(A)], null, start: history.Length, prior: prior));
        Assert.Null(lfs.Capture([.. lfs.Unlink(B), Close(A)]));
        Assert.Null(lfs.Capture([.. lfs.Unlink(B), .. Move, Close(A)]));
        Assert.Null(lfs.Capture(history, read: Reader([.. history, Close(C)]),
            query: () => Mark(history.Length + 1)));
    }

    [Fact]
    public void StartupRequiresACompleteLfsChainAndALiveFile()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var lfs = new LfsHistory();
        var chain = lfs.Unlink(B);
        for (int i = 0; i < chain.Length; i++)
            Assert.Null(lfs.Capture([.. chain[..i], .. chain[(i + 1)..]]));
        Assert.Null(lfs.Capture([.. chain[..3], Old(B), New(B)]));
        Assert.Null(lfs.Capture([.. chain[..4], new(C, Source, 1), New(B)]));
        Assert.Null(lfs.Capture([.. chain, Close(B)]));
        Assert.Null(lfs.Capture([.. chain, new(B, Source, 1)]));
        Assert.Null(lfs.Capture([.. chain, new(C, B, 1)]));
        Assert.Null(lfs.Capture(chain, confirm: (_, _, _) => FileState.Invalid));
        Assert.Null(lfs.Capture(chain, confirm: (_, _, _) => FileState.Gone));
        Assert.Null(lfs.Capture(chain, confirm: (_, _, _) => FileState.Unavailable));

        // The final replay must still identify the very same move.
        NtfsDeletes? ReplayMove(byte[] move) => lfs.Capture(chain,
            read: p => p == Usn(3) ? move : Page(0, chain));
        Assert.Null(ReplayMove(Page(3, lfs.Unlink(A)[3..])));
        var shifted = Page(3, chain[3..]);
        WriteInt64LittleEndian(shifted.AsSpan(8 + Size + 40), Usn(4) + 8);
        Assert.Null(ReplayMove(shifted));

        Directory.Move(lfs.DirectoryPath, lfs.DirectoryPath + "-old");
        Directory.CreateDirectory(lfs.DirectoryPath);
        Assert.Null(lfs.Capture(chain));
    }

    [Fact]
    public void StartupValidatesButDoesNotConsumeAConcurrentLfsClose()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var lfs = new LfsHistory();
        var chain = lfs.Unlink(B);
        Entry[] records = [.. chain, Close(B)];
        var prior = lfs.Capture(chain, read: Reader(records), query: () => Mark(6));
        Assert.NotNull(prior);
        Assert.Equal(new Recovery(null, null, 0, 0), Replay(records, null, start: 5, prior: prior));
        int queries = 0;
        Assert.Null(lfs.Capture(chain, read: Reader(records),
            query: () => ++queries == 1 ? Mark(6) : Mark(6) with { First = Usn(1) }));
        Assert.Null(lfs.Capture(chain, read: Reader([.. chain, new(B, Deleted, 2)]),
            query: () => Mark(6)));
    }

    [Fact]
    public void StartupLfsHistoryMustStayCoveredWithinTheOriginalBudget()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var lfs = new LfsHistory();
        var chain = lfs.Unlink(B);
        Assert.NotNull(lfs.Capture(chain, perPage: 2));
        Assert.Null(lfs.Capture(chain, perPage: 1));
        Assert.Null(lfs.Capture(chain, query: () => null));
        Assert.Null(lfs.Capture(chain, query: () => Mark(4)));
        Assert.Null(lfs.Capture(chain, query: () => Mark(5) with { Journal = 6 }));
        Assert.Null(lfs.Capture(chain, query: () => Mark(5) with { First = Usn(1) }));
        var clock = new Clock();
        var read = Reader(chain);
        Assert.Null(lfs.Capture(chain, clock: clock,
            read: p => { if (p == Usn(0)) clock.Now = 8; return read(p); },
            confirm: (_, _, _) => { clock.Now = 12; return FileState.Verified; }));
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
    public void OnlyADirectLiveCheckCanEstablishTheNextDestination()
    {
        var live = Assert.NotNull(Replay(Move, null, start: 0,
            confirm: (_, _) => FileState.Verified, outside: (_, allowLfs) => allowLfs));
        Assert.Equal(Seed, live.Verified);
        Assert.NotNull(live.Pending);
        Assert.Equal(new Recovery(null, null, 0, 0),
            Replay(Closed[..3], live.Verified, start: 2, prior: live.Pending));
        Assert.Equal(Inferred, Replay(Closed, live.Verified));
        Assert.Equal(new Recovery(null, null, 2, 2),
            Replay([.. Closed, Old(C), New(C), Close(C)], live.Verified));
        Assert.Null(Replay([.. Closed, Old(C), New(C)], live.Verified));

        // Neither a preview nor replaying one of its exact moves renews the destination.
        Assert.True(Accepts(Move, out var prior, probe: true));
        Assert.Equal(new Recovery(null, null, 1, 0), Replay(Closed[..3], null,
            start: 0, prior: prior, confirm: (_, _) => FileState.Invalid));
        var preview = Assert.NotNull(Replay(Closed, Seed, probe: true));
        Assert.Equal(Inferred, preview);
        Assert.Null(Replay(Closed, Seed, first: 2, prior: preview.Pending));
        Assert.Null(Replay(Closed, Seed, confirm: (_, _) => FileState.Invalid));
        Assert.Null(Replay(Closed, null));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ANewLiveFileCannotProveItsClosedSiblingOrRelaxItsSource(bool liveFirst)
    {
        Entry[] records = liveFirst
            ? [.. Closed[..3], Old(C), New(C), .. Closed[3..]]
            : [.. Closed, Old(C), New(C)];
        static FileState Confirm(UInt128 id, long _) => id == C ? FileState.Verified : FileState.Gone;
        Assert.Null(Replay(records, null, confirm: Confirm));
        Assert.Null(Replay(records, Seed, confirm: Confirm, outside: (_, allowLfs) => allowLfs));
        Assert.Null(Replay(records, Seed, confirm: Confirm,
            query: () => Mark(records.Length) with { First = Usn(2) }));
        var mixed = Assert.NotNull(Replay(records, Seed, confirm: Confirm,
            outside: (id, allowLfs) => id == Source && !allowLfs));
        long stamp = Usn(liveFirst ? 4 : 7);
        Assert.Equal(Seed with { File = C, Usn = stamp }, mixed.Verified);
        Assert.Equal(2, mixed.Unlinks);
        Assert.Equal(1, mixed.FromHistory);
        Assert.NotNull(mixed.Pending);
        Assert.Equal(stamp, mixed.Pending.First);
    }

    [Fact]
    public void TheExactDestinationMustSurviveEveryWatermark()
    {
        Assert.Equal(Inferred, Replay(Closed, Seed, startFirst: 1, first: 1,
            query: () => Mark(6) with { First = Usn(1) }));
        foreach (var bad in new[]
        {
            Seed with { Volume = 9 }, Seed with { Journal = 6 }, Seed with { Parent = C },
            Seed with { File = C }, Seed with { Usn = Usn(2) }, Seed with { Usn = Usn(3) }
        })
            Assert.Null(Replay(Closed, bad));
        foreach (var bad in new[]
        {
            New(C), New(A) with { Parent = C }, New(A) with { Reason = 0x80002000 },
            New(A) with { Attributes = 0x420 }, New(A) with { Source = 1 }
        })
            Assert.Null(Replay([Old(A), bad, .. Closed[2..]], Seed));
        var read = Reader(Closed);
        Assert.Null(Replay(Closed, Seed, read: p => read(p == Seed.Usn ? Usn(3) : p)));
        Assert.Null(Replay(Closed, Seed, startFirst: 2));
        Assert.Null(Replay(Closed, Seed, first: 2));
        Assert.Null(Replay(Closed, Seed, query: () => Mark(6) with { First = Usn(2) }));
        int queries = 0;
        Assert.Null(Replay([.. Closed, new(C, Source, 1)], Seed, end: 6,
            query: () => ++queries == 1 ? Mark(7) : Mark(7) with { First = Usn(2) }));
        Assert.Equal(2, queries);
    }

    [Fact]
    public void HistoryCannotSupplyAMissingCloseOrHideAnIdentityChange()
    {
        Assert.Null(Replay(Closed, Seed, start: 4));
        Assert.Null(Replay(Closed[..5], Seed));
        Assert.Null(Replay(Closed, Seed, end: 5));
        Assert.Null(Replay([.. Closed[..3], .. Move, Close(A)], Seed));
        foreach (var bad in new Entry[] { Close(B), new(C, B, 1), new(B, Source, 1) })
            Assert.Null(Replay([.. Closed, bad], Seed, end: 6));

        foreach (var change in new Entry[]
        {
            new(Deleted, Source, 1), new(A, Source, 1), new(C, A, 1), Close(A),
            new(C, Source, 0x1000, 0x10), new(C, Source, 0x2000, 0x10),
            new(C, Source, 0x100000, 0x410), new(C, Source, 0x800, 0x10),
            new(C, Source, 0x10000, 0x10)
        })
        {
            Entry[] changed = [.. Closed[..3], change, .. Closed[3..]];
            Assert.Null(Replay(changed, Seed, start: 4));
            Assert.Null(Replay(changed, Seed));
            Assert.Null(Replay([.. Closed, change], Seed, end: 6));
        }
    }

    [Fact]
    public void HistoryHasItsOwnFourPagesButSharesTheBufferAndDeadline()
    {
        var other = new Entry(C, Source, 1);
        Entry[] records = [.. Closed[..3], other, other, .. Closed[3..], other];
        Assert.Equal(Inferred, Replay(records, Seed, start: 5, end: 8, perPage: 1));
        // Reading the prefix inside NEW would overwrite the still unread CLOSE.
        Assert.Equal(Inferred, Replay(records, Seed, start: 5, end: 8, perPage: 3));
        Assert.Null(Replay([.. records[..5], other, .. records[5..]], Seed,
            start: 6, end: 9, perPage: 1, drainPages: 5));
        Assert.Equal(Inferred, Replay([.. records, other], Seed, start: 5, end: 8, perPage: 1));

        var clock = new Clock();
        var read = Reader(Closed, 1);
        int prefixReads = 0;
        Assert.Null(Replay(Closed, Seed, clock: clock, expectTimeout: true,
            confirm: (_, _) => { clock.Now = 8; return FileState.Gone; },
            read: p =>
            {
                if (p < Usn(3)) { prefixReads++; clock.Now = 12; }
                return read(p);
            }));
        Assert.Equal(1, prefixReads);
    }

    [Fact]
    public void TheLookupSuffixCanFollowAFullyReplayedDrain()
    {
        var other = new Entry(C, Source, 1);
        Entry[] records = [.. Closed[..3], other, other, .. Closed[3..]];
        Assert.Null(Replay(records, Seed, perPage: 1, drainPages: 4));
        Assert.Equal(Inferred, Replay(records, Seed, perPage: 1, drainPages: 5));
        Assert.Null(Replay([.. records[..^1], Close(C)], Seed, perPage: 1, drainPages: 5));
        Assert.Equal(Inferred, Replay([.. records, other], Seed, end: 8, perPage: 1, drainPages: 5));

        Entry[] extended = [.. records, .. Enumerable.Repeat(other, 5), Close(B)];
        Assert.Null(Replay(extended, Seed, end: 8, perPage: 1, drainPages: 5));
        // The final query may cover more than the sampled suffix.
        int queries = 0;
        Assert.Equal(Inferred, Replay(extended, Seed, end: 8, perPage: 1, drainPages: 5,
            query: () => Mark(++queries == 1 ? extended.Length - 1 : extended.Length)));
        Assert.Equal(2, queries);

        var clock = new Clock();
        Assert.Null(Replay(records, Seed, perPage: 1, drainPages: 5, clock: clock,
            confirm: (_, _) => { clock.Now = 12; return FileState.Gone; }, expectTimeout: true));
    }

    [Theory]
    [InlineData(false, 8, 12)]
    [InlineData(true, 16, 40)]
    public void LookupSuffixUsesTheOriginalDeadlineAndHistoryWindow(bool largeRead, int mib, int ms)
    {
        Recovery? Check(int extra, int elapsed)
        {
            var clock = new Clock();
            var read = Reader(Closed);
            var mark = Mark(6) with { Next = Usn(6) + mib * 1024 * 1024 + extra };
            var suffix = Page(6, [new(C, Source, 1)]);
            WriteInt64LittleEndian(suffix, mark.Next);
            return Replay(Closed, Seed, drainPages: 5, largeRead: largeRead, clock: clock,
                expectTimeout: elapsed == ms,
                outside: (_, _) => { clock.Now = ms / 2; return true; },
                query: () => mark, read: position =>
                {
                    if (position != Usn(6)) return read(position);
                    Assert.Equal(0, extra);
                    clock.Now = elapsed;
                    return suffix;
                });
        }

        Assert.Equal(Inferred, Check(0, ms - 1));
        Assert.Null(Check(8, ms - 1));
        Assert.Null(Check(0, ms));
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
        bool Verify(byte[] page) => Replay(Move, null, start: 0, read: _ => page,
            confirm: (_, _) => FileState.Verified) != null;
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
        Assert.False(Accepts(Move, out _, query: () => Mark(3)));
        int queries = 0;
        Assert.False(Accepts([.. Move, Close(A)], out _, end: 2,
            query: () => ++queries == 1 ? Mark(3) : Mark(3) with { First = Usn(1) }));
        Assert.Equal(2, queries);
        Entry[] records = [.. Move, Old(B), New(B), Close(A)];
        Assert.True(Accepts(records, out var pending, end: 4, perPage: 1, moves: 2));
        Assert.NotNull(pending);
        Assert.True(Accepts([.. records, Close(B)], out var last, pending, start: 4, moves: 0));
        Assert.Null(last);
    }

    [Fact]
    public void APriorDestinationMismatchTakesPrecedenceOverAnExpiredBudget()
    {
        Assert.True(Accepts(Move, out var prior));
        Assert.NotNull(prior);
        var clock = new Clock();
        var budget = new ReadBudget(clock);
        budget.Extend();
        clock.Now = 12;
        foreach (var target in new[] { Deleted, C })
        {
            Assert.False(NtfsDeletes.Verify(target, Volume, Mark(2), Mark(3), budget,
                prior, null, false, null, _ => throw new InvalidOperationException(),
                (_, _) => FileState.Invalid, (_, _) => false, () => null,
                out var recovery, out bool timedOut));
            Assert.Equal(default, recovery);
            Assert.Equal(target == Deleted, timedOut);
        }
    }

    [Fact]
    public void AnExpiredDeadlineCannotHideAFailedProof()
    {
        var clock = new Clock();
        T Expire<T>(T result)
        {
            clock.Now += 12;
            return result;
        }

        Assert.Null(Replay(Move, null, start: 0, clock: clock, expectTimeout: true,
            confirm: (_, _) => Expire(FileState.Verified)));
        Assert.Null(Replay(Move, null, start: 0, clock: clock,
            confirm: (_, _) => Expire(FileState.Invalid)));
        Assert.Null(Replay(Move, null, start: 0, clock: clock,
            confirm: (_, _) => FileState.Verified, outside: (_, _) => Expire(false)));
        Assert.Null(Replay(Move, null, start: 0, clock: clock, expectTimeout: true,
            read: _ => Expire(Page(0, Move))));
        Assert.Null(Replay(Move, null, start: 0, clock: clock,
            read: _ => Expire(Page(0, Move)[..^1])));
        var read = Reader(Closed);
        Assert.Null(Replay(Closed, Seed, clock: clock, query: () => Mark(7),
            read: p => p == Usn(6) ? Expire(Page(6, [new(A, Source, 1)])) : read(p)));
        int queries = 0;
        Assert.Null(Replay([.. Move, Close(A)], null, start: 0, end: 2, clock: clock,
            confirm: (_, _) => FileState.Verified,
            query: () => ++queries == 1 ? Mark(3) : Expire(Mark(3) with { First = Usn(1) })));
        Assert.Equal(2, queries);
        Assert.Equal(7 * 12, clock.Now);
    }

    [Theory]
    [InlineData(128, 0)]
    [InlineData(129, 0)]
    [InlineData(128, 127)]
    [InlineData(129, 128)]
    public void EveryMoveNeedsItsOwnProofAndCloseAcrossDrains(int count, int previous)
    {
        var files = Enumerable.Range(0, count).Select(i => A + (uint)i).ToArray();
        var moves = files.SelectMany(id => new[] { Old(id), New(id) }).ToArray();
        var expected = files.Select((id, i) => (id, Usn(i * 2 + 1))).ToHashSet();
        bool Confirm(UInt128 id, long usn) => expected.Remove((id, usn));
        int start = previous * 2;
        NtfsDeletes? prior = null;
        if (previous != 0)
        {
            Assert.True(Accepts(moves[..start], out prior, moves: previous, confirm: Confirm));
            Assert.NotNull(prior);
        }
        Entry[] records = [.. moves, .. files.Select(Close)];
        Assert.True(Accepts(records, out var pending, prior, start, moves: count - previous,
            confirm: Confirm));
        Assert.Empty(expected);
        Assert.Null(pending);
        Assert.False(Accepts(records, out _, prior, start, moves: count - previous,
            confirm: (id, _) => id != files[^1]));
        Assert.False(Accepts([.. records[..^1], Close(B)], out _, prior, start,
            moves: count - previous));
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
