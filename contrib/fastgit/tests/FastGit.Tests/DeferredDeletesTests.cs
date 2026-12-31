using static System.Buffers.Binary.BinaryPrimitives;
using static FastGit.GapDetailCode;

namespace FastGit;

public sealed class DeferredDeletesTests
{
    private const int Size = 80;
    private const int MaxHistory = 16 * 1024 * 1024;
    private static readonly UInt128 Child = ((UInt128)1 << 96) + 7;
    private static readonly UInt128 Parent = Child + 1;
    private static readonly FileIdentity GitDir = new((1UL << 48) + 1, Parent);
    private static readonly FileIdentity CommonDir =
        GitDir with { Id = Parent + ((UInt128)1 << 64) };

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

    private static readonly Entry[] Direct = [.. History[..3], .. History[^2..]];

    private static readonly Entry[] Reopened =
    [
        History[0],
        new(Child, Parent, 0x80000100),
        new(Child, Parent, 4),
        new(Child, Parent, 6),
        new(Child, Parent, 7),
        new(Child, Parent, 0x80000007),
        .. History[^2..]
    ];

    private static readonly Entry[] NamedStream =
    [
        .. Reopened[..2],
        new(Child, Parent, 0x200000),
        new(Child, Parent, 0x200020),
        new(Child, Parent, 0x80200020),
        new(Child, Parent, 2),
        new(Child, Parent, 0x80000002),
        .. History[^2..]
    ];

    private static readonly Entry[] Copied =
    [
        .. History[..2],
        new(Child, Parent, 0x103),
        new(Child, Parent, 0x8103),
        new(Child, Parent, 0x80008103),
        .. History[^2..]
    ];

    private static readonly Entry[] SparseCopy =
    [
        History[0],
        new(Child, Parent, 0x8100, Attributes: 0x220),
        new(Child, Parent, 0x8102, Attributes: 0x220),
        new(Child, Parent, 0x8103, Attributes: 0x220),
        .. Copied[4..]
    ];

    private static readonly Entry[] ResetToNormal =
    [
        .. History[..2],
        new(Child, Parent, 0x902),
        new(Child, Parent, 0x80000902),
        new(Child, Parent, 0x8000, Attributes: 0x80),
        new(Child, Parent, 0x80008000, Attributes: 0x80),
        History[^2] with { Attributes = 0x80 },
        History[^1] with { Attributes = 0x80 }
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

    private static DeferredDeletes? RememberPage(byte[] page, long start,
        long end, DeferredDeletes? pending) =>
        new DeferredDeletes.Prefix().Remember(page, start, end, false, true, pending);

    private static DeferredDeletes Remember(params Entry[] birth) =>
        Assert.IsType<DeferredDeletes>(RememberPage(Page(0, birth),
            Usn(0), Usn(birth.Length), null));

    private static DeferredDeletes? RememberPrefix(params Entry[][] pages)
    {
        var prefix = new DeferredDeletes.Prefix();
        DeferredDeletes? pending = null;
        int offset = 0;
        bool linksChanged = false;
        try
        {
            for (int i = 0; i < pages.Length; i++)
            {
                var page = Page(offset, pages[i]);
                Assert.True(page.Length <= JournalFence.PageSize);
                long start = Usn(offset), end = Usn(offset += pages[i].Length);
                linksChanged |= pages[i].Any(e => (e.Reason & 0x10000) != 0);
                if (pending != null && !pending.Continue(page, start, end, null))
                    return null;
                pending = prefix.Remember(page, start, end, i + 1 < pages.Length,
                    linksChanged, pending);
                Array.Clear(page); // The next journal read reuses the buffer.
            }
            return pending;
        }
        finally { prefix.Dispose(); }
    }

    private sealed class Clock : TimeProvider
    {
        public long Now { get; set; }
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Now;
    }

    private static JournalFence.Watermark Mark(int next) => new((1UL << 48) + 5, Usn(0), Usn(next));

    private static IndexObservations Observed(int start = 0)
    {
        var observed = new IndexObservations(GitDir.Volume, Mark(start));
        observed.Remember(GitDir, new(GitDir.Volume, Child), Mark(start));
        return observed;
    }

    private static void Observe(IndexObservations observations, int usn, Entry record,
        bool valid = true) => observations.Observe(Usn(usn), record.Child, record.Parent,
            record.Reason, record.Source, (FileAttributes)record.Attributes, valid);

    [Fact]
    public void SingleNameRemainsProvedAcrossDrainsAfterBirthHasRolledOff()
    {
        const int far = 1 << 18;
        var observations = Observed();
        Observe(observations, 0, new(9, 8, 1));
        Assert.True(observations.Advance(Mark(0), Mark(far)));
        var held = Mark(far + 1) with { First = Usn(far) };
        Observe(observations, far, History[^2]);
        Assert.True(observations.Advance(Mark(far), held));
        var next = new FileIdentity(GitDir.Volume, Parent + 1);
        observations.Remember(GitDir, next, held);
        var end = held with { Next = Usn(far + 2) };
        foreach (var reader in new[] { observations.Copy(), observations })
        {
            var closes = new DeferredDeletes();
            Assert.True(closes.Add(Child, Usn(far + 1)));
            Assert.False(closes.RestoreIndexes(reader, end, out _));
            Observe(reader, far + 1, History[^1]);
            Assert.True(reader.Advance(held, end));
            Assert.True(closes.RestoreIndexes(reader, end, out long unlink));
            Assert.Equal(Usn(far), unlink);
            Assert.True(closes.Confirm(id => id == Parent));
            Assert.False(closes.DirectOnly);
            Assert.True(closes.IsSuccessor(next, GitDir.Volume));
            Assert.False(closes.IsSuccessor(next with { Id = Child }, GitDir.Volume));
            Assert.False(closes.IsSuccessor(next with { Volume = 0 }, GitDir.Volume));
            Assert.False(closes.IsSuccessor(GitDir, GitDir.Volume));
            closes.ForgetIndexes(reader);
            Assert.False(reader.Closed(Child, Usn(far + 1), end, out _, out _));
            long position = end.Next;
            Assert.False(closes.Replay(Page(far + 2, History[0]), ref position, Usn(far + 3)));
        }
    }

    [Fact]
    public void AHintAloneCannotCoverAnotherCloseOrBridgeAJournalGap()
    {
        var observed = Observed();
        var other = Child + ((UInt128)1 << 64);
        var closes = new DeferredDeletes();
        Assert.True(closes.Add(Child, Usn(2)));
        Assert.True(closes.Add(other, Usn(3)));
        var end = Mark(4);
        Assert.False(observed.Advance(Mark(1), end));
        Assert.False(observed.Advance(Mark(0), end with { Journal = 2 }));
        Assert.False(observed.Advance(Mark(0), end with { First = Usn(1) }));
        observed.Remember(CommonDir, new(1, other), Mark(0));
        observed.Remember(CommonDir, new(GitDir.Volume, other), Mark(0) with { Journal = 5 });
        var both = observed.Copy();
        both.Remember(CommonDir, new(GitDir.Volume, other), Mark(0));
        foreach (var reader in new[] { observed, both })
        {
            Observe(reader, 0, History[^2]);
            Observe(reader, 1, History[^2] with { Child = other, Parent = CommonDir.Id });
            Observe(reader, 2, History[^1]);
            Observe(reader, 3, History[^1] with { Child = other });
            Assert.True(reader.Advance(Mark(0), end));
            Assert.False(reader.Closed(Child, Usn(3), end, out _, out _));
            Assert.False(reader.Closed(Child, Usn(2), end with { Journal = 2 }, out _, out _));
        }
        Assert.False(closes.RestoreIndexes(observed, end, out _));
        Assert.False(closes.Confirm(_ => true));
        Assert.True(closes.RestoreIndexes(both, end, out _));
        HashSet<UInt128> expected = [Parent, CommonDir.Id];
        Assert.True(closes.Confirm(expected.Remove));
        Assert.Empty(expected);
        long position = end.Next;
        Assert.False(closes.Replay(Page(4, new Entry(7, 8, 0x1000, Attributes: 0x10)),
            ref position, Usn(5)));
    }

    [Fact]
    public void ObservedSingleNameStillRejectsOtherLinksWritesMovesAndReuse()
    {
        var link = History[^2];
        var terminal = History[^1];
        foreach (var conflict in new Entry[]
        {
            link, link with { Parent = 8 }, link with { Source = 1 },
            link with { Attributes = 0x420 }, link with { Reason = 1 },
            link with { Reason = 0x1000 }, History[0], terminal,
            new(9, Child, 1), new(Parent, 8, 0x80000200, Attributes: 0x10),
            new(9, 8, 0x2000, Attributes: 0x10), new(9, 8, 0x100000, Attributes: 0x10)
        })
        {
            for (int at = 0; at < 3; at++)
            {
                var observed = Observed();
                var events = new List<Entry> { link, terminal };
                events.Insert(at, conflict);
                for (int i = 0; i < events.Count; i++) Observe(observed, i, events[i]);
                Assert.True(observed.Advance(Mark(0), Mark(3)));
                Assert.False(observed.Closed(Child, Usn(at == 2 ? 1 : 2), Mark(3), out _, out _));
            }
        }
        var invalid = Observed();
        Observe(invalid, 0, link, valid: false);
        Observe(invalid, 1, terminal);
        Assert.True(invalid.Advance(Mark(0), Mark(2)));
        Assert.False(invalid.Closed(Child, Usn(1), Mark(2), out _, out _));
    }

    [Fact]
    public void ALinkRacingTheSingleNameInspectionCannotSupplyTheLoss()
    {
        var observed = new IndexObservations(GitDir.Volume, Mark(0));
        observed.Remember(GitDir, new(GitDir.Volume, Child), Mark(1));
        Observe(observed, 0, History[^2]);
        Observe(observed, 1, History[^1]);
        Assert.True(observed.Advance(Mark(0), Mark(2)));
        Assert.False(observed.Closed(Child, Usn(1), Mark(2), out _, out _));
    }

    [Fact]
    public void AnAncestorMoveNeedsAFreshSingleNameSampleEvenWithoutANewHint()
    {
        var original = Observed();
        var probe = original.Copy();
        Observe(probe, 0, new(9, 8, 0x1000, Attributes: 0x10));
        Assert.True(probe.Advance(Mark(0), Mark(1)));
        Assert.True(probe.Refresh);
        Assert.False(original.Refresh);
        var refreshed = probe.Copy();
        refreshed.Refreshed();
        refreshed.Remember(GitDir, new(GitDir.Volume, Child), Mark(1));
        foreach (var reader in new[] { probe, refreshed })
        {
            Observe(reader, 1, History[^2]);
            Observe(reader, 2, History[^1]);
            Assert.True(reader.Advance(Mark(1), Mark(3)));
            Assert.Equal(reader == refreshed, reader.Closed(Child, Usn(2), Mark(3), out _, out _));
        }
    }

    [Fact]
    public void ExtraHistoryUsesMeasuredThroughputAndOneForegroundDeadline()
    {
        var clock = new Clock();
        var budget = new JournalFence.ReadBudget(clock, largeRead: true);
        var probe = new JournalFence.ReadBudget(clock);
        Assert.Equal(MaxHistory, budget.BeginHistory());
        probe.BeginHistory();
        Assert.Equal(0, budget.EstimateDeleteHistory(MaxHistory, default, long.MaxValue, 0));
        clock.Now = 10;
        const int retained = 2 * MaxHistory;
        Assert.Equal(retained, budget.EstimateDeleteHistory(MaxHistory, default, retained, Size));
        Assert.Equal(0, probe.EstimateDeleteHistory(MaxHistory, default, retained, Size));
        Assert.Equal(0, budget.EstimateDeleteHistory(MaxHistory, default, MaxHistory, Size));
        clock.Now = budget.LimitMs;
        Assert.Equal(0, budget.EstimateDeleteHistory(MaxHistory, default, retained, Size));
    }

    [Theory]
    [InlineData(0, 40, 8)]
    [InlineData(29 * 128 - 1, 40, 8)]
    [InlineData(29 * 128, 69, 33)]
    [InlineData(521952, 104, 60)]
    public void FinalReplayPricesTheRetainedPrefixAndTailWithinTheCleanSet(
        int clean, int deadline, int halfMiB)
    {
        const int mib = 1024 * 1024;
        var clock = new Clock();
        var budget = new JournalFence.ReadBudget(clock, largeRead: true, cleanEntries: clean);
        Assert.Equal(MaxHistory, budget.BeginHistory());
        // 4 ms for the active drain, then 12 MiB in 24 ms. At 68 ms
        // the remaining 18 MiB would just repeat the previous 16 MiB
        // prefix and the 2 MiB tail, so keep the original deadline.
        clock.Now = 28;
        var began = TimeSpan.FromMilliseconds(4);
        int distance = budget.EstimateDeleteHistory(12 * mib, began, 30 * mib, 2 * mib);
        Assert.Equal(halfMiB * (mib / 2), distance);
        Assert.Equal(deadline, budget.LimitMs);
        clock.Now = deadline;
        Assert.True(budget.Expired);
        Assert.Equal(0, budget.EstimateDeleteHistory(12 * mib, began, 30 * mib, 2 * mib));
    }

    [Fact]
    public void ADelayedCloseCannotRenewARaceOrOutrunTheForegroundCeiling()
    {
        var clock = new Clock();
        var race = new JournalFence.ReadBudget(clock, largeRead: true, cleanEntries: int.MaxValue);
        var busy = race;
        race.Extend();
        race.BeginHistory();
        busy.BeginHistory();
        clock.Now = 10;
        Assert.Equal(0, race.EstimateDeleteHistory(MaxHistory, default, long.MaxValue, 0));
        Assert.Equal(12, race.LimitMs);
        Assert.Equal(99 * MaxHistory, busy.EstimateDeleteHistory(MaxHistory, default, long.MaxValue, 0));
        Assert.Equal(1000, busy.LimitMs);
        clock.Now = 1000;
        Assert.True(busy.Expired);
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("no-create")]
    [InlineData("moved")]
    [InlineData("suffix")]
    public void ALongerReplayStillChecksEveryClosingIdAndItsParent(string variant)
    {
        const int far = 300000; // 24 MB between creation and the first of three final closes.
        var end = Mark(far + 3);
        var deletes = new DeferredDeletes();
        Entry[] prefix = [], closes = [];
        for (uint i = 0; i < 3; i++)
        {
            UInt128 offset = (UInt128)i << 64;
            Assert.True(deletes.Add(Child + offset, Usn(far + (int)i)));
            int from = i == 1 && variant == "no-create" ? 1 : 0;
            prefix = [.. prefix, .. Direct[from..^1].Select(
                row => row with { Child = Child + offset, Parent = Parent + offset })];
            closes = [.. closes, Direct[^1] with { Child = Child + offset }];
        }
        UInt128 second = (UInt128)1 << 64;
        if (variant == "moved")
            prefix = [.. prefix, new(Parent + second, 9, 0x1000, Attributes: 0x10)];
        long start = Usn(far);
        long at = deletes.ReplayStart(start, end, MaxHistory);
        Assert.False(deletes.Replay(Page(far, closes), ref at, end.Next, collectRemoved: true));
        Assert.True(deletes.MissingStart);
        deletes.Rewind();
        var clock = new Clock();
        var budget = new JournalFence.ReadBudget(clock, largeRead: true, cleanEntries: 521952);
        budget.BeginHistory();
        clock.Now = 27;
        int window = budget.EstimateDeleteHistory(13851440, default, start - end.First, end.Next - start);
        at = deletes.ReplayStart(start, end, window);
        Assert.Equal(end.First, at);
        Assert.True(DeferredDeletes.WithinHistory(at, start, end.Next, window));
        bool verified = deletes.Replay(Page(0, prefix), ref at, end.Next, collectRemoved: true) &&
            deletes.Replay(Page(far, closes), ref at, end.Next, collectRemoved: true) &&
            deletes.Confirm(_ => true) &&
            (variant != "suffix" || deletes.Replay(Page(far + 3, new Entry(Child + second, Parent, 1)),
                ref at, end.Next + Size));
        Assert.Equal(variant == "complete", verified);
        Assert.Equal(variant == "no-create", deletes.MissingStart);
        Assert.Equal(variant == "moved" ? DeleteHistoryParentChanged : (GapDetailCode?)null,
            deletes.RejectDetail);
    }

    [Fact]
    public void BudgetedHintReadsCanResumeAtTheFirstUnsampledDirectory()
    {
        if (!OperatingSystem.IsWindows()) return;
        ulong journal = BitConverter.ToUInt64(Guid.NewGuid().ToByteArray());
        using var receiver = Assert.IsType<IndexHints>(IndexHints.Open(GitDir.Volume, journal));
        using var first = Assert.IsType<IndexHints>(IndexHints.Open(GitDir.Volume, journal));
        using var second = Assert.IsType<IndexHints>(IndexHints.Open(GitDir.Volume, journal));
        first.Publish(Parent, Child);
        second.Publish(CommonDir.Id, Child + 2);
        receiver.Sample(false, (parent, _) => parent != Parent);
        Assert.True(receiver.Changed);
        List<UInt128> retried = [];
        receiver.Sample(false, (parent, _) =>
        {
            retried.Add(parent);
            return true;
        });
        Assert.Equal(Parent, Assert.Single(retried));
        Assert.False(receiver.Changed);
    }

    [Fact]
    public void PeerHintsAreJournalSpecificAndOnlyAdvertiseLivePublishers()
    {
        if (!OperatingSystem.IsWindows()) return;
        ulong journal = BitConverter.ToUInt64(Guid.NewGuid().ToByteArray());
        using var receiver = Assert.IsType<IndexHints>(IndexHints.Open(GitDir.Volume, journal));
        using var other = Assert.IsType<IndexHints>(IndexHints.Open(GitDir.Volume, ~journal));
        List<(UInt128, UInt128)> hints = [];
        bool Visit(UInt128 parent, UInt128 child)
        {
            hints.Add((parent, child));
            return true;
        }
        using (var sender = Assert.IsType<IndexHints>(IndexHints.Open(GitDir.Volume, journal)))
        {
            sender.Publish(Parent, Child);
            Assert.True(receiver.Changed);
            Assert.False(other.Changed);
            receiver.Sample(false, Visit);
            Assert.Equal((Parent, Child), Assert.Single(hints));
            Assert.False(receiver.Changed);
            hints.Clear();
            sender.Publish(Parent, Child + 2);
            receiver.Sample(true, Visit);
            Assert.Equal((Parent, Child + 2), Assert.Single(hints));
        }
        hints.Clear();
        receiver.Sample(true, Visit);
        Assert.Empty(hints);
    }

    private static InitialUnlinks? Capture(Entry[] records,
        Func<UInt128, UInt128, long, bool>? confirm = null, FileIdentity? common = null,
        Func<JournalFence.Watermark?>? query = null, Clock? clock = null) =>
        InitialUnlinks.Capture(GitDir, common, Mark(records.Length), new(clock ?? new Clock()),
            (_, _) => Page(0, records), confirm ?? ((_, _, _) => true),
            query ?? (() => Mark(records.Length)));

    [Fact]
    public void InitialProofBindsBothIdsTheVolumeAndTheJournalInterval()
    {
        var initial = Assert.IsType<InitialUnlinks>(Capture([History[^2]],
            (child, parent, usn) => (child, parent, usn) == (Child, Parent, Usn(0)),
            query: () => Mark(3)));
        long unlink = Usn(0), terminal = Usn(3);
        var end = Mark(4);
        Assert.True(initial.Matches(GitDir, Child, unlink, terminal, end));
        Assert.False(initial.Matches(CommonDir, Child, unlink, terminal, end));
        Assert.False(initial.Matches(GitDir with { Volume = 1 }, Child, unlink, terminal, end));
        Assert.False(initial.Matches(GitDir, 7, unlink, terminal, end));
        Assert.False(initial.Matches(GitDir, Child, Usn(1), terminal, end));
        Assert.False(initial.Matches(GitDir, Child, unlink, Usn(2), end));
        Assert.False(initial.Matches(GitDir, Child, unlink, end.Next, end));
        Assert.False(initial.Matches(GitDir, Child, unlink, terminal, end with { Journal = 5 }));
        Assert.False(initial.Matches(GitDir, Child, unlink, terminal, end with { First = Usn(1) }));
    }

    [Fact]
    public void ActiveIndexNeedsASingleKnownNameBetweenPlacementAndUnlink()
    {
        var index = new FileIdentity(GitDir.Volume, Child);
        var replacement = index with { Id = Child + 2 };
        var observed = new IndexUnlinks(GitDir);
        var end = Mark(8);
        var closed = new DeferredDeletes();
        Assert.True(closed.Add(Child, Usn(7)));
        long position = Usn(0);
        Assert.True(closed.Replay(Page(0, History), ref position, end.Next));
        Assert.False(closed.KnownMetadata(GitDir, null, end, observed, replacement));
        observed.Remember(index with { Volume = 1 }, Mark(6), Mark(6));
        Assert.False(closed.KnownMetadata(GitDir, null, end, observed, replacement));
        // A check before the final rename cannot prove which name was lost.
        observed.Remember(index, Mark(5), Mark(5));
        Assert.False(closed.KnownMetadata(GitDir, null, end, observed, replacement));
        observed.Remember(index, Mark(7), Mark(7));
        Assert.False(closed.KnownMetadata(GitDir, null, end, observed, replacement));
        observed.Remember(index, Mark(6), Mark(6));
        Assert.True(closed.KnownMetadata(GitDir, null, end, observed, replacement));
        Assert.False(closed.KnownMetadata(GitDir, null, end, observed, index));
        Assert.False(closed.KnownMetadata(GitDir, null, end, observed, replacement with { Volume = 1 }));
        Assert.False(closed.KnownMetadata(GitDir, null, end with { Journal = 2 }, observed, replacement));
        Assert.False(closed.KnownMetadata(GitDir, null, end with { First = Usn(6) }, observed, replacement));
        var other = new IndexUnlinks(CommonDir);
        other.Remember(index, Mark(6), Mark(6));
        Assert.False(closed.KnownMetadata(CommonDir, null, end, other, replacement));

        var pending = Assert.IsType<DeferredDeletes>(Remember(History[..^1]).CopyExcept());
        closed.Rewind();
        Assert.False(closed.KnownMetadata(GitDir, null, end, observed, replacement));
        Assert.True(pending.Continue(Page(7, History[^1]), Usn(7), end.Next, closed));
        Assert.True(closed.Restore(pending, Usn(7), end, MaxHistory));
        Assert.True(closed.KnownMetadata(GitDir, null, end, observed, replacement));
        for (int i = 1; i < 17; i++)
        {
            observed.Remember(index with { Id = Child + 2 + (uint)i },
                Mark(i + 7), Mark(i + 7));
            Assert.True(closed.KnownMetadata(GitDir, null, Mark(i + 8),
                observed, replacement));
        }
    }

    [Fact]
    public void CommonIndexMustBeObservedAfterPlacementAndBeforeTheLoss()
    {
        var old = new FileIdentity(CommonDir.Volume, Child);
        var next = old with { Id = Child + ((UInt128)1 << 64) };
        var former = Child + 3;
        var first = History.Select(r => r with { Parent = r.Parent == 0 ? 0 : CommonDir.Id }).ToArray();
        var second = first.Select(r => r with { Child = next.Id }).ToArray();
        // One drain contains both replacements. The previous generation
        // lost its last name synchronously while the first lock was open.
        Entry[] records = [.. first[..3], new(former, CommonDir.Id, 0x80000200),
            .. first[3..6], .. second[..3], first[6], .. second[3..6], first[7]];
        var close = new DeferredDeletes();
        Assert.True(close.Add(Child, Usn(14)));
        long position = Usn(0);
        Assert.True(close.Replay(Page(0, records[..9]), ref position, Usn(15), collectRemoved: true));
        Assert.True(close.Replay(Page(9, records[9..]), ref position, Usn(15), collectRemoved: true));
        Assert.Equal(new DeferredDeletes.Replacement(Child, Usn(0), Usn(6), Usn(10), Usn(14)),
            close.IndexReplacement(CommonDir.Id));
        Assert.Null(close.IndexReplacement(GitDir.Id));

        bool Proves(JournalFence.Watermark before, JournalFence.Watermark after)
        {
            var sample = new IndexUnlinks(CommonDir);
            sample.Remember(old, before, after);
            return close.KnownMetadata(CommonDir, null, Mark(15), sample, next);
        }
        Assert.True(Proves(Mark(7), Mark(10)));
        Assert.False(Proves(Mark(6), Mark(7)));
        Assert.False(Proves(Mark(7), Mark(11)));
        Assert.False(Proves(Mark(9), Mark(8)));
        Assert.False(Proves(Mark(7), Mark(9) with { Journal = 1 }));
        Assert.False(Proves(Mark(7), Mark(9) with { First = Usn(8) }));
        close.Rewind();
        Assert.Null(close.IndexReplacement(CommonDir.Id));
    }

    [Fact]
    public void NamedFallbackRequiresAnActualSingleSameParentRename()
    {
        foreach (var records in new[] { Direct, Reopened, Copied })
        {
            var close = new DeferredDeletes();
            Assert.True(close.Add(Child, Usn(records.Length - 1)));
            long position = Usn(0);
            Assert.True(close.Replay(Page(0, records), ref position, Usn(records.Length)));
            Assert.Null(close.IndexReplacement(Parent));
        }

        var moved = new DeferredDeletes();
        Assert.True(moved.Add(Child, Usn(7)));
        long from = Usn(0);
        Assert.True(moved.Replay(Page(0, [.. History, new(98, 99, 0x1000, Attributes: 0x10)]),
            ref from, Usn(9), collectRemoved: true));
        Assert.True(moved.CheckMoves);
        Assert.Null(moved.IndexReplacement(Parent));
    }

    [Fact]
    public void OneKnownIndexCannotExplainAnotherMetadataClose()
    {
        var observed = new IndexUnlinks(GitDir);
        var replacement = new FileIdentity(GitDir.Volume, Child + 10);
        var close = new DeferredDeletes();
        var other = Child + 2;
        Assert.True(close.Add(Child, Usn(7)));
        Assert.True(close.Add(other, Usn(15)));
        var end = Mark(16);
        long position = Usn(0);
        Assert.True(close.Replay(Page(0, [.. History, .. History.Select(item =>
            item with { Child = other })]), ref position, end.Next));
        Assert.Null(close.IndexReplacement(Parent));
        observed.Remember(new(GitDir.Volume, Child), Mark(6), Mark(6));
        Assert.False(close.KnownMetadata(GitDir, null, end, observed, replacement));
        observed.Remember(new(GitDir.Volume, other), Mark(14), Mark(14));
        Assert.True(close.KnownMetadata(GitDir, null, end, observed, replacement));
    }

    [Fact]
    public void OnlyTheLastEventInAnExactMetadataDirectoryCanSeedProof()
    {
        var link = History[^2];
        foreach (var later in new[]
        {
            History[^1], History[0], link with { Parent = 0 }, link with { Parent = 8 },
            link with { Source = 1 }, link with { Attributes = 0x420 },
            link with { Reason = 0x80010001 }
        })
            Assert.Null(Capture([link, later]));
        Assert.Null(Capture([link with { Child = 0 }]));
        Assert.Null(Capture([link with { Child = Parent }]));
        Assert.Null(Capture([link], (_, _, _) => false));

        var foreign = link with { Child = 9, Parent = CommonDir.Id };
        var initial = Capture([link, link, foreign], (child, parent, usn) =>
        {
            Assert.Equal((Child, Parent, Usn(1)), (child, parent, usn));
            return true;
        }, CommonDir with { Volume = 1 });
        Assert.NotNull(initial);
        Assert.False(initial.Matches(GitDir, Child, Usn(0), Usn(3), Mark(4)));
        Assert.True(initial.Matches(GitDir, Child, Usn(1), Usn(3), Mark(4)));
    }

    [Theory]
    [InlineData(16)]
    [InlineData(17)]
    public void InitialProofRetainsEveryUnlinkStillAwaitingClose(int count)
    {
        var links = Enumerable.Range(0, count)
            .Select(i => History[^2] with
                { Child = Child + ((UInt128)(uint)i << 64) }).ToArray();
        var initial = Assert.IsType<InitialUnlinks>(Capture(links));
        var remaining = Assert.IsType<InitialUnlinks>(
            Capture([.. links, History[^1]]));
        for (int i = 0; i < count; i++)
        {
            Assert.True(initial.Matches(GitDir, links[i].Child, Usn(i),
                Usn(count), Mark(count + 1)));
            Assert.Equal(i != 0, remaining.Matches(GitDir, links[i].Child,
                Usn(i), Usn(count + 1), Mark(count + 2)));
        }
    }

    [Fact]
    public void InitialProofRequiresACompleteBoundedReadAndAFreshWatermark()
    {
        foreach (var mark in new JournalFence.Watermark?[]
        {
            null, Mark(0), Mark(1) with { Journal = 5 }, Mark(1) with { First = Usn(1) }
        })
            Assert.Null(Capture([History[^2]], query: () => mark));

        var clock = new Clock();
        Assert.Null(Capture([History[^2]], (_, _, _) => { clock.Now += 100; return true; },
            clock: clock));
        Assert.Null(Capture([History[^2]], query: () => { clock.Now += 100; return Mark(1); },
            clock: clock));
        var truncated = Page(0, History[^2], History[^1])[..^1];
        Assert.Null(InitialUnlinks.Capture(GitDir, null, Mark(2), new(new Clock()),
            (_, _) => truncated, (_, _, _) => true, () => Mark(2)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InitialLookbackRequiresEveryPageEvenBeyondFourReads(bool complete)
    {
        var start = Mark(0) with { First = Usn(-1), Next = Usn(1) + 128 * 1024 };
        int reads = 0;
        var initial = InitialUnlinks.Capture(GitDir, null, start, new(new Clock()), (position, links) =>
        {
            if (links) return default;
            Assert.Equal(Usn(reads), position);
            var page = Page(reads, reads == 0 ? History[^2] : new Entry(7, 8, 1));
            if (++reads == 5)
            {
                if (!complete) return default;
                WriteInt64LittleEndian(page, start.Next);
            }
            return page;
        }, (_, _, _) => true, () => start);
        Assert.Equal(5, reads);
        Assert.Equal(complete, initial != null);
    }

    [Fact]
    public void TheAlignedStartupLimitCanContainTheOnlyMetadataLink()
    {
        var start = Mark(0) with { First = Usn(-1), Next = Usn(1) + MaxHistory / 2 };
        long recent = Usn(0) + MaxHistory / 2 - 2 * JournalFence.PageSize;
        var tail = Page(0, new Entry(7, 8, 1));
        WriteInt64LittleEndian(tail, start.Next);
        WriteInt64LittleEndian(tail.AsSpan(8 + 40), recent);
        var link = Page(0, History[^2]);
        WriteInt64LittleEndian(link, recent);
        List<(long, bool)> reads = [];
        var initial = Assert.IsType<InitialUnlinks>(InitialUnlinks.Capture(
            GitDir, null, start, new(new Clock()), (position, links) =>
            {
                reads.Add((position, links));
                return position == recent ? tail : link;
            }, (id, parent, usn) => (id, parent, usn) == (Child, Parent, Usn(0)), () => start));
        Assert.Equal([(recent, false), (Usn(0), true), (Usn(0), false), (recent, false)], reads);
        Assert.True(initial.Matches(GitDir, Child, Usn(0), start.Next,
            start with { Next = start.Next + Size }));
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("stalled filter")]
    [InlineData("partial filter")]
    [InlineData("foreign parent")]
    [InlineData("missing link")]
    [InlineData("empty raw page")]
    [InlineData("later write")]
    [InlineData("unconfirmed")]
    [InlineData("timeout")]
    [InlineData("truncated journal")]
    [InlineData("regressed watermark")]
    public void OlderLinkHintsNeedAFullReplayWithoutLosingRecentProof(string scenario)
    {
        // 544640 bytes between the unaligned LINK and startup. The last
        // 128 KiB start at record 5120 after rounding down to 4 KiB.
        const int count = 6809, recent = 5120;
        var start = Mark(count);
        var clock = new Clock();
        var link = History[^2];
        var records = Enumerable.Repeat(new Entry(7, 8, 1), count).ToArray();
        if (scenario != "missing link") records[1] = link;
        records[recent] = link with { Child = Child + 2, Parent = CommonDir.Id };
        if (scenario == "later write") records[^1] = new(Child, Parent, 1);
        int filtered = 0, older = 0, queries = 0;

        ReadOnlyMemory<byte> Read(long position, bool links)
        {
            if (links)
            {
                Assert.Equal(1, queries);
                Assert.Equal(Usn(filtered), position);
                if (++filtered == 1)
                    return Page(scenario == "stalled filter" ? 0 : 1);
                if (scenario == "partial filter") return filtered == 2 ? Page(1, link) : default;
                var hints = Page(1, scenario == "foreign parent" ? link with { Parent = 8 } : link);
                WriteInt64LittleEndian(hints, Usn(recent));
                return hints;
            }
            int first = checked((int)((position - Usn(0)) / Size));
            Assert.Equal(Usn(first), position);
            if (first < recent)
            {
                if (++older == 1) Assert.Equal(1, first);
                if (scenario == "timeout") clock.Now = 12;
                if (scenario == "empty raw page" && older == 2) return Page(count);
            }
            const int perPage = (JournalFence.PageSize - 8) / Size;
            return Page(first, records[first..Math.Min(first + perPage, count)]);
        }

        var initial = Assert.IsType<InitialUnlinks>(InitialUnlinks.Capture(
            GitDir, CommonDir, start, new(clock), Read,
            (id, _, _) => id != Child || scenario != "unconfirmed", () =>
            {
                if (++queries == 1)
                {
                    clock.Now = 11;
                    if (scenario == "regressed watermark") return Mark(count + 1);
                }
                return queries == 2 && scenario == "truncated journal"
                    ? start with { First = Usn(2) } : start;
            }));
        long terminal = Usn(count + 1);
        var end = Mark(count + 2);
        Assert.True(initial.Matches(CommonDir, Child + 2, Usn(recent), terminal, end));
        Assert.Equal(scenario == "complete",
            initial.Matches(GitDir, Child, Usn(1), terminal, end));
        if (scenario is "stalled filter" or "partial filter" or "foreign parent")
            Assert.Equal(0, older);
        else Assert.True(older > 0);
        if (scenario == "complete") Assert.True(older > 4);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EveryCloseInTheSameMetadataDirectoryNeedsItsOwnProof(bool sameParent)
    {
        UInt128 other = Child + ((UInt128)1 << 64);
        var second = Reopened[..^1].Select(e => e with
            { Child = other, Parent = sameParent ? Parent : CommonDir.Id }).ToArray();
        Entry[] births = [.. History[..^1], .. second];
        Entry[] terminals = [History[^1], History[^1] with { Child = other }];
        var all = Assert.IsType<InitialUnlinks>(Capture(births, common: CommonDir));
        var first = Assert.IsType<InitialUnlinks>(Capture(births,
            (id, _, _) => id == Child, CommonDir));
        var initial = Assert.IsType<InitialUnlinks>(Capture(History[..^1]));
        var indexes = new IndexUnlinks(GitDir);
        indexes.Remember(new(GitDir.Volume, other), Mark(13), Mark(13));
        var replacement = new FileIdentity(GitDir.Volume, Child + 10);
        var end = Mark(16);
        var close = new DeferredDeletes();
        Assert.True(close.Add(Child, Usn(14)));
        Assert.True(close.Add(other, Usn(15)));
        var pending = Assert.IsType<DeferredDeletes>(Remember(births).CopyExcept());
        Assert.True(pending.Continue(Page(14, terminals), Usn(14), end.Next, close));
        Assert.True(close.Restore(pending, Usn(14), end, MaxHistory));
        CheckParents();

        close.Rewind();
        Assert.False(close.KnownMetadata(GitDir, all, end));
        long position = Usn(0);
        Assert.True(close.Replay(Page(0, births), ref position, end.Next));
        Assert.False(close.KnownMetadata(GitDir, all, end));
        Assert.True(close.Replay(Page(14, terminals), ref position, end.Next));
        CheckParents();

        // The terminal USNs stay fixed, but the unlink USNs have swapped.
        close.Rewind();
        position = Usn(0);
        var swapped = Page(0, [.. second, .. History[..^1], .. terminals]);
        Assert.True(close.Replay(swapped, ref position, end.Next));
        Assert.False(close.KnownMetadata(GitDir, all, end));

        void CheckParents()
        {
            Assert.True(close.KnownMetadata(GitDir, all, end));
            Assert.Equal(!sameParent, close.KnownMetadata(CommonDir, all, end));
            Assert.Equal(!sameParent, close.KnownMetadata(GitDir, first, end));
            Assert.False(close.KnownMetadata(CommonDir, first, end));
            Assert.True(close.KnownMetadata(GitDir, initial, end, indexes, replacement));
            Assert.False(close.KnownMetadata(GitDir, null, end, indexes, replacement));
            Assert.Equal(!sameParent, close.KnownMetadata(GitDir, initial, end, indexes, null));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RememberedUnlinkCanOutliveTheLargestReadWindow(bool renamed)
    {
        var birth = (renamed ? History : Direct)[..^1];
        CheckLateClose(Remember(birth), birth.Length, direct: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FileCopyCanCloseLongAfterItsWriteSpansPages(bool sparse)
    {
        var records = sparse ? SparseCopy : Copied;
        Assert.True(Accepts(records));
        Assert.Null(RememberPrefix(records[..^1], [records[^2]]));
        var pending = Assert.IsType<DeferredDeletes>(RememberPrefix(
            records[..2], records[2..4], records[4..^2], records[^2..^1]));
        CheckLateClose(pending, records.Length - 1, direct: false);
    }

    private static void CheckLateClose(DeferredDeletes pending, int start, bool direct)
    {
        Assert.False(pending.DirectOnly);
        const int far = 1 << 18; // 20 MiB of logical journal progress.
        var observed = new IndexUnlinks(GitDir);
        var current = new FileIdentity(GitDir.Volume, Child + 2);
        observed.Remember(new(GitDir.Volume, Child), Mark(start - 1), Mark(start - 1));
        var filler = Page(start, new Entry(7, 8, 1));
        WriteInt64LittleEndian(filler, Usn(far));
        Assert.True(pending.Continue(filler, Usn(start), Usn(far), null));
        observed.Remember(current, Mark(far), Mark(far));

        // A scan probe must not consume the real reader's evidence.
        var probe = Assert.IsType<DeferredDeletes>(pending.CopyExcept());
        foreach (var reader in new[] { probe, pending })
        {
            var close = new DeferredDeletes();
            Assert.True(close.Add(Child, Usn(far)));
            var end = Mark(far + 1);
            Assert.False(close.Restore(reader, Usn(far), end, MaxHistory));
            Assert.True(reader.Continue(Page(far, History[^1]), Usn(far), end.Next, close));
            Assert.False(close.Restore(reader, Usn(far), end with { First = Usn(1) }, MaxHistory));
            Assert.False(close.Restore(reader, Usn(far), end with { Next = end.Next + 1 }, MaxHistory));
            Assert.True(close.Restore(reader, Usn(far), end, MaxHistory));
            Assert.Equal(direct, close.DirectOnly);
            Assert.True(close.KnownMetadata(GitDir, null, end, observed, current));
            Assert.False(close.Confirm(_ => false));
            Assert.True(close.Confirm(id => id == Parent));
            Assert.Null(reader.CopyExcept(close));

            // A move during parent resolution still invalidates the result.
            long position = end.Next;
            Assert.False(close.Replay(Page(far + 1, new Entry(7, 8, 0x1000,
                Attributes: (uint)FileAttributes.Directory)), ref position, Usn(far + 2)));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OlderGroupsCannotHideAnEarlierUseOfANewId(bool asParent)
    {
        UInt128 older = Child + ((UInt128)1 << 64);
        Entry conflict = asParent ? new(7, Child, 1) : new(Child, Parent, 1);
        Entry[] first = [.. History[..^1].Select(e => e with { Child = older }), conflict];
        var pending = Remember(first);
        var birth = Page(8, History[..^1]);
        Assert.True(pending.Continue(birth, Usn(8), Usn(15), null));
        pending = Assert.IsType<DeferredDeletes>(
            RememberPage(birth, Usn(8), Usn(15), pending));
        Assert.Equal(2, pending.Count);

        var close = new DeferredDeletes();
        Assert.True(close.Add(older, Usn(15)));
        Assert.True(close.Add(Child, Usn(16)));
        var terminals = Page(15, History[^1] with { Child = older }, History[^1]);
        Assert.True(pending.Continue(terminals, Usn(15), Usn(17), close));
        Assert.False(close.Restore(pending, Usn(15), new(1, Usn(0), Usn(17)), MaxHistory));

        // The original replay sees the conflict before the second birth.
        close.Rewind();
        long position = Usn(0);
        Assert.False(close.Replay(Page(0, first), ref position, Usn(17)));
    }

    [Fact]
    public void OneUncachedCloseRequiresAReplayForTheWholeGroup()
    {
        UInt128 other = Child + 10, directory = Parent + 10;
        var pending = Remember(History[..^1]);
        var birth = History[..^1].Select(e =>
            e with { Child = other, Parent = directory }).ToArray();
        Assert.True(pending.Continue(Page(7, birth), Usn(7), Usn(14), null));

        var close = new DeferredDeletes();
        Assert.True(close.Add(Child, Usn(14)));
        Assert.True(close.Add(other, Usn(15)));
        Entry[] terminals = [History[^1], History[^1] with { Child = other }];
        Assert.True(pending.Continue(Page(14, terminals), Usn(14), Usn(16), close));
        Assert.False(close.Restore(pending, Usn(7), new(1, Usn(0), Usn(16)), MaxHistory));
        Assert.False(close.Confirm(_ => true));

        close.Rewind();
        long position = Usn(0);
        var page = Page(0, [.. History[..^1], .. birth, .. terminals]);
        Assert.True(close.Replay(page, ref position, Usn(16)));
        HashSet<UInt128> expected = [Parent, directory];
        Assert.True(close.Confirm(expected.Remove));
        Assert.Empty(expected);
    }

    [Theory]
    [InlineData(8, 4095, false)]
    [InlineData(8, 4096, true)]
    [InlineData(16, 4095, false)]
    [InlineData(16, 4096, true)]
    public void CoverageIncludesPageAlignmentAndTheWholeDrain(int mib, int tail, bool expected)
    {
        int window = mib * 1024 * 1024;
        var pending = Assert.IsType<DeferredDeletes>(RememberPage(
            Page(1, History[..^1]), Usn(1), Usn(8), null));
        long terminal = Usn(0) + window + tail;
        var page = Page(8, History[^1]);
        WriteInt64LittleEndian(page.AsSpan(8 + 40), terminal);
        WriteInt64LittleEndian(page, terminal + Size);
        var close = new DeferredDeletes();
        Assert.True(close.Add(Child, terminal));
        var end = new JournalFence.Watermark(1, Usn(0), terminal + Size);
        Assert.True(pending.Continue(page, Usn(8), end.Next, close));
        Assert.False(close.Restore(pending, Usn(0), end, window));
        Assert.Equal(expected, close.Restore(pending, Usn(8), end, window));
    }

    [Fact]
    public void ADirectoryUnlinkIsNotASecondPendingFile()
    {
        var directory = new Entry(9, 8, 0x80010000,
            Attributes: (uint)FileAttributes.Directory);
        var pending = Remember([.. History[..^1], directory]);
        Assert.Equal(1, pending.Count);
        // The same directory event still vetoes proof if it is our parent.
        var page = Page(0, [.. History[..^1], directory with { Child = Parent }]);
        Assert.Null(RememberPage(page, Usn(0), Usn(8), null));
    }

    [Fact]
    public void IncompleteOrConflictingFirstPageDoesNotSeedLaterDeletes()
    {
        foreach (var birth in new Entry[][]
        {
            History[1..^1], History[..^2], History,
            [new(7, Child, 1), .. History[..^1]],
            [History[0], .. History[..^1]],
            [.. History[..^2], History[^2] with { Parent = 8 }],
            [.. History[..^2], History[^2] with { Source = 1 }],
            [.. History[..^2], History[^2] with { Attributes = 0x420 }]
        })
            Assert.Null(RememberPage(Page(0, birth),
                Usn(0), Usn(birth.Length), null));
    }

    [Fact]
    public void UnlinksOnEitherSideOfAFullPageCoverTheSameLookback()
    {
        const int count = 128, split = (JournalFence.PageSize - 8) / Size;
        static UInt128 Id(int i) => Child + ((UInt128)(uint)i << 64);
        var births = History[..^1].SelectMany(e => Enumerable.Range(0, count)
            .Select(i => e with { Child = Id(i) })).ToArray();
        Assert.Equal(0x80010000u, births[split - 1].Reason);
        Assert.Equal(0x80010000u, births[split].Reason);
        var pending = Assert.IsType<DeferredDeletes>(RememberPrefix(
            births[..split], births[split..]));
        Assert.Equal(count, pending.Count);
        var terminals = Enumerable.Range(0, count)
            .Select(i => History[^1] with { Child = Id(i) }).ToArray();
        var close = new DeferredDeletes();
        for (int i = 0; i < count; i++)
            Assert.True(close.Add(Id(i), Usn(births.Length + i)));
        long start = Usn(births.Length), end = Usn(births.Length + count);
        Assert.True(pending.Continue(Page(births.Length, terminals), start, end, close));
        Assert.False(close.Restore(pending, start, new(1, Usn(1), end), MaxHistory));
        Assert.True(close.Restore(pending, start, new(1, Usn(0), end), MaxHistory));
        Assert.True(close.Confirm(id => id == Parent));
    }

    [Fact]
    public void ALinkOnPageFourNeedsEveryEarlierPageAndEveryLaterEvent()
    {
        Entry[] noise = [new(7, 8, 1)];
        Entry[] create = History[..3], unlink = History[3..^1];
        Entry[] move = [new(7, 8, 0x1000, Attributes: 0x10)];
        var pending = Assert.IsType<DeferredDeletes>(RememberPrefix(
            noise, create, noise, unlink, noise));
        Assert.Equal(Usn(0), pending.First);
        Assert.Null(RememberPrefix([new(7, Child, 1)], create, noise, unlink));
        Assert.Null(RememberPrefix([new(Child, Parent, 1)], create, noise, unlink));
        Assert.Null(RememberPrefix(noise, create, move, unlink));
        Assert.Null(RememberPrefix(noise, create, noise, unlink, move));
        Assert.Null(RememberPrefix(noise, create, noise, unlink, create));
        Assert.Null(RememberPrefix(noise, create, noise, unlink, [History[^2]]));
        Assert.Null(RememberPrefix(noise, noise, noise, noise, History[..^1]));
    }

    [Fact]
    public void AGapOrAnInvalidPageCannotStartANewPrefix()
    {
        foreach (var fault in new[] { "gap", "minor", "order", "range", "size" })
        {
            var prefix = new DeferredDeletes.Prefix();
            try
            {
                int count = fault == "size" ? JournalFence.PageSize / Size + 1 : 2;
                var page = Page(0, Enumerable.Repeat(new Entry(7, 8, 1), count).ToArray());
                var second = page.AsSpan(8 + Size);
                if (fault == "minor") WriteUInt16LittleEndian(second[6..], 1);
                if (fault == "order") WriteInt64LittleEndian(second[40..], Usn(0));
                if (fault == "range") WriteInt64LittleEndian(second[40..], Usn(2));
                Assert.Null(prefix.Remember(page, Usn(0), Usn(count), true, false, null));
                int next = fault == "gap" ? count + 1 : count;
                Assert.Null(prefix.Remember(Page(next, History[..^1]), Usn(next),
                    Usn(next + 7), false, true, null));
            }
            finally { prefix.Dispose(); }
        }
    }

    [Fact]
    public void RememberedIdsRequireContinuousStrictPagesUntilTheEndOfTheDrain()
    {
        const uint directory = (uint)FileAttributes.Directory;
        var birth = History[..^1];
        var pending = Remember(birth);
        long start = Usn(7), end = Usn(8);
        var ordinary = Page(7, new Entry(7, 8, 1));
        Assert.False(pending.Continue(ordinary, start + 1, end, null));
        Assert.False(pending.Continue(ordinary, start, end - 1, null));
        foreach (var offset in new[] { 4, 6 })
        {
            var changed = ordinary.ToArray();
            WriteUInt16LittleEndian(changed.AsSpan(8 + offset), 2);
            Assert.False(pending.Continue(changed, start, end, null));
        }
        var repeated = Page(7, new Entry(7, 8, 1), new Entry(7, 8, 1));
        WriteInt64LittleEndian(repeated.AsSpan(8 + Size + 40), start);
        Assert.False(pending.Continue(repeated, start, Usn(9), null));

        var close = new DeferredDeletes();
        Assert.True(close.Add(Child, start));
        foreach (var conflict in new Entry[]
        {
            new(Child, Parent, 1), new(7, Child, 1), History[0], History[^2],
            new(Parent, 8, 1), new(Parent, 8, 0x100, Attributes: directory),
            new(Parent, 8, 0x80000200, Attributes: directory),
            new(7, 8, 0x1000, Attributes: directory),
            new(7, 8, 0x2000, Attributes: directory),
            new(7, 8, 0x100000, Attributes: directory)
        })
        {
            Assert.False(Remember(birth).Continue(Page(7, conflict), start, end, null));
            Assert.False(Remember(birth).Continue(Page(7, History[^1], conflict),
                start, Usn(9), close));
        }
        Assert.False(Remember(birth).Continue(Page(7, History[^1]), start, end, null));
        Assert.False(Remember(birth).Continue(Page(7, History[^1] with { Source = 1 }),
            start, end, close));
    }

    [Fact]
    public void SeparateCloseGroupsRetainEarlierUnlinksUntilTheirLastClose()
    {
        static UInt128 Id(int i) => Child + ((UInt128)(uint)i << 64);
        const int batch = 64, total = 9 * batch;
        DeferredDeletes? pending = null;
        int offset = 0;
        for (int first = 0; first < total; first += batch)
        {
            var births = History[..^1].SelectMany(entry =>
                Enumerable.Range(first, batch).Select(i =>
                    entry with { Child = Id(i) })).ToArray();
            var page = Page(offset, births);
            long start = Usn(offset), end = Usn(offset += births.Length);
            if (pending != null) Assert.True(pending.Continue(page, start, end, null));
            pending = RememberPage(page, start, end, pending);
            Assert.NotNull(pending);
            Assert.Equal(first + batch, pending.Count);
        }
        var filler = Page(offset, new Entry(7, 8, 1));
        long before = Usn(offset);
        WriteInt64LittleEndian(filler, Usn(offset += 1 << 18));
        Assert.NotNull(pending);
        Assert.True(pending.Continue(filler, before, Usn(offset), null));
        for (int last = total; last > 0; last -= batch)
        {
            Assert.NotNull(pending);
            Assert.Equal(last, pending.Count);
            var close = new DeferredDeletes();
            var entries = Enumerable.Range(last - batch, batch)
                .Select(i => History[^1] with { Child = Id(i) }).ToArray();
            for (int i = 0; i < batch; i++)
                Assert.True(close.Add(entries[i].Child, Usn(offset + i)));
            var page = Page(offset, entries);
            long start = Usn(offset), end = Usn(offset += batch);
            Assert.True(pending.Continue(page, start, end, close));
            Assert.True(close.Restore(pending, start, new(1, Usn(0), end), MaxHistory));
            Assert.True(close.Confirm(id => id == Parent));
            pending = pending.CopyExcept(close);
        }
        Assert.Null(pending);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OneFileCanSpanPagesWithOrWithoutARename(bool rename)
    {
        var records = rename ? History : Direct;
        var deletes = new DeferredDeletes();
        Assert.False(deletes.DirectOnly);
        Assert.True(deletes.Add(Child, Usn(records.Length - 1)));
        long position = Usn(0);
        for (int i = 0; i < records.Length; i++)
        {
            Assert.False(deletes.DirectOnly);
            Assert.True(deletes.Replay(Page(i, records[i]), ref position,
                Usn(records.Length)));
            Assert.Equal(Usn(i + 1), position);
        }
        Assert.True(deletes.Confirm(parent => parent == Parent));
        Assert.True(deletes.DirectOnly);

        deletes.Rewind();
        position = Usn(0);
        var missingLink = Page(0, [.. records[..^2], new(7, 8, 1), records[^1]]);
        Assert.False(deletes.Replay(missingLink, ref position, Usn(records.Length)));
        Assert.False(deletes.DirectOnly);
    }

    [Fact]
    public void DirectOnlyRequiresEveryHistoryToBeDirectAfterEachRewind()
    {
        var other = Direct.Select(e => e with { Child = Child + 2 }).ToArray();
        var deletes = new DeferredDeletes();
        Assert.True(deletes.Add(Child, Usn(7)));
        Assert.True(deletes.Add(Child + 2, Usn(12)));
        foreach (var records in new[] { Direct, History, Reopened, Copied, SparseCopy, ResetToNormal })
        {
            deletes.Rewind();
            Assert.False(deletes.DirectOnly);
            int start = 8 - records.Length;
            long position = Usn(start);
            Assert.True(deletes.Replay(Page(start, records), ref position, Usn(13)));
            Assert.False(deletes.DirectOnly);
            Assert.True(deletes.Replay(Page(8, other), ref position, Usn(13)));
            Assert.True(deletes.Confirm(id => id == Parent));
            bool scoped = records == Direct || records == History;
            Assert.Equal(scoped, deletes.DirectOnly);
            Assert.Equal(scoped, deletes.TryScope(@"E:\Repo", @"E:\Repo\Code", 1));
        }
    }

    [Fact]
    public void ADirectCloseNeedsAnExactOrdinarySubdirectoryAndEveryParent()
    {
        var deletes = new DeferredDeletes();
        Assert.True(deletes.Add(Child, Usn(4)));
        long position = Usn(0);
        Assert.True(deletes.Replay(Page(0, Direct), ref position, Usn(5)));
        const string root = @"\\?\E:\Repo";
        foreach (string suffix in new[] { "", @"\", @"2\Code", @"\.git", @"\a\.Git\b",
            @"\a\git~1", @"\a\.gitignore", @"\a\.gitattributes", @"\a\.gitmodules", @"\a." })
            Assert.False(deletes.TryScope(root, root + suffix, 1));
        Assert.False(deletes.TryScope(root, @"\\?\E:\repo\Code", 1));
        Assert.False(deletes.TryScope(root, root + @"\Code", 0));
        Assert.Null(deletes.ScopedParents);
        Assert.True(deletes.TryScope(root, root + @"\Code\Nested", 1));
        Assert.False(deletes.TryScope(root, root + @"\code\nested", 1));
        Assert.Equal("Code/Nested", Assert.Single(deletes.ScopedParents!));
        deletes.Rewind();
        Assert.Null(deletes.ScopedParents);
    }

    [Fact]
    public void RewindingSelectsTheWriteSequenceAgainAcrossPages()
    {
        var deletes = new DeferredDeletes();
        Assert.True(deletes.Add(Child, Usn(7)));
        long position = Usn(3);
        Assert.False(deletes.Replay(Page(3, Reopened[3..]), ref position, Usn(8)));
        Assert.True(deletes.MissingStart);
        foreach (var records in new Entry[][] { Reopened, [new(7, 8, 1), .. Copied], History })
        {
            deletes.Rewind();
            Assert.False(deletes.MissingStart);
            position = Usn(0);
            for (int i = 0; i < records.Length; i++)
                Assert.True(deletes.Replay(Page(i, records[i]), ref position, Usn(8)));
            Assert.False(deletes.Confirm(_ => false));
            Assert.True(deletes.Confirm(parent => parent == Parent));
        }
    }

    [Theory]
    [InlineData(19, 1)]
    [InlineData(36, 1)]
    [InlineData(65, 1)]
    [InlineData(65, 65)]
    [InlineData(128, 1)]
    [InlineData(128, 64)]
    [InlineData(128, 128)]
    [InlineData(129, 129)]
    [InlineData(512, 1)]
    [InlineData(512, 128)]
    [InlineData(513, 1)]
    [InlineData(513, 129)]
    public void ReopenedAndOrdinaryUnlinksRequireEveryParent(
        int count, int directories)
    {
        List<Entry> births = [], terminals = [];
        for (int i = 0; i < count; i++)
        {
            UInt128 id = Child + ((UInt128)(uint)i << 64);
            UInt128 parent = Parent + ((UInt128)(uint)(i % directories) << 64);
            var birth = (i == 1 ? Reopened : Direct)[..^1];
            births.AddRange(birth.Select(e => e with { Child = id, Parent = parent }));
            terminals.Add(History[^1] with { Child = id });
        }
        var pages = births.Chunk((JournalFence.PageSize - 8) / Size).ToArray();
        var pending = Assert.IsType<DeferredDeletes>(RememberPrefix(pages));
        Assert.Equal(count, pending.Count);
        var probe = Assert.IsType<DeferredDeletes>(pending.CopyExcept());
        long start = Usn(births.Count), end = Usn(births.Count + terminals.Count);
        var page = Page(births.Count, [.. terminals]);
        foreach (var reader in new[] { probe, pending })
        {
            var close = new DeferredDeletes();
            for (int i = 0; i < terminals.Count; i++)
                Assert.True(close.Add(terminals[i].Child, Usn(births.Count + i)));
            Assert.True(reader.Continue(page, start, end, close));
            Assert.True(close.Restore(reader, start, new(1, Usn(0), end), MaxHistory));
            CheckParents(close);
            Assert.Null(reader.CopyExcept(close));

            close.Rewind();
            long position = Usn(0);
            int offset = 0;
            foreach (var records in pages)
            {
                Assert.True(close.Replay(Page(offset, records), ref position, end));
                offset += records.Length;
            }
            Assert.True(close.Replay(page, ref position, end));
            CheckParents(close);
        }

        void CheckParents(DeferredDeletes close)
        {
            Assert.False(close.DirectOnly);
            HashSet<UInt128> expected = [.. births.Select(e => e.Parent)];
            Assert.False(close.Confirm(id => id != births[^1].Parent));
            Assert.True(close.Confirm(expected.Remove));
            Assert.Empty(expected);
        }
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

    private static bool ConfirmPage(byte[] page, int terminal, int end, bool collectRemoved = false)
    {
        var deletes = new DeferredDeletes();
        Assert.True(deletes.Add(Child, Usn(terminal)));
        long position = Usn(0);
        return deletes.Replay(page, ref position, Usn(end), collectRemoved: collectRemoved) &&
            deletes.Confirm(_ => true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingOrAlteredRecordsCannotCertifyADelete(bool reopened) =>
        RejectChanges(reopened ? Reopened : History);

    [Fact]
    public void MissingOrAlteredFileCopyRecordsCannotCertifyADelete() => RejectChanges(Copied);

    [Fact]
    public void ResetToNormalRequiresAnOutsideParentEvenWithMatchingMetadataEvidence()
    {
        var close = new DeferredDeletes();
        Assert.True(close.Add(Child, Usn(7)));
        long position = Usn(0);
        var end = Mark(8);
        Assert.True(close.Replay(Page(0, ResetToNormal[..4]), ref position, end.Next));
        Assert.True(close.Replay(Page(4, ResetToNormal[4..]), ref position, end.Next));
        Assert.False(close.Confirm(_ => false));
        Assert.True(close.Confirm(id => id == Parent));

        var observed = new IndexUnlinks(GitDir);
        observed.Remember(new(GitDir.Volume, Child), Mark(6), Mark(6));
        var replacement = new FileIdentity(GitDir.Volume, Child + 2);
        Assert.False(close.KnownMetadata(GitDir, null, end, observed, replacement));
        var initial = Assert.IsType<InitialUnlinks>(Capture(History[..^1]));
        Assert.False(close.KnownMetadata(GitDir, initial, end));
    }

    [Fact]
    public void ResetToNormalRequiresTheExactAttributeTransitionAndSingleUnlink()
    {
        var records = ResetToNormal;
        RejectChanges(records);
        Assert.False(Accepts([.. records[..3], records[3] with { Attributes = 0x80 },
            records[4] with { Attributes = 0x20 }, .. records[5..]]));
        Assert.False(Accepts([.. records[..^1], .. records[^2..]]));
        var move = new Entry(7, 8, 0x1000, Attributes: (uint)FileAttributes.Directory);
        Assert.False(Accepts([.. records[..4], move, .. records[4..]]));
        Assert.False(Accepts(records, terminal: 8));
        Assert.False(Accepts(records, end: 7));
    }

    [Fact]
    public void ATemporarySparseAttributeRequiresTheEntireCopySequence()
    {
        RejectChanges(SparseCopy);
        Assert.False(Accepts([.. SparseCopy[..^1], .. SparseCopy[^2..]]));
        Assert.False(Accepts([.. SparseCopy[..^2], .. History[3..]]));
        Assert.False(Accepts([.. SparseCopy[..2], .. Copied[2..]]));
        foreach (var records in new[] { History, Reopened, Copied, SparseCopy })
            for (int i = 0; i < records.Length; i++)
            {
                var altered = records.ToArray();
                altered[i] = records[i] with { Attributes = records[i].Attributes ^ 0x200 };
                Assert.False(Accepts(altered));
            }
    }

    [Fact]
    public void NamedStreamNeedsAnExactEmptyCreationAndSeparateDataWrite()
    {
        var rows = NamedStream;
        Assert.True(Full(rows));
        RejectChanges(rows, collectRemoved: true);
        Assert.True(Full([.. rows[..2], .. rows[5..]])); // Ordinary reopen.
        Assert.False(Full([.. rows[..5], .. rows[^2..]]));
        Assert.False(Full([.. rows[..5], .. Reopened[2..]]));
        Assert.False(Full([.. Direct[..3], .. rows[2..]]));
        Assert.False(Full([.. rows[..2], new(Child, Parent, 0x8000),
            new(Child, Parent, 0x80008000), .. rows[2..]]));
        Assert.False(Full([.. rows[..5], .. rows[2..]]));
        Assert.False(Full([.. rows[..7], .. rows[5..]]));
        Assert.False(Full([.. rows[..7], .. History[3..]]));
        Assert.False(Accepts(rows));
        Assert.Null(RememberPrefix(rows[..^1]));
        var pending = new DeferredDeletes();
        Assert.True(pending.Add(Child, long.MaxValue));
        long at = Usn(0);
        Assert.False(pending.Replay(Page(0, rows[..^1]), ref at, Usn(8), collectRemoved: true));

        static bool Full(Entry[] records) =>
            ConfirmPage(Page(0, records), records.Length - 1, records.Length, collectRemoved: true);
    }

    [Fact]
    public void NamedStreamExcludesMovesAndRemovedParentsOnEitherSideOfTheStream()
    {
        var close = new DeferredDeletes();
        Assert.True(close.Add(Child, Usn(9)));
        foreach (var change in new Entry[] { new(7, 8, 0x1000, Attributes: 0x10),
            new(Parent, 7, 0x80000200, Attributes: 0x10) })
            foreach (int i in new[] { 2, 8 })
            {
                close.Rewind();
                long at = Usn(0);
                var page = Page(0, [.. NamedStream[..i], change, .. NamedStream[i..]]);
                Assert.False(close.Replay(page, ref at, Usn(10), collectRemoved: true));
            }
    }

    [Fact]
    public void NamedStreamCanWidenAcrossPagesButCannotCoverASuffixChange()
    {
        var close = new DeferredDeletes();
        Assert.True(close.Add(Child, Usn(8)));
        for (int i = 2; i <= 4; i++)
        {
            close.Rewind();
            long start = Usn(i);
            Assert.False(close.Replay(Page(i, NamedStream[i]), ref start, Usn(9), collectRemoved: true));
            Assert.True(close.MissingStart);
        }
        var stream = NamedStream[2];
        foreach (var invalid in new[] { stream with { Source = 1 }, stream with { Parent = 0 },
            stream with { Attributes = 0x80 }, stream with { Reason = 0x80200000 } })
        {
            close.Rewind();
            long start = Usn(2);
            Assert.False(close.Replay(Page(2, invalid), ref start, Usn(9), collectRemoved: true));
            Assert.False(close.MissingStart);
        }
        foreach (var change in new Entry[] { History[0], new(8, Child, 1),
            new(Parent, 7, 0x80000200, Attributes: 0x10), new(7, 8, 0x1000, Attributes: 0x10) })
        {
            close.Rewind();
            long at = Usn(0);
            for (int i = 0; i < NamedStream.Length; i++)
                Assert.True(close.Replay(Page(i, NamedStream[i]), ref at, Usn(9), collectRemoved: true));
            Assert.True(close.Confirm(id => id == Parent));
            Assert.False(close.Replay(Page(9, change), ref at, Usn(10)));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NamedStreamRequiresEveryParentInTheGroupToBeExterior(bool sameParent)
    {
        UInt128 other = Child + ((UInt128)1 << 64);
        var directory = sameParent ? GitDir : CommonDir;
        var second = Direct[..^1].Select(e => e with { Child = other, Parent = directory.Id });
        Entry[] births = [.. NamedStream[..^1], .. second];
        var initial = Assert.IsType<InitialUnlinks>(Capture(births, common: CommonDir));
        var close = new DeferredDeletes();
        int terminal = births.Length;
        Assert.True(close.Add(Child, Usn(terminal)));
        Assert.True(close.Add(other, Usn(terminal + 1)));
        var end = Mark(terminal + 2);
        long at = Usn(0);
        Assert.True(close.Replay(Page(0, births), ref at, end.Next, collectRemoved: true));
        Assert.True(close.Replay(Page(terminal, History[^1], History[^1] with { Child = other }),
            ref at, end.Next, collectRemoved: true));
        Assert.False(close.Confirm(id => id != Parent));
        Assert.False(close.Confirm(id => id != directory.Id));
        HashSet<UInt128> parents = [Parent, directory.Id];
        Assert.True(close.Confirm(parents.Remove));
        Assert.Empty(parents);
        Assert.True(close.ExteriorOnly);
        Assert.False(close.DirectOnly);
        Assert.False(close.TryScope(@"E:\Repo", @"E:\Repo\Code", sameParent ? 1 : 2));
        Assert.False(close.KnownMetadata(GitDir, initial, end));
        Assert.False(close.KnownMetadata(directory, initial, end));
        close.Rewind();
        Assert.False(close.ExteriorOnly);
    }

    private static void RejectChanges(Entry[] records, bool collectRemoved = false)
    {
        bool Accepts(Entry[] rows) =>
            ConfirmPage(Page(0, rows), rows.Length - 1, rows.Length, collectRemoved);

        Assert.False(Accepts([records[0] with { Parent = 0 }, .. records[1..]]));
        for (int i = 0; i < records.Length; i++)
        {
            var entry = records[i];
            Assert.False(Accepts([.. records[..i], .. records[(i + 1)..]]));
            var copy = records.ToArray();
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
            copy[i] = entry with { Attributes = entry.Attributes == 0x80 ? 0x20u : 0x80u };
            Assert.False(Accepts(copy));
        }
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(3, false)]
    [InlineData(71, false)]
    public void CompletedRewritesAndAttributeChangesRequireAnExteriorParent(int handles, bool empty)
    {
        var rows = new List<Entry>(empty ? Reopened[..2] : Direct[..3]);
        for (int i = 0; i < handles; i++)
        {
            // Vary the order and number of reasons, including a reopen
            // with no truncation and a separate metadata-only handle.
            uint[] additions = (i % 5) switch
            {
                0 => [2, 1],
                1 => [4, 2],
                2 => [1, 2, 4, 0x8000],
                3 => [0x8000],
                _ => [2]
            };
            uint reasons = 0;
            foreach (uint added in additions)
            {
                reasons |= added;
                rows.Add(new(Child, Parent, reasons));
            }
            rows.Add(new(Child, Parent, reasons | 0x80000000));
        }
        int unlink = rows.Count;
        rows.AddRange(Direct[^2..]);
        var close = new DeferredDeletes();
        Assert.True(close.Add(Child, Usn(unlink + 1)));
        var end = Mark(rows.Count);
        long at = Usn(0);
        for (int i = 0; i < rows.Count; i++)
            Assert.True(close.Replay(Page(i, rows[i]), ref at, end.Next));
        Check(close);

        // The retained prefix makes precisely the same decision when
        // the last close crosses a drain boundary.
        var pending = Remember([.. rows.Take(unlink + 1)]);
        close.Rewind();
        Assert.True(pending.Continue(Page(unlink + 1, rows[^1]), Usn(unlink + 1),
            end.Next, close));
        Assert.True(close.Restore(pending, Usn(unlink + 1), end, MaxHistory));
        Check(close);

        void Check(DeferredDeletes proof)
        {
            Assert.True(proof.Confirm(id => id == Parent));
            Assert.False(proof.Confirm(_ => false));
            Assert.False(proof.TryScope(@"E:\Repo", @"E:\Repo\Work", 1));
            var observed = new IndexUnlinks(GitDir);
            observed.Remember(new(GitDir.Volume, Child), Mark(unlink), Mark(unlink));
            Assert.False(proof.KnownMetadata(GitDir, null, end, observed,
                new(GitDir.Volume, Child + 2)));
        }
    }

    [Fact]
    public void RepeatedWritesNeedContinuousReasonsAndOneLossAfterEveryWriterClosed()
    {
        Entry[] opened = [.. Direct[..3], new(Child, Parent, 4), new(Child, Parent, 6)];
        Entry[] complete = [.. opened, new(Child, Parent, 0x80000006)];
        Assert.True(Accepts([.. complete, .. Direct[^2..]]));
        foreach (uint reason in new uint[]
        {
            0, 2, 6, 8, 0x100, 0x106, 0x206, 0x806, 0x1006,
            0x2006, 0x10006, 0x100006, 0x80000000, 0x80000002, 0x80000007
        })
            Assert.False(Accepts([.. opened, new(Child, Parent, reason), .. Direct[^2..]]));
        foreach (var edit in new Entry[]
        {
            new(Child, Parent, 0x80000006), new(Child, Parent, 0x80010000),
            new(Child, Parent, 0x1000), new(Child, Parent, 2, Source: 4),
            new(Child, Parent, 1, Attributes: 0x420), new(Child, Parent + 1, 2),
            new(Child, 0, 1), new(Parent, Child, 0x100)
        })
            Assert.False(Accepts([.. complete, edit, .. Direct[^2..]]));
        Assert.False(Accepts([.. complete, Direct[^2], .. complete[3..], Direct[^1]]));
        Assert.False(Accepts([.. opened, .. Direct[^2..]]));
        Assert.False(Accepts([.. complete, new(Child, Parent, 1), .. Direct[^2..]]));
        Assert.False(Accepts([.. complete, .. Direct[^2..], Direct[0]], terminal: complete.Length + 1));
    }

    [Fact]
    public void ReopenedAndCopiedFilesRequireEveryWriteAndNoOtherLinkOrMove()
    {
        foreach (var records in new Entry[][]
        {
            // Step three cannot skip a partially observed rewrite.
            [.. Reopened[..3], .. Reopened[^2..]],
            [.. Reopened[..3], .. History[3..]],
            [.. History[..3], .. Reopened[3..]],
            [.. Reopened[..^2], .. History[3..]],
            [.. Reopened[..^1], .. Reopened[^2..]],
            [.. Reopened[..^1], new(Child, 0, 1), Reopened[^1]],
            [.. Reopened[..3], new(7, Child, 1), .. Reopened[3..]],
            [.. Reopened[..3], new(7, 8, 0x1000, Attributes: 0x10), .. Reopened[3..]],
            [.. Copied[..3], .. Copied[^2..]],
            [.. Copied[..3], .. History[3..]],
            [.. Copied[..3], .. Reopened[3..]],
            [.. Reopened[..3], .. Copied[3..]],
            [.. Copied[..^2], .. History[3..]],
            [.. Copied[..^1], .. Copied[^2..]]
        })
        {
            Assert.False(Accepts(records));
            Assert.Null(RememberPage(Page(0, records[..^1]),
                Usn(0), Usn(records.Length - 1), null));
        }
        Assert.False(Accepts([.. Reopened[..^1], new(Child, 0, 0x80000201)]));
        Assert.False(Accepts(Reopened, terminal: 6));
        Assert.False(Accepts(Reopened, end: 7));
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
        Assert.Null(deletes.RejectDetail);

        deletes.Rewind();
        Assert.False(deletes.MissingStart);
        position = Usn(0);
        Assert.True(deletes.Replay(Page(0, History), ref position, Usn(8)));
        Assert.True(deletes.Confirm(id => id == Parent));
        Assert.False(deletes.Replay(Page(8, new Entry(Child, Parent, 1)),
            ref position, Usn(9)));
    }

    [Fact]
    public void RejectedHistoriesReportOnlyTheObservedConflict()
    {
        var deletes = new DeferredDeletes();
        Assert.True(deletes.Add(Child, Usn(7)));
        var link = History[^2];
        Check(DeleteHistoryEmptyUnlink, link);
        Check(null, link with { Parent = 8 });
        Check(null, link with { Attributes = 0x220 });
        Check(null, link with { Source = 1 });
        Check(null, link, start: 5); // The unlink cannot be the registered close.
        Check(null, History[1]);

        var move = new Entry(5, 6, 0x1000, Attributes: (uint)FileAttributes.Directory);
        Check(DeleteHistoryDirectoryRename, move);
        Check(DeleteHistoryDirectoryRename, move with { Reason = 0x2000 });
        Check(DeleteHistoryParentChanged, move with { Child = Parent });
        Check(DeleteHistoryParentChanged, move with { Child = Parent, Reason = 0x80000200 });
        Check(null, move with { Reason = 0x100000 });
        Check(null, move with { Reason = 0x101000 });

        void Check(GapDetailCode? detail, Entry entry, int start = 0)
        {
            long position = Usn(start);
            Assert.False(deletes.Replay(Page(start, Reopened[0], Reopened[1], entry),
                ref position, Usn(8)));
            Assert.False(deletes.MissingStart);
            Assert.Equal(detail, deletes.RejectDetail);
            deletes.Rewind();
            Assert.Null(deletes.RejectDetail);
        }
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
    public void AFullReadCanExcludeASeparateDirectoryMoveForEveryLiveParent()
    {
        UInt128 high = (UInt128)1 << 80;
        var other = History.Select(e => e with
        {
            Child = Child + high, Parent = e.Parent == 0 ? 0 : Parent + high
        }).ToArray();
        var move = new Entry(7, 8, 0x1000, Attributes: 0x10);
        Entry[] records =
        [
            .. History[..^1], .. other[..^1], move,
            move with { Parent = 9, Reason = 0x2000 },
            move with { Parent = 9, Reason = 0x80002000 },
            History[^1], other[^1]
        ];
        var closes = new DeferredDeletes();
        Assert.True(closes.Add(Child, Usn(records.Length - 2)));
        Assert.True(closes.Add(Child + high, Usn(records.Length - 1)));
        long at = Usn(0), end = Usn(records.Length);
        for (int i = 0; i < records.Length; i++)
            Assert.True(closes.Replay(Page(i, records[i]), ref at, end, collectRemoved: true));
        Assert.True(closes.CheckMoves);

        const string root = @"\\?\E:\Tree";
        List<(string Location, FileIdentity Id)> batch =
        [
            (root + @"\Shared\First", new(1, Parent)),
            (root + @"\Shared\Second", new(1, Parent + high))
        ];
        // Retain the high 64 bits and share the three ancestor queries.
        Dictionary<string, FileIdentity> chain = new(StringComparer.Ordinal)
        {
            [root + @"\Shared"] = new(1, high + 7),
            [root] = new(1, 10),
            [@"\\?\E:\"] = new(1, 11)
        };
        Assert.False(closes.Confirm(_ => true));
        Assert.False(closes.Confirm(_ => true, [batch[0]], p => chain[p]));
        Assert.False(closes.Confirm(_ => true, [batch[0], batch[0]], p => chain[p]));
        Assert.False(closes.Confirm(_ => true, batch, p => p == root ? null : chain[p]));
        Assert.False(closes.Confirm(_ => true, batch, p => p == root ? new(2, 10) : chain[p]));
        foreach (var ancestor in chain.Keys)
            Assert.False(closes.Confirm(_ => true, batch,
                p => p == ancestor ? new(1, move.Child) : chain[p]));
        Assert.False(closes.IndependentCloses(Usn(14)));
        Assert.True(closes.Confirm(_ => true, batch, p => chain.Remove(p, out var id) ? id : null));
        Assert.Empty(chain);
        Assert.False(closes.IndependentCloses(Usn(13))); // The second LINK is still in this drain.
        Assert.True(closes.IndependentCloses(Usn(14)));
        Assert.True(closes.IndependentCloses(Usn(records.Length - 2)));
        Assert.False(closes.IndependentCloses(Usn(records.Length - 1)));
        foreach (var (path, _) in batch)
            Assert.True(closes.TryScope(root, path, batch.Count));
        Assert.True(closes.ScopedParents!.SetEquals(["Shared/First", "Shared/Second"]));

        // The suffix is read after sampling. It must not admit a race.
        Assert.False(closes.Replay(Page(records.Length, move), ref at, end + Size));
        closes.Rewind();
        Assert.False(closes.CheckMoves);
        Assert.Null(closes.ScopedParents);
    }

    [Fact]
    public void AFailedChainCannotCertifyTheNextDirectory()
    {
        HashSet<string> seen = new(StringComparer.Ordinal);
        HashSet<UInt128> moved = [9];
        FileIdentity? Identify(string path) => new(1, path == @"E:\Repo" ? 9u : 8u);
        foreach (string leaf in new[] { @"E:\Repo\Sub\A", @"E:\Repo\Sub\B" })
            Assert.False(DirectoryAncestry.Unmoved(leaf, GitDir with { Volume = 1 },
                moved, Identify, seen));
        Assert.False(DirectoryAncestry.Unmoved(@"E:\", new(1, 9), moved, Identify, seen));
        Assert.True(DirectoryAncestry.Unmoved(@"E:\", new(1, 10), moved, Identify, seen));
    }

    [Fact]
    public void AFullReadStillRejectsDirectParentMovesAndUnverifiableRecords()
    {
        var move = new Entry(7, 8, 0x1000, Attributes: 0x10);
        var closes = new DeferredDeletes();
        Assert.True(closes.Add(Child, Usn(8)));
        foreach (var edit in new[]
        {
            move with { Child = Parent }, move with { Child = 0 },
            move with { Source = 1 }, move with { Parent = 0 },
            move with { Reason = 0x101000 }, move with { Attributes = 0x410 },
            History[4] with { Parent = 8 }, History[^2]
        })
        {
            long at = Usn(0);
            closes.Rewind();
            Assert.False(closes.Replay(Page(0, [.. History[..4], edit, .. History[4..]]),
                ref at, Usn(9), collectRemoved: true));
        }
    }

    [Fact]
    public void AnAlreadyReadDrainDoesNotConsumeTheLookbackAllowance()
    {
        const long start = 44635552, terminal = 49111816;
        var end = new JournalFence.Watermark(1, 22605824, 51702928);
        var closes = new DeferredDeletes();
        Assert.True(closes.Add(Child, terminal));
        long first = closes.ReplayStart(start, end, MaxHistory);
        Assert.True(end.Next - first > MaxHistory + 1024 * 1024);
        Assert.True(DeferredDeletes.WithinHistory(first, start, end.Next, MaxHistory));
        Assert.True(DeferredDeletes.WithinHistory(start - MaxHistory - 4095, start, end.Next, MaxHistory));
        Assert.False(DeferredDeletes.WithinHistory(start - MaxHistory - 4096, start, end.Next, MaxHistory));
        Assert.False(DeferredDeletes.WithinHistory(first, start, start, MaxHistory));
    }

    [Fact]
    public void AShortProbeOnlyDefersForARetainedEarlierPrefix()
    {
        const int far = 110489; // 8.84 MB from CREATE to the terminal close.
        var end = Mark(far + 1);
        var closes = new DeferredDeletes();
        Assert.True(closes.Add(Child, Usn(far)));
        long start = Usn(far - 1);
        int probe = new JournalFence.ReadBudget(new Clock()).BeginHistory();
        long attempted = closes.ReplayStart(start, end, probe);
        long first = closes.ReplayStart(start, end, MaxHistory);
        Assert.True(attempted > first);
        Assert.Equal(end.First, first);
        var link = History[^2];
        long at = attempted;
        Assert.False(closes.Replay(Page(far - 2, link), ref at, end.Next, collectRemoved: true));
        Assert.True(closes.CanWidenProbe(start, end, attempted, end));
        Assert.False(closes.CanWidenProbe(start, end, first, end));
        Assert.False(closes.CanWidenProbe(start, end, attempted, null));
        Assert.False(closes.CanWidenProbe(start, end, attempted, end with { First = first + 1 }));
        Assert.False(closes.CanWidenProbe(start, end, attempted, end with { Journal = 7 }));
        Assert.False(closes.CanWidenProbe(start, end, attempted, end with { Next = start }));
        var trimmed = end with { First = attempted };
        Assert.False(closes.CanWidenProbe(start, trimmed, attempted, trimmed));

        foreach (var conflict in new[]
        {
            link with { Source = 1 }, link with { Attributes = 0x420 },
            link with { Parent = 0 }, link with { Reason = 0x10000 }, History[^1]
        })
        {
            closes.Rewind();
            at = attempted;
            Assert.False(closes.Replay(Page(far - 2, conflict), ref at, end.Next, collectRemoved: true));
            Assert.False(closes.CanWidenProbe(start, end, attempted, end));
        }

        closes.Rewind();
        at = first;
        Assert.True(closes.Replay(Page(0, History[..^2]), ref at, end.Next, collectRemoved: true));
        Assert.True(closes.Replay(Page(far - 2, link), ref at, end.Next, collectRemoved: true));
        Assert.True(closes.Replay(Page(far, History[^1]), ref at, end.Next, collectRemoved: true));
        Assert.True(closes.Confirm(id => id == Parent));
    }

    [Fact]
    public void AReadCanBeginInsideAnySupportedWriteOrRename()
    {
        foreach (var rows in new[] { History, Reopened, Copied, SparseCopy, ResetToNormal })
        {
            var closes = new DeferredDeletes();
            Assert.True(closes.Add(Child, Usn(rows.Length - 1)));
            for (int i = 1; i < rows.Length; i++)
            {
                closes.Rewind();
                long at = Usn(i);
                Assert.False(closes.Replay(Page(i, rows[i]), ref at, Usn(rows.Length)));
                Assert.True(closes.MissingStart);
            }
        }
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
    public void LargeBatchesStillRejectDuplicateCandidates()
    {
        var deletes = new DeferredDeletes();
        Assert.True(deletes.Add(Child, Usn(0)));
        Assert.False(deletes.Add(Child, Usn(1)));
        for (int i = 1; i < 513; i++)
            Assert.True(deletes.Add(Child + (uint)i, Usn(i)));
        Assert.False(deletes.Add(Child, Usn(513)));
        Assert.False(deletes.Add(Child + 512, Usn(514)));
        Assert.Equal(513, deletes.Count);
    }

    [Theory]
    [InlineData("delete file limit")]
    [InlineData("delete parent limit")]
    [InlineData("delete history time limit")]
    [InlineData("delete history span limit")]
    public void LimitDiagnosticsHaveDistinctFixedNames(string reason)
    {
        Assert.Equal(reason, ActivityEntry.SafeGapDetail(reason));
        Assert.Null(ActivityEntry.SafeGapDetail(reason + ": private"));
    }
}
