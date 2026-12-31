using System.Runtime.InteropServices;
using static System.Buffers.Binary.BinaryPrimitives;
using static FastGit.JournalFence;

namespace FastGit;

// These tests inspect a whole volume. Concurrent creation and removal
// of the installer fixtures can invalidate every journal read.
[CollectionDefinition("Volume journal", DisableParallelization = true)]
public sealed class VolumeJournalCollection;

[Collection("Volume journal")]
public sealed partial class JournalFenceTests
{
    private sealed class TestClock : TimeProvider
    {
        public long Milliseconds { get; set; }
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Milliseconds;
    }

    private static bool ParsePage(ReadOnlySpan<byte> page, ref long position,
        Span<ParentId> parents, ref int count, out PageError error)
    {
        var budget = new ReadBudget(new TestClock());
        return JournalFence.ParsePage(page, ref position, parents,
            ref count, ref budget, out error);
    }

    [Fact]
    public void OnlyAnObservedDirectoryLinkCloseCanTriggerTransientReplay()
    {
        ParentId[] parents = new ParentId[2];
        int count = 0;
        long position = 100;
        void Append(UInt128 child, UInt128 parent, uint reason, bool directory = false) =>
            Assert.True(ParsePage(ChildPage(position, 3, child, parent, reason, directory),
                ref position, parents, ref count, out _));

        Append(3, 2, 0x80000200);
        Append(4, 2, 0x80000200);
        Assert.True(parents[0].Ambiguous);
        Assert.Equal(GapDetailCode.TransientMissingLinkClose, TransientBlocker(parents[0]));
        Append(2, 1, 0x80010000);
        Assert.Equal(GapDetailCode.TransientMissingLinkClose, TransientBlocker(parents[0]));
        Append(2, 1, 0x80010000, directory: true);
        var id = parents[0];
        Assert.Null(TransientBlocker(id));
        // A folded child still needs a complete independent replay.
        Assert.Null(TransientBlocker(id with { DeletedSubtree = true }));
        Assert.Equal(GapDetailCode.TransientUnsupportedId, TransientBlocker(id with { Extended = false }));
        Assert.Equal(GapDetailCode.TransientMissingLinkClose,
            TransientBlocker(id with { DeletedSubtree = true, TransientEnd = false }));
    }

    [Theory]
    [InlineData(0x10000u, false, "transient link change")]
    [InlineData(0x80010000u, true, "transient link change")]
    [InlineData(0x1000u, true, "transient directory move")]
    [InlineData(0x80002000u, true, "transient directory move")]
    [InlineData(0x800u, true, "transient unsafe directory")]
    [InlineData(0x100000u, true, "transient unsafe directory")]
    public void TransientBlockersPersistAcrossADirectoryLinkClose(
        uint reason, bool directory, string expected)
    {
        ParentId[] parents = new ParentId[2];
        int count = 0;
        long position = 100;
        Assert.True(ParsePage(ChildPage(position, 3, 3, 2, reason, directory),
            ref position, parents, ref count, out _));
        Assert.Equal(expected, TransientBlocker(parents[0])?.Text());
        Assert.True(ParsePage(ChildPage(position, 3, 2, 1, 0x80010000, true),
            ref position, parents, ref count, out _));
        Assert.True(parents[0].TransientEnd);
        Assert.Equal(expected, TransientBlocker(parents[0])?.Text());
    }

    [Fact]
    public void SlowSmallBatchesStillHaveFourPages()
    {
        var clock = new TestClock();
        var budget = new ReadBudget(clock);
        clock.Milliseconds = 100;
        for (int i = 0; i < 4; i++)
        {
            Assert.True(budget.TryBeginPage());
            Assert.False(budget.Extended);
            Assert.False(budget.Expired);
        }
        Assert.False(budget.TryBeginPage());
        Assert.True(budget.Expired);
    }

    [Theory]
    [InlineData(false, 0, 12)]
    [InlineData(false, int.MaxValue, 12)]
    [InlineData(true, 0, 40)]
    [InlineData(true, 135, 40)]
    [InlineData(true, 136, 41)]
    [InlineData(true, 2096, 286)]
    [InlineData(true, 7807, 999)]
    [InlineData(true, 7808, 1000)]
    [InlineData(true, int.MaxValue, 1000)]
    public void BusyBatchesUseTheOriginalStartTime(bool largeRead, int worktreeChanges, int limit)
    {
        var clock = new TestClock();
        var pages = new ReadBudget(clock, largeRead, worktreeChanges);
        var parents = new ReadBudget(clock, largeRead, worktreeChanges);
        var batch = new ParentBatch(stackalloc ParentId[128]);
        try
        {
            clock.Milliseconds = limit - 1;
            for (int i = 0; i < 5; i++) Assert.True(pages.TryBeginPage());
            long position = 100;
            Assert.True(batch.Append(DistinctPage(position, 1, 129),
                ref position, ref parents, out _));
            Assert.True(pages.Extended);
            Assert.True(parents.Extended);
            Assert.True(pages.TryBeginPage());
            parents.Extend(); // A deletion retry shares this deadline.
            Assert.False(parents.Expired);
            clock.Milliseconds++;
            Assert.True(pages.Expired);
            Assert.False(pages.TryBeginPage());
            Assert.True(parents.Expired);
        }
        finally { batch.Dispose(); }
    }

    [Theory]
    [InlineData(false, 0, long.MaxValue, int.MaxValue, 12)]
    [InlineData(true, 0, 32 * 1024 * 1024, 0, 40)]
    [InlineData(true, 0, 32 * 1024 * 1024, 127, 40)]
    [InlineData(true, 0, 32 * 1024 * 1024, 128, 41)]
    [InlineData(true, 0, 16 * 1024 * 1024 - 1, 517389, 295)]
    [InlineData(true, 0, 16 * 1024 * 1024, 517389, 296)]
    [InlineData(true, 2096, 16 * 1024 * 1024, 1024, 286)]
    [InlineData(true, 2096, 16 * 1024 * 1024, 517389, 296)]
    [InlineData(true, 0, long.MaxValue, int.MaxValue, 1000)]
    public void JournalBacklogIsBoundedByTheOriginalCleanSet(
        bool fullRead, int queued, long bytes, int clean, int limit)
    {
        var clock = new TestClock();
        var budget = new ReadBudget(clock, fullRead, queued, bytes, clean);
        clock.Milliseconds = limit - 1;
        for (int i = 0; i < 5; i++) Assert.True(budget.TryBeginPage());
        clock.Milliseconds++;
        Assert.False(budget.TryBeginPage());
        Assert.True(budget.Expired);
    }

    [Theory]
    [InlineData(666, 0, 228769, 206)]
    [InlineData(666, 666, 228769, 80)]
    [InlineData(670, 2, 517387, 207)]
    [InlineData(2503, 0, 517389, 665)]
    [InlineData(2546, 0, 517385, 676)]
    [InlineData(2546, 0, 127, 40)]
    [InlineData(2546, 0, 128, 41)]
    [InlineData(2546, 0, 32768, 296)]
    [InlineData(3840, 0, int.MaxValue, 1000)]
    [InlineData(3844, 0, int.MaxValue, 1000)]
    public void OnlyTheFirstUnresolvedParentSetCanExtendABusyRead(
        int count, int outside, int clean, int limit)
    {
        var clock = new TestClock();
        var budget = new ReadBudget(clock, true, journalBytes: 40 * PageSize, cleanEntries: clean);
        var locations = new DirectoryLocations();
        var ids = new ParentId[count];
        for (int i = 0; i < count; i++)
        {
            ids[i] = new((uint)i + 1, true);
            if (i < outside) locations.RememberOutside(ids[i]);
        }
        locations.EndBatch();
        for (int i = 0; i < 5; i++) Assert.True(budget.TryBeginPage());
        clock.Milliseconds = 39;
        budget.PlanParents(ids, locations, null);
        Assert.Equal(limit, budget.LimitMs);
        clock.Milliseconds = limit - 1;
        locations.Clear();
        budget.PlanParents(new ParentId[4096], locations, null);
        Assert.False(budget.Expired);
        clock.Milliseconds++;
        Assert.True(budget.Expired);
    }

    [Theory]
    [InlineData(DirectoryLocations.Limit - 1, 0)]
    [InlineData(DirectoryLocations.Limit, 0)]
    [InlineData(DirectoryLocations.Limit, 4)]
    public void ParentResolutionKeepsTheHitsCountedBeforeRotation(int cached, int fresh)
    {
        var locations = new DirectoryLocations();
        for (uint i = 1; i <= cached; i++) locations.RememberOutside(new(i, true));
        locations.EndBatch();
        var ids = new ParentId[fresh + DirectoryLocations.Limit / 2];
        for (int i = 0; i < ids.Length; i++)
            ids[i] = new((uint)(i < fresh ? cached + i + 1 : i - fresh + 1), true);

        var budget = new ReadBudget(new TestClock(), true, cleanEntries: int.MaxValue);
        budget.Extend(busy: true);
        budget.PlanParents(ids, locations, null);
        Assert.Equal(40 + fresh / 4, budget.LimitMs);
        int lookups = 0;
        foreach (var id in ids)
        {
            if (locations.IsOutside(id)) continue;
            lookups++;
            locations.RememberOutside(id);
        }
        locations.EndBatch();
        Assert.Equal(fresh, lookups);
        Assert.True(locations.IsOutside(ids[0], promote: false));
        Assert.True(locations.IsOutside(ids[^1], promote: false));
        Assert.InRange(locations.OutsideCount, ids.Length, DirectoryLocations.Limit);
    }

    [Theory]
    [InlineData(false, true, 0, 12)]
    [InlineData(true, false, 0, 12)]
    [InlineData(true, true, 40, 40)]
    public void AParentEstimateCannotRenewAProbeRaceOrExpiredRead(
        bool fullRead, bool busy, int elapsed, int limit)
    {
        var clock = new TestClock();
        var budget = new ReadBudget(clock, fullRead, cleanEntries: int.MaxValue);
        budget.Extend(busy);
        clock.Milliseconds = elapsed;
        budget.PlanParents(new ParentId[4000], new(), null);
        Assert.Equal(limit, budget.LimitMs);
        clock.Milliseconds = limit;
        Assert.True(budget.Expired);
    }

    [Fact]
    public void ParentCostExcludesOnlyWritesThatStillMatchTheirPhysicalId()
    {
        var tracked = new TrackedCache(GitIndex.Parse(IndexFixture.Create(2, [IndexFixture.Entry("Dir/A")])));
        var record = new byte[20];
        WriteUInt128LittleEndian(record.AsSpan(4), 17);
        Assert.True(tracked.Apply(record, []));
        var writes = TrackedWrites.Capture(tracked,
            Enumerable.Repeat(new PathChange("Dir/A", ChangeKind.Modified), 129).ToArray())!;
        ParentId[] parents = [new(1, true) { FirstChild = 17, RuleWrite = true },
            new(2, true), new(3, true), new(4, true)];
        int Deadline()
        {
            var budget = new ReadBudget(new TestClock(), true, cleanEntries: 128);
            budget.Extend(busy: true);
            budget.PlanParents(parents, new(), writes);
            return budget.LimitMs;
        }

        writes.Observe(parents[0], 17, 0x80000001, FileAttributes.Archive);
        Assert.Equal(40, Deadline());
        writes.Observe(parents[3], 17, 0x80010000, FileAttributes.Archive);
        Assert.Equal(41, Deadline());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(int.MaxValue)]
    public void ADirectoryDeletionRaceKeepsTheOriginalShortDeadline(int worktreeChanges)
    {
        var clock = new TestClock();
        var budget = new ReadBudget(clock, largeRead: true, worktreeChanges,
            long.MaxValue, int.MaxValue);
        var batch = new ParentBatch(stackalloc ParentId[1]);
        try
        {
            long position = 100;
            var page = ChildPage(position, 3, 2, 1, 0x80000200, false);
            Assert.True(batch.Append(page, ref position, ref budget, out _));
            Assert.True(batch.TryFollowDeletion(batch.Items[0], ref budget));
        }
        finally { batch.Dispose(); }
        clock.Milliseconds = 11;
        Assert.Equal(8 * 1024 * 1024, budget.BeginHistory());
        for (int i = 0; i < 5; i++) Assert.True(budget.TryBeginPage());
        var import = budget.ForImport(257);
        Assert.False(import.Expired);
        clock.Milliseconds++;
        Assert.True(budget.Expired);
        Assert.True(import.Expired);
    }

    [Theory]
    [InlineData(false, 0, 257, 12, 12)]
    [InlineData(true, 0, 257, 40, 297)]
    [InlineData(true, 7807, 257, 999, 999)]
    [InlineData(true, 0, int.MaxValue, 40, 1000)]
    public void ImportVerificationSharesTheStartButKeepsItsOwnDeadline(
        bool largeRead, int worktreeChanges, int children, int original, int limit)
    {
        var clock = new TestClock();
        var budget = new ReadBudget(clock, largeRead, worktreeChanges);
        budget.Extend(busy: true);
        clock.Milliseconds = 10;
        var import = budget.ForImport(children);
        clock.Milliseconds = limit - 1;
        Assert.False(import.Expired);
        Assert.Equal(original < limit, budget.Expired);
        clock.Milliseconds++;
        Assert.True(import.Expired);
        Assert.True(budget.Expired);
    }

    [Theory]
    [InlineData(false, 0, 8, 12)]
    [InlineData(false, int.MaxValue, 8, 12)]
    [InlineData(true, 0, 16, 40)]
    [InlineData(true, 2096, 16, 286)]
    [InlineData(true, int.MaxValue, 16, 1000)]
    public void HistoryReadsShareTheInitialDeadline(bool largeRead, int worktreeChanges,
        int mib, int ms)
    {
        var clock = new TestClock();
        var budget = new ReadBudget(clock, largeRead, worktreeChanges);
        clock.Milliseconds = ms - 1;
        Assert.Equal(mib * 1024 * 1024, budget.BeginHistory());
        Assert.False(budget.Expired);
        clock.Milliseconds++;
        Assert.True(budget.Expired);
    }

    [Fact]
    public void HistoryChargesActualRecordSizesAndStopsBeforeAnExpiredPage()
    {
        var clock = new TestClock();
        var budget = new ReadBudget(clock);
        budget.Extend();
        var page = Page(100, 200, (3, 1), (3, 2));
        Array.Resize(ref page, page.Length + 24);
        WriteInt32LittleEndian(page.AsSpan(8 + 80), 104);
        int reads = 0;
        var reader = new HistoryReader(budget, _ =>
        {
            reads++;
            return page;
        });
        long position = 100;
        List<int> bytes = [];
        Assert.False(reader.Replay(ref position, 300, (_, _, _, _, _, _) =>
        {
            bytes.Add(reader.RecordBytes);
            if (bytes.Count == 2) clock.Milliseconds = 12;
            return true;
        }));
        Assert.Equal(new[] { 80, 104 }, bytes);
        Assert.True(reader.TimedOut);
        Assert.Equal(1, reads);
        Assert.Equal(200, position);
    }

    [Fact]
    public void ExtendedReadsShareOneDeadlineThroughParentLookup()
    {
        var clock = new TestClock { Milliseconds = 500 };
        var budget = new ReadBudget(clock);
        ParentId[] ids = new ParentId[1];
        int count = 0;
        long position = 100;
        for (int i = 0; i < 31; i++)
        {
            clock.Milliseconds = 500 + i / 3;
            Assert.True(budget.TryBeginPage());
            Assert.Equal(i >= 4, budget.Extended);

            // A sibling disqualifies a single-file write, including across pages.
            UInt128 child = i == 5 ? 3U : 2U;
            var page = ChildPage(position, 3, child, 1, 1, false);
            Assert.True(JournalFence.ParsePage(page, ref position, ids,
                ref count, ref budget, out _));
            Assert.Equal(1, count);
            Assert.Equal(i >= 5, ids[0].AmbiguousWorktreeChange("Tools"));
        }

        clock.Milliseconds = 511;
        Assert.False(budget.Expired);
        clock.Milliseconds++;
        Assert.True(budget.Expired);
        Assert.False(budget.TryBeginPage());
    }

    private static byte[] DistinctPage(long start, int first, int count) =>
        Page(start, start + count, Enumerable.Range(first, count)
            .Select(x => ((ushort)2, (UInt128)(uint)x)).ToArray());

    [Fact]
    public void ParentGrowthPreservesPriorRecordsAndDeduplicates()
    {
        var batch = new ParentBatch(stackalloc ParentId[128]);
        try
        {
            var clock = new TestClock();
            var budget = new ReadBudget(clock);
            long position = 100;
            var first = ChildPage(position, 3, 4, 3, 0x80000200, false);
            Assert.True(batch.Append(first, ref position, ref budget, out _));
            clock.Milliseconds = 11;
            var wide = DistinctPage(position, 1, 192);
            Assert.True(batch.Append(wide, ref position, ref budget, out _));
            Assert.True(budget.Extended);
            Assert.Equal(193, batch.Items.Length);
            Assert.Equal(1, batch.Items[0].Edits.Removed);
            Assert.True(batch.Items[0].Extended);
            Assert.False(batch.Items[3].Extended);
            Assert.Equal(batch.Items[0].Value, batch.Items[3].Value);
            var more = DistinctPage(position, 1, 256);
            Assert.True(batch.Append(more, ref position, ref budget, out _));
            Assert.Equal(257, batch.Items.Length);
            Assert.Equal(1, batch.Items[0].Edits.Removed);
            clock.Milliseconds++;
            Assert.True(budget.Expired);
        }
        finally { batch.Dispose(); }
    }

    [Fact]
    public void ParentLookupFollowsTheSurvivorMovedByDirectoryDeletion()
    {
        var batch = new ParentBatch(stackalloc ParentId[128]);
        try
        {
            var budget = new ReadBudget(new TestClock());
            long position = 100;
            UInt128 survivor = ((UInt128)1 << 96) + 7;
            Assert.True(batch.Append(ChildPage(position, 3, 8, 7, 0x80000200, false),
                ref position, ref budget, out _));
            Assert.True(batch.Append(DistinctPage(position, 1, 129),
                ref position, ref budget, out _));
            Assert.True(batch.Append(ChildPage(position, 3, 9, survivor, 0x80000200, false),
                ref position, ref budget, out _));
            Assert.True(batch.TryFollowDeletion(new(7, true), ref budget));
            // The next record on this very page refers to the parent
            // that just moved out of the last slot.
            var deletion = DeletePage(position, 3, 7, survivor);
            var sibling = ChildPage(position + 1, 3, 11, survivor, 0x80000200, false);
            Assert.True(batch.Append([.. deletion, .. sibling.AsSpan(8)],
                ref position, ref budget, out _));
            Assert.True(batch.CanResolve);
            Assert.False(batch.TryFollowDeletion(new(7, true), ref budget));
            Assert.Equal(4, batch.Items[0].Edits.Removed);

            // The V2 parent with the same value remains independent. The
            // V3 survivor moved from the last slot into the first one.
            Assert.True(batch.Append(ChildPage(position, 3, 10, survivor, 0x80000200, false),
                ref position, ref budget, out _));
            Assert.Equal(130, batch.Items.Length);
            Assert.Equal(((UInt128)7, false), batch.Items[7].Key);
            Assert.Equal((survivor, true), batch.Items[0].Key);
            Assert.True(batch.Items[0].DeletedSubtree);
            Assert.Equal(5, batch.Items[0].Edits.Removed);
            Assert.True(batch.TryFollowDeletion(new(survivor, true), ref budget));
        }
        finally { batch.Dispose(); }
    }

    [Fact]
    public void OnlyDistinctParentsTriggerTheExtendedDeadline()
    {
        var batch = new ParentBatch(stackalloc ParentId[128]);
        try
        {
            var clock = new TestClock();
            var budget = new ReadBudget(clock);
            clock.Milliseconds = 20;
            long position = 100;
            var repeated = Page(100, 500, Enumerable.Repeat(
                ((ushort)2, (UInt128)1), 256).ToArray());
            Assert.True(batch.Append(repeated, ref position, ref budget,
                out _));
            Assert.Equal(1, batch.Items.Length);
            var small = DistinctPage(position, 1, 128);
            Assert.True(batch.Append(small, ref position, ref budget, out _));
            Assert.False(budget.Extended);
            var extra = DistinctPage(position, 129, 1);
            long prior = position;
            Assert.False(batch.Append(extra, ref position, ref budget,
                out var error));
            Assert.Equal(PageError.TimeLimit, error);
            Assert.True(budget.Expired);
            Assert.Equal(prior, position);
        }
        finally { batch.Dispose(); }
    }

    [Fact]
    public void ExpiryDuringARecordDoesNotHideAMissingParent()
    {
        var clock = new TestClock();
        var budget = new ReadBudget(clock);
        budget.Extend();
        long position = 100;
        int count = 0;
        var bad = ChildPage(position, 3, 2, 0, 1, false);
        Assert.False(JournalFence.ParsePage(bad, ref position, new ParentId[1],
            ref count, ref budget, out var error, observeFile: _ => clock.Milliseconds = 12));
        Assert.True(budget.Expired);
        Assert.Equal(PageError.MissingParent, error);
        Assert.Equal(100, position);

        var valid = ChildPage(position, 3, 2, 1, 1, false);
        Assert.False(JournalFence.ParsePage(valid, ref position, new ParentId[1],
            ref count, ref budget, out error));
        Assert.Equal(PageError.TimeLimit, error);
        Assert.Equal(100, position);
    }

    [Fact]
    public void AdditionalStorageNeedsHeadroomForTheIndexAndOverlappingCopies()
    {
        Assert.True(ReadBudget.CanGrow(ReadBudget.MaxHistoryBytes));
        Assert.False(ReadBudget.CanGrow(long.MaxValue));
    }

    [Fact]
    public void ParentTableGrowsPastSixtyFourThousandWithoutRestartingTheDeadline()
    {
        const int formerLimit = 64 * 1024;
        var batch = new ParentBatch(stackalloc ParentId[128]);
        try
        {
            var clock = new TestClock();
            var budget = new ReadBudget(clock);
            long position = 1;
            for (int first = 1; first <= formerLimit; first += 1000)
            {
                Assert.True(budget.TryBeginPage());
                int count = Math.Min(1000, formerLimit - first + 1);
                var page = DistinctPage(position, first, count);
                Assert.True(batch.Append(page, ref position, ref budget,
                    out _));
            }
            clock.Milliseconds = 11;
            Assert.True(batch.Append(DistinctPage(position, formerLimit + 1, 1),
                ref position, ref budget, out _));
            Assert.True(batch.Append(DistinctPage(position, 4095, 3),
                ref position, ref budget, out _));
            Assert.Equal(formerLimit + 1, batch.Items.Length);
            Assert.Equal((UInt128)1, batch.Items[0].Value);
            Assert.Equal((UInt128)(formerLimit + 1), batch.Items[^1].Value);
            clock.Milliseconds++;
            long prior = position;
            var extra = DistinctPage(position, formerLimit + 2, 1);
            Assert.False(batch.Append(extra, ref position, ref budget,
                out var error));
            Assert.Equal(PageError.TimeLimit, error);
            Assert.Equal(prior, position);
        }
        finally { batch.Dispose(); }
    }

    [Fact]
    public void JournalLossDistinguishesAnOverrunFromGenerationAndCursorChanges()
    {
        var before = new Watermark(12, 1, 200);
        Assert.Equal(GapDetailCode.JournalNoCursor, Discontinuity(null, before));
        Assert.Equal(GapDetailCode.JournalUnavailable, Discontinuity(before, null));
        Assert.Equal(GapDetailCode.JournalChanged, Discontinuity(before, new(13, 201, 400)));
        Assert.Equal(GapDetailCode.JournalOverrun, Discontinuity(before, new(12, 201, 400)));
        Assert.Equal(GapDetailCode.JournalRegression, Discontinuity(before, new(12, 1, 199)));

        // The journal still covers the old cursor, but not the end of
        // an extended read. The recorded lower bound did not overtake it.
        var current = new Watermark(12, 200, 300);
        Assert.Null(before.ReadThrough(301, current));
        Assert.Equal(GapDetailCode.JournalRegression, Discontinuity(before, current));
    }

    [Fact]
    public void EveryGapHasADistinctLogDescription()
    {
        var reasons = new HashSet<string>();
        foreach (var reason in Enum.GetValues<GapReason>())
        {
            var text = reason.Text(87);
            Assert.NotEqual("other", text);
            Assert.True(reasons.Add(text));
            Assert.Equal(text, ActivityEntry.SafeReason(text));
        }
        var details = new HashSet<string>();
        foreach (var code in Enum.GetValues<GapDetailCode>())
        {
            var text = code.Text();
            Assert.True(details.Add(text));
            Assert.NotEqual("other", text);
            if (code >= GapDetailCode.BoundaryCapture)
            {
                Assert.Equal(text, ActivityEntry.SafeBoundaryDetail(text));
                Assert.Null(ActivityEntry.SafeGapDetail(text));
            }
            else Assert.Equal(text, ActivityEntry.SafeGapDetail(text));
        }
    }

    [Fact]
    public void OnlyAnUnambiguousProbeTimeoutCanDeferTheOriginalInterval()
    {
        // Compare against the original text-based policy for every reason,
        // including unknown errors and a conflict alongside a timeout.
        GapDetailCode?[] details = [null, .. Enum.GetValues<GapDetailCode>()
            .Select(d => (GapDetailCode?)d), (GapDetailCode)255];
        foreach (var reason in Enum.GetValues<GapReason>().Append((GapReason)255))
        foreach (int error in reason == GapReason.ParentOpenFailed ? new[] { 5, 87, 123 } : [0])
        foreach (var detail in details)
        {
            var full = DrainResult.Lost(reason, detail, error);
            var probe = full.ForProbe();
            bool defer = (reason.Text(error), detail?.Text()) is
                ("USN time limit", null) or
                ("USN missing parent", "delete history time limit") or
                ("USN parent open failed: 87", "transient time limit");
            Assert.Equal(DrainOutcome.Lost, full.Outcome);
            Assert.Equal(defer ? DrainOutcome.Deferred : DrainOutcome.Lost, probe.Outcome);
            Assert.Equal(reason is GapReason.TimeLimit or GapReason.ParentLimit || error == 5,
                full.RetryLater);
            if (defer)
            {
                Assert.Null(probe.Gap);
                Assert.False(probe.RetryLater);
            }
            else Assert.Equal(full, probe);
        }
        Assert.Equal(DrainOutcome.Complete, DrainResult.Complete.ForProbe().Outcome);
        Assert.Equal(DrainOutcome.Deferred, DrainResult.Deferred.ForProbe().Outcome);
    }

    [Theory]
    [InlineData(2, false, 12)]
    [InlineData(3, false, 12)]
    [InlineData(2, true, 40)]
    [InlineData(3, true, 40)]
    public void AFailedParentNeedsItsOwnDirectoryDelete(int format,
        bool largeRead, int limit)
    {
        var batch = new ParentBatch(stackalloc ParentId[1]);
        try
        {
            ushort version = (ushort)format;
            var missing = new ParentId(7, version == 3);
            var clock = new TestClock();
            var budget = new ReadBudget(clock, largeRead);
            long position = 100;
            var first = ChildPage(100, version, 9, 7, 0x80000200, false);
            Assert.True(batch.Append(first, ref position, ref budget, out _));
            if (largeRead) budget.Extend(busy: true);
            clock.Milliseconds = limit - 1;
            Assert.True(batch.CanResolve);
            Assert.False(batch.TryFollowDeletion(new ParentId(7, version != 3),
                ref budget));
            Assert.True(batch.TryFollowDeletion(missing, ref budget));
            Assert.False(batch.CanResolve);
            Assert.True(budget.Extended);
            // The low 64 bits alone cannot identify a ReFS directory.
            UInt128 other = version == 3 ? ((UInt128)1 << 96) + 7 : 6;
            Assert.True(batch.Append(DeletePage(200, version, other, 8),
                ref position, ref budget, out _));
            Assert.False(batch.CanResolve);
            Assert.False(batch.TryFollowDeletion(new ParentId(8, version == 3),
                ref budget));
            Assert.True(batch.Append(DeletePage(300, version, 7, 8),
                ref position, ref budget, out _));
            Assert.True(batch.CanResolve);
            Assert.Equal(1, batch.Items.Length);
            Assert.Equal((UInt128)8, batch.Items[0].Value);
            Assert.True(batch.Items[0].DeletedSubtree);
            Assert.Equal(3, batch.Items[0].Edits.Removed);
            Assert.Equal(2, batch.Items[0].Edits.Direct);

            Assert.True(batch.TryFollowDeletion(batch.Items[0], ref budget));
            Assert.False(batch.CanResolve);
            Assert.True(batch.Append(DeletePage(400, version, 8, 10),
                ref position, ref budget, out _));
            Assert.True(batch.CanResolve);
            Assert.Equal(1, batch.Items.Length);
            Assert.Equal((UInt128)10, batch.Items[0].Value);
            Assert.True(batch.Items[0].DeletedSubtree);
            Assert.Equal(4, batch.Items[0].Edits.Removed);
            Assert.Equal(1, batch.Items[0].Edits.Direct);
            Assert.False(batch.TryFollowDeletion(batch.Items[0],
                ref budget));
            Assert.False(budget.Expired);
            clock.Milliseconds++;
            Assert.False(budget.TryBeginPage());
        }
        finally { batch.Dispose(); }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void ADirectoryDeleteCannotHideConflictingRecords(int format)
    {
        ushort version = (ushort)format;
        Reject(ChildPage(200, version, 7, 8, 0x80000200, false));
        Reject(ChildPage(200, version, 7, 8, 0x200, true));
        Reject(ChildPage(200, version, 7, 8, 0x80000300, true));
        foreach (uint id in new uint[] { 7, 8 })
        {
            var asParent = ChildPage(400, version, 11, id, 0x80000200, false);
            var asChild = ChildPage(400, version, id, 10, 0x80000100, true);
            Reject(asParent, afterDeletes: true);
            Reject(asChild, afterDeletes: true);

            // A delete later in the same page must not hide the reuse.
            var retry = DeletePage(401, version, id, 10);
            Reject([.. asParent, .. retry.AsSpan(8)], afterDeletes: true);
            Reject([.. asChild, .. retry.AsSpan(8)], afterDeletes: true);
        }

        void Reject(byte[] conflict, bool afterDeletes = false)
        {
            var batch = new ParentBatch(stackalloc ParentId[2]);
            try
            {
                var budget = new ReadBudget(new TestClock());
                long position = 100;
                var first = ChildPage(100, version, 9, 7, 0x80000200, false);
                Assert.True(batch.Append(first, ref position, ref budget, out _));
                Assert.True(batch.TryFollowDeletion(batch.Items[0], ref budget));
                if (afterDeletes)
                {
                    Assert.True(batch.Append(DeletePage(200, version, 7, 8),
                        ref position, ref budget, out _));
                    Assert.True(batch.TryFollowDeletion(batch.Items[0],
                        ref budget));
                    Assert.True(batch.Append(DeletePage(300, version, 8, 10),
                        ref position, ref budget, out _));
                    Assert.True(batch.CanResolve);
                }
                else
                {
                    Assert.True(batch.Append(conflict, ref position, ref budget,
                        out _));
                    Assert.False(batch.CanResolve);
                    conflict = DeletePage(position, version, 7, 8);
                }
                Assert.True(batch.Append(conflict, ref position, ref budget,
                    out _));
                Assert.False(batch.CanResolve);
            }
            finally { batch.Dispose(); }
        }
    }

    [Fact]
    public void OnlyAPreciseFirstDirectoryLinkCloseCanRequireReplay()
    {
        Assert.True(Eligible());
        Assert.False(Eligible(version: 2));
        Assert.False(Eligible(minor: 1));
        Assert.False(Eligible(source: 1));
        Assert.False(Eligible(attributes: 0x20));
        Assert.False(Eligible(attributes: 0x410));
        Assert.False(Eligible(reason: 0x10000));
        Assert.False(Eligible(otherId: true));
        Assert.False(Eligible(second: true));
        Assert.False(Eligible(busy: true));
        Assert.False(Eligible(unsafeEdit: true));
        Assert.False(Eligible(folded: true));
        Assert.False(Eligible(expired: true));

        static bool Eligible(ushort version = 3, ushort minor = 0, uint source = 0,
            uint attributes = 0x10, uint reason = 0x80010000, bool otherId = false,
            bool second = false, bool busy = false, bool unsafeEdit = false,
            bool folded = false, bool expired = false)
        {
            var batch = new ParentBatch(stackalloc ParentId[3]);
            var clock = new TestClock();
            var budget = new ReadBudget(clock, largeRead: true);
            try
            {
                long position = 100;
                var first = ChildPage(position, version, 9, 7, unsafeEdit ? 0x10000u : 0x80000200u, false);
                Assert.True(batch.Append(first, ref position, ref budget, out _));
                if (second || folded)
                {
                    if (second) Assert.True(batch.TryFollowDeletion(batch.Items[0], ref budget));
                    Assert.True(batch.Append(DeletePage(position, version, 7, 8), ref position, ref budget, out _));
                }
                if (busy) budget.Extend(busy: true);
                Assert.True(batch.TryFollowDeletion(batch.Items[0], ref budget));
                UInt128 child = batch.Items[0].Value;
                if (otherId) child += (UInt128)1 << 96;
                byte[] tail = ChildPage(position, version, child, 10, reason, true);
                var data = tail.AsSpan(8);
                WriteUInt16LittleEndian(data[6..], minor);
                WriteUInt32LittleEndian(data[(version == 3 ? 60 : 44)..], source);
                WriteUInt32LittleEndian(data[(version == 3 ? 68 : 52)..], attributes);
                if (expired) clock.Milliseconds = 12;
                bool parsed = batch.Append(tail, ref position, ref budget, out var error);
                if (expired) Assert.Equal(PageError.TimeLimit, error);
                else Assert.True(parsed);
                return parsed && batch.CanResolve && batch.RequiredReplay != 0;
            }
            finally { batch.Dispose(); }
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AFailedParentCannotReappearAfterTheLinkClose(bool samePage)
    {
        foreach (var conflict in new[]
        {
            ChildPage(300, 3, 7, 8, 0x100, true),
            ChildPage(300, 3, 9, 7, 1, false),
            DeletePage(300, 3, 7, 8)
        })
        {
            var batch = new ParentBatch(new ParentId[2]);
            var budget = new ReadBudget(new TestClock());
            try
            {
                long position = 100;
                Assert.True(batch.Append(ChildPage(position, 3, 9, 7, 0x80000200, false),
                    ref position, ref budget, out _));
                Assert.True(batch.TryFollowDeletion(batch.Items[0], ref budget));
                var close = ChildPage(position, 3, 7, 8, 0x80010000, true);
                if (samePage)
                {
                    WriteInt64LittleEndian(close, 400);
                    Assert.True(batch.Append([.. close, .. conflict.AsSpan(8)], ref position, ref budget, out _));
                }
                else
                {
                    Assert.True(batch.Append(close, ref position, ref budget, out _));
                    Assert.True(batch.CanResolve);
                    Assert.True(batch.Append(conflict, ref position, ref budget, out _));
                }
                Assert.False(batch.CanResolve);
            }
            finally { batch.Dispose(); }
        }
    }

    [Fact]
    public void RequiresContinuousJournalCoverage()
    {
        var previous = new Watermark(12, 10, 200);
        Assert.True(previous.Covers(previous));
        Assert.True(new Watermark(12, 200, 300).Covers(previous));
        Assert.False(new Watermark(15, 10, 300).Covers(previous));
        Assert.False(new Watermark(12, 201, 300).Covers(previous));
        Assert.False(new Watermark(12, 10, 199).Covers(previous));
    }

    [Fact]
    public void APageCanIncludeWritesAfterTheFirstQuery()
    {
        var start = new Watermark(12, 10, 100);
        var first = new Watermark(12, 10, 200);
        var last = new Watermark(12, 40, 400);
        long position = start.Next;
        ParentId[] parents = new ParentId[3];
        int count = 0;
        // Both parents are seen in one watch batch. Replaying the
        // second parent would look like a missing notification.
        var page = Page(first.Next - 1, 300, (3, 1), (3, 2));
        Assert.True(ParsePage(page, ref position, parents, ref count,
            out _));
        Assert.Equal(2, count);
        Assert.True(position > first.Next);
        var cursor = start.ReadThrough(position, last).GetValueOrDefault();
        Assert.Equal(new Watermark(12, 40, 300), cursor);
        Assert.Equal(cursor, start.ReadThrough(position, cursor));

        // A second query saw more writes than the parsed page. Keep
        // the next record pending, even if more arrive before the read.
        count = 0;
        position = cursor.Next;
        Assert.True(ParsePage(Page(300, 450, (3, 3)), ref position,
            parents, ref count, out _));
        Assert.Equal(1, count);
        Assert.Equal((UInt128)3, parents[0].Value);
        Assert.True(parents[0].Extended);
        Assert.True(parents[0].Edits.Unsafe);
    }

    [Fact]
    public void CannotAdvanceAcrossAChangedOrTruncatedJournal()
    {
        var start = new Watermark(12, 10, 100);
        Assert.Null(start.ReadThrough(300, null));
        Assert.Null(start.ReadThrough(300, new Watermark(13, 10, 400)));
        Assert.Null(start.ReadThrough(300, new Watermark(12, 101, 400)));
        Assert.Null(start.ReadThrough(300, new Watermark(12, 10, 299)));
        Assert.Null(start.ReadThrough(99, new Watermark(12, 10, 400)));
    }

    [Fact]
    public void ParentIdsUseBothHalvesAndDeduplicateAcrossPages()
    {
        UInt128 high = (UInt128)1 << 100;
        ParentId[] parents = new ParentId[5];
        int count = 0;
        long position = 100;
        byte[] first = Page(100, 300, (3, high), (3, high), (2, 24));
        byte[] second = Page(300, 500, (3, high), (3, high + 1), (3, 1), (2, 1), (2, 24));
        Assert.True(ParsePage(first, ref position, parents, ref count,
            out _));
        Assert.Equal(300, position);
        Assert.True(ParsePage(second, ref position, parents, ref count,
            out _));
        Assert.Equal(500, position);
        Assert.Equal(5, count);
        Assert.Equal((high, true), (parents[0].Value, parents[0].Extended));
        Assert.Equal(((UInt128)24, false),
            (parents[1].Value, parents[1].Extended));
        Assert.Equal((high + 1, true),
            (parents[2].Value, parents[2].Extended));
        Assert.Equal(((UInt128)1, true), parents[3].Key);
        Assert.Equal(((UInt128)1, false), parents[4].Key);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void OneNotificationCannotExplainSiblingChanges(int format)
    {
        ushort version = (ushort)format;
        UInt128 other = version == 3 ? ((UInt128)1 << 96) + 2 : 3;
        ParentId[] ids = new ParentId[1];
        int count = 0;
        long position = 100;
        foreach (UInt128 child in new UInt128[] { 2, 2, other, 2 })
        {
            var page = ChildPage(position, version, child, 1, 1, false);
            Assert.True(ParsePage(page, ref position, ids, ref count,
                out _));
            Assert.Equal(1, count);
            Assert.Equal(position >= 400, ids[0].AmbiguousWorktreeChange("Tools"));
            Assert.Equal(position < 400, ids[0].DataWrite);
            Assert.Equal(position < 400, ids[0].RuleWrite);
        }
        Assert.True(ids[0].AmbiguousWorktreeChange(""));
        Assert.False(ids[0].AmbiguousWorktreeChange(".git"));
        Assert.False(ids[0].AmbiguousWorktreeChange(".git/refs"));
        Assert.True(ids[0].AmbiguousWorktreeChange(".github"));
        Assert.True(new ParentId(1, true).AmbiguousWorktreeChange("Tools"));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void KeepsLinkChangesAcrossPagesAndApartFromRuleWrites(int format)
    {
        ushort version = (ushort)format;
        ParentId[] ids = new ParentId[2];
        int count = 0;
        long position = 100;
        void Append(UInt128 child, UInt128 parent, uint reason, bool directory = false)
        {
            var page = ChildPage(position, version, child, parent, reason, directory);
            Assert.True(ParsePage(page, ref position, ids, ref count, out _));
        }

        Append(2, 1, 0x4);
        Append(2, 1, 0x80000006);
        Append(2, 1, 0x8000);
        Append(2, 1, 0x80008000);
        Assert.True(ids[0].RuleWrite);
        Assert.False(ids[0].DataWrite);
        Assert.False(ids[0].LinkChanged);

        Append(3, 1, 0x80010000);
        Append(2, 1, 0x80000002);
        Append(5, 4, 0x80010000, directory: true);
        Assert.Equal(2, count);
        Assert.False(ids[0].RuleWrite);
        Assert.True(ids[0].LinkChanged);
        Assert.True(ids[1].LinkChanged);
        Assert.False(ids[1].RuleWrite);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void DataWritesRequireOneRegularChildAndActualData(int format)
    {
        ushort version = (ushort)format;
        UInt128 file = version == 3 ? (UInt128)1 << 100 : 42;
        ParentId[] ids = new ParentId[1];
        int count = 0;
        long position = 100;
        foreach (uint reason in new uint[] { 1, 2, 4, 0x80000007, 0x80000000 })
        {
            var page = ChildPage(position, version, file, 1, reason, false);
            Assert.True(ParsePage(page, ref position, ids, ref count,
                out _));
            Assert.True(ids[0].DataWrite);
            Assert.True(ids[0].RuleWrite);
            Assert.Equal(file, ids[0].FirstChild);
        }
        foreach (UInt128 child in new UInt128[] { 0, 1, file })
        {
            count = 0;
            uint reason = child == file ? 0x80000000 : 1;
            var page = ChildPage(position, version, child, 1, reason, false);
            Assert.True(ParsePage(page, ref position, ids, ref count,
                out _));
            Assert.False(ids[0].DataWrite);
        }
    }

    [Theory]
    [InlineData(0)]       // An empty reason is not a data write.
    [InlineData(0x11)]    // Named stream
    [InlineData(0x101)]   // Creation
    [InlineData(0x201)]   // Deletion
    [InlineData(0x401)]   // Extended attributes
    [InlineData(0x801)]   // Security
    [InlineData(0x1001)]  // Rename from
    [InlineData(0x2001)]  // Rename to
    [InlineData(0x8001)]  // Basic metadata
    [InlineData(0x10001)] // Hard link
    [InlineData(0x100001)]
    [InlineData(0x40000001)]
    [InlineData(1, FileAttributes.Directory)]
    [InlineData(1, FileAttributes.Device)]
    [InlineData(1, FileAttributes.ReparsePoint)]
    public void UnsafeEventsInvalidateTheWholeWriteBatch(int reason,
        FileAttributes attributes = 0)
    {
        foreach (ushort version in new ushort[] { 2, 3 })
        {
            ParentId[] ids = new ParentId[1];
            int count = 0;
            long position = 100;
            var unsafePage = ChildPage(200, version, 2, 1,
                (uint)reason, false);
            int offset = 8 + (version == 2 ? 40 : 56) + 12;
            WriteUInt32LittleEndian(unsafePage.AsSpan(offset),
                (uint)attributes);
            foreach (var page in new[]
            {
                ChildPage(100, version, 2, 1, 1, false), unsafePage,
                ChildPage(300, version, 2, 1, 0x80000002, false)
            })
            {
                Assert.True(ParsePage(page, ref position, ids, ref count,
                    out _));
                Assert.Equal(position == 200, ids[0].DataWrite);
                Assert.Equal(position == 200 || reason == 0x8001, ids[0].RuleWrite);
            }
        }
    }

    [Theory]
    [InlineData(0x800, false)]   // Security
    [InlineData(0x10000, false)] // Hard link
    [InlineData(0x100000, false)] // Reparse point
    [InlineData(0x100, true)]    // Directory created
    [InlineData(0x200, true)]    // Directory deleted
    [InlineData(0x1000, true)]   // Rename from
    [InlineData(0x2000, true)]   // Rename to
    public void AParentNotificationCannotCertifyStructuralChanges(
        int reason, bool directory)
    {
        foreach (ushort version in new ushort[] { 2, 3 })
        {
            ParentId[] ids = new ParentId[1];
            int count = 0;
            long position = 100;
            var page = ChildPage(position, version, 2, 1,
                (uint)reason, directory);
            Assert.True(ParsePage(page, ref position, ids, ref count,
                out _));
            Assert.True(ids[0].AmbiguousWorktreeChange("Tools"));
        }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void MixedDeletesStillRequireAWorktreeRebuild(int format)
    {
        ushort version = (ushort)format;
        UInt128 high = version == 3 ? (UInt128)1 << 96 : 0;
        UInt128 parent = high + 8, child = high + 7;
        ParentId[] ids = new ParentId[3];
        int count = 0;
        long position = 100;
        var changes = Page(100, 200, (version, child), (version, parent));
        Assert.True(ParsePage(changes, ref position, ids, ref count,
            out _));
        var removal = DeletePage(200, version, child, parent);
        Assert.True(ParsePage(removal, ref position, ids, ref count,
            out _));
        Assert.Equal(1, count);
        Assert.Equal(parent, ids[0].Value);
        Assert.True(ids[0].DeletedSubtree);

        // The remaining parent can itself be deleted in another page.
        var next = DeletePage(300, version, parent, high + 9);
        Assert.True(ParsePage(next, ref position, ids, ref count,
            out _));
        Assert.Equal(1, count);
        Assert.Equal(high + 9, ids[0].Value);
        Assert.True(ids[0].DeletedSubtree);

        const string root = @"\\?\E:\Repo";
        List<string> changed = [];
        List<DeletedTree>? candidate = null;
        Assert.True(CollectDirectory(root, root + @"-other\Temp", changed,
            ids[0], ref candidate));
        Assert.False(CollectDirectory(root, root, changed,
            ids[0], ref candidate));
        Assert.False(CollectDirectory(root, root + @"\Src", changed,
            ids[0], ref candidate));
        Assert.Null(candidate);
        Assert.Empty(changed);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void PureDeletesRollUpAcrossPagesToOneSurvivingParent(int format)
    {
        ushort version = (ushort)format;
        ParentId[] ids = new ParentId[3];
        int count = 0;
        long position = 100;
        foreach (var page in new[]
        {
            ChildPage(100, version, 6, 3, 0x80000200, false),
            ChildPage(200, version, 5, 2, 0x80000200, false),
            DeletePage(300, version, 3, 2),
            DeletePage(400, version, 2, 1)
        })
            Assert.True(ParsePage(page, ref position, ids, ref count,
                out _));
        Assert.Equal(1, count);
        Assert.Equal(4, ids[0].Edits.Removed);
        Assert.Equal(1, ids[0].Edits.Direct);
        Assert.True(ids[0].AmbiguousWorktreeChange("Tools"));

        const string root = @"\\?\E:\Repo";
        List<string> changed = [];
        List<DeletedTree>? candidate = null;
        Assert.True(CollectDirectory(root, root, changed,
            ids[0], ref candidate));
        Assert.True(CollectDirectory(root, root + @"\Tools", changed,
            ids[0], ref candidate));
        Assert.True(CollectDirectory(root, root + @"\Other", changed,
            ids[0], ref candidate));
        Assert.Equal(new[]
        {
            new DeletedTree("", 4),
            new DeletedTree("Tools", 4),
            new DeletedTree("Other", 4)
        }, candidate);
        Assert.Equal(new[] { "", "Tools", "Other" }, changed);
    }

    [Theory]
    [InlineData(0x1000)] // Rename from
    [InlineData(0x2000)] // Rename to
    [InlineData(0x10000)] // Hard link
    [InlineData(0x100000)] // Reparse
    [InlineData(0x800)] // Security
    [InlineData(0x4)] // Truncate
    [InlineData(0x100)] // Create
    [InlineData(0, true)] // Reparse attribute on a plain delete
    public void UnsafeDescendantsStayUnsafeAcrossDeletes(
        int reason, bool reparse = false)
    {
        foreach (ushort version in new ushort[] { 2, 3 })
        {
            ParentId[] ids = new ParentId[3];
            int count = 0;
            long position = 100;
            var first = ChildPage(100, version, 4, 3,
                0x80000200 | (uint)reason, false);
            if (reparse)
            {
                int offset = 8 + (version == 2 ? 40 : 56) + 12;
                WriteUInt32LittleEndian(first.AsSpan(offset), 0x400);
            }
            foreach (var page in new[]
            {
                first, ChildPage(200, version, 5, 3, 0x80000200, false),
                DeletePage(300, version, 3, 2),
                DeletePage(400, version, 2, 1)
            })
                Assert.True(ParsePage(page, ref position, ids, ref count,
                    out _));
            Assert.Equal(1, count);
            Assert.True(ids[0].DeletedSubtree);
            Assert.True(ids[0].Edits.Unsafe);
        }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void CreateAndDeleteCanBeMatchedAcrossPages(int format)
    {
        ushort version = (ushort)format;
        ParentId[] ids = new ParentId[2];
        long position = 100;
        int count = 0;
        foreach (var page in new[]
        {
            ChildPage(100, version, 2, 1, 0x100, true),
            ChildPage(200, version, 2, 1, 0x80000100, true),
            ChildPage(300, version, 3, 2, 0x100, false),
            ChildPage(400, version, 3, 2, 0x102, false),
            ChildPage(500, version, 3, 2, 0x80000102, false),
            ChildPage(600, version, 3, 2, 0x80000200, false),
            DeletePage(700, version, 2, 1)
        })
            Assert.True(ParsePage(page, ref position, ids, ref count,
                out _));
        Assert.Equal(1, count);
        Assert.True(ids[0].DeletedSubtree);
        List<DeletedTree>? trees = null;
        const string root = @"\\?\E:\Work";
        Assert.True(CollectDirectory(root, root, [], ids[0], ref trees));
        Assert.Equal(new DeletedTree("", 2, Created: 2, DirectCreated: 1),
            Assert.Single(trees!));
        trees = null;
        Assert.True(CollectDirectory(root, root + @"\Scratch", [],
            ids[0], ref trees));
        Assert.Equal(new DeletedTree("Scratch", 2, Created: 2, DirectCreated: 1),
            Assert.Single(trees!));
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(2, true)]
    [InlineData(3, false)]
    [InlineData(3, true)]
    [InlineData(3, false, 140)]
    public void ClosedSiblingCreatesCanOutnumberADeletedTreeAcrossPages(
        int version, bool deleteFirst, int created = 3)
    {
        UInt128 Id(uint n) => version == 3 ? (UInt128)n << 64 : n;
        var ids = new ParentId[created + 3];
        int count = 0;
        long position = 100;
        var budget = new ReadBudget(new TestClock());
        List<UInt128> observed = [];
        List<PathChange> paths = [];
        void Record(uint child, uint parent, uint reason, bool directory = false)
        {
            var page = ChildPage(position, (ushort)version, Id(child), Id(parent), reason, directory);
            Assert.True(JournalFence.ParsePage(page, ref position, ids, ref count,
                ref budget, out _, observeFile: observed.Add));
        }
        void RemoveOld()
        {
            Record(3, 2, 0x80000200);
            Record(2, 1, 0x80000200, true);
            paths.Add(new("Assets/Old/file", ChangeKind.Removed));
            paths.Add(new("Assets/Old", ChangeKind.Removed));
        }

        if (deleteFirst) RemoveOld();
        for (uint i = 0; i < created; i++)
        {
            uint folder = 10 + 2 * i;
            Record(folder, 1, 0x100, true);
            Record(folder, 1, 0x80000100, true);
            Record(folder + 1, folder, 0x80000102);
            paths.Add(new($"Assets/New{i}", ChangeKind.Added));
            paths.Add(new($"Assets/New{i}/file", ChangeKind.Added));
            paths.Add(new($"Assets/New{i}", ChangeKind.Modified));
        }
        Record(5, 4, 0x80000001);
        paths.Add(new("Code/edited", ChangeKind.Modified));
        if (!deleteFirst) RemoveOld();

        Assert.Equal(created + 2, count);
        Assert.Contains(Id(3), observed);
        Assert.Contains(Id(5), observed);
        var parent = Assert.Single(ids[..count], id => id.DeletedSubtree);
        Assert.Equal(Id(1), parent.Value);
        const string root = @"\\?\E:\Work";
        List<DeletedTree>? trees = null;
        Assert.True(CollectDirectory(root, root + @"\Assets", [], parent, ref trees));
        Assert.Equal(new DeletedTree("Assets", 2, Created: created, DirectCreated: created),
            Assert.Single(trees!));

        var expected = paths.Where(p => p.Path != "Assets/Old/file").ToList();
        expected.Add(new("Assets", ChangeKind.Modified));
        bool rules = false;
        Assert.True(Observation.ScopeDeletions(trees!, paths, ref rules));
        Assert.False(rules);
        Assert.Equal(expected, paths);
    }

    [Theory]
    [InlineData(0x100u)] // Unclosed create
    [InlineData(0x80000001u)] // Write to an existing sibling
    [InlineData(0x80000900u)] // Security
    [InlineData(0x80001100u)] // Rename
    [InlineData(0x80010100u)] // Hard link
    [InlineData(0x80000100u, FileAttributes.ReparsePoint)]
    [InlineData(0x80000100u, FileAttributes.Device)]
    public void ANewSiblingCannotHideUnsafeEditsAtTheSurvivingParent(
        uint reason, FileAttributes attributes = 0)
    {
        var ids = new ParentId[2];
        int count = 0;
        long position = 100;
        var last = ChildPage(400, 3, 5, 1, reason, false);
        WriteUInt32LittleEndian(last.AsSpan(8 + 56 + 12), (uint)attributes);
        foreach (var page in new[]
        {
            ChildPage(100, 3, 3, 2, 0x80000200, false),
            DeletePage(200, 3, 2, 1),
            ChildPage(300, 3, 4, 1, 0x80000100, true),
            last
        })
            Assert.True(ParsePage(page, ref position, ids, ref count, out _));
        Assert.Equal(1, count);
        List<DeletedTree>? trees = null;
        const string root = @"\\?\E:\Work";
        Assert.False(CollectDirectory(root, root + @"\Assets", [], ids[0], ref trees));
        Assert.Null(trees);
    }

    [Fact]
    public void ARemovedDirectoryCannotBorrowDeletesFromItsSibling()
    {
        var first = new TreeEdits().Record(3, 0x80000200, 0);
        var second = new TreeEdits().Record(5, 0x80000102, 0);
        var forest = new TreeEdits()
            .Record(2, 0x80000200, FileAttributes.Directory).Merge(first)
            .Record(4, 0x80000200, FileAttributes.Directory).Merge(second);
        Assert.True(forest.Unsafe);
    }

    [Theory]
    [InlineData(0x80000102u, false, true)] // A new file could be .gitignore.
    [InlineData(0x80000200u, false, true)]
    [InlineData(0x80000100u, true, true)]
    [InlineData(0x80001000u, true, false)]
    [InlineData(0x80002000u, true, false)]
    [InlineData(0x80010000u, true, false)]
    [InlineData(0x80100000u, true, false)]
    [InlineData(0x80000800u, true, false)]
    public void AReportedWriteCannotHideStructuralChangesOutsideTheDeletedTree(
        uint reason, bool directory, bool accepted)
    {
        var ids = new ParentId[1];
        int count = 0;
        long position = 100;
        foreach (var page in new[]
        {
            ChildPage(100, 3, 9, 7, 0x80000001, false),
            ChildPage(200, 3, 8, 7, reason, directory),
            ChildPage(300, 3, 9, 7, 0x80000001, false)
        })
            Assert.True(ParsePage(page, ref position, ids, ref count, out _));

        FileEdits edits = default;
        edits.ObserveParent(ids[0], "Code");
        List<PathChange> paths =
            [new("Assets/Old/file", ChangeKind.Removed),
             new("Assets/Old", ChangeKind.Removed),
             new("Assets/New", ChangeKind.Added),
             new("Code/edited", ChangeKind.Modified)];
        bool rules = false;
        Assert.Equal(accepted, Observation.ScopeDeletions(
            [new("Assets", 2, Created: 1, DirectCreated: 1)], paths, ref rules, edits));
        Assert.False(rules);
        if (!accepted) return;
        Assert.Contains(new PathChange("Code/edited", ChangeKind.Modified), paths);
        Assert.Contains(new PathChange("Code", ChangeKind.Modified), paths);
    }

    [Theory]
    [InlineData(0x100)]
    [InlineData(0x102)]
    [InlineData(0x10100)]
    [InlineData(0x1100)]
    [InlineData(0x100100)]
    public void IncompleteOrUnsafeCreatesCannotDisappear(int reason)
    {
        var nested = new TreeEdits().Record(4, (uint)reason, 0);
        var parent = new TreeEdits().Record(2, 0x80000200, 0);
        Assert.True(parent.Merge(nested).Unsafe);
        Assert.True(nested.Record(5, 0x80000100, 0).Unsafe);
    }

    private static byte[] DeletePage(long start, ushort version,
        UInt128 child, UInt128 parent) =>
        ChildPage(start, version, child, parent, 0x80000200, true);

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void OnlyTheSameClosedFileCanBeRemovedAfterAWrite(int format)
    {
        ushort version = (ushort)format;
        UInt128 high = version == 3 ? (UInt128)1 << 96 : 0;
        UInt128 file = high + 2, other = high == 0 ? 3U : 2U;
        const uint closed = 0x80000006, deleted = 0x80000200;
        bool Candidate(params (UInt128 Child, UInt128 Parent, uint Reason, bool Dir)[] events)
        {
            var ids = new ParentId[4];
            int count = 0;
            long pos = 100;
            foreach (var e in events)
            {
                var page = ChildPage(pos, version, e.Child, e.Parent, e.Reason, e.Dir);
                Assert.True(ParsePage(page, ref pos, ids, ref count, out _));
            }
            Assert.Equal(1, count);
            Assert.True(ids[0].Edits.Unsafe);
            bool candidate = ids[0].Rewrite == RewriteStage.TreeRemoved;
            List<DeletedTree>? trees = null;
            Assert.Equal(candidate, CollectDirectory(@"\\?\D:\repo", @"\\?\D:\repo\Scratch",
                [], ids[0], ref trees));
            if (candidate) Assert.True(Assert.Single(trees!).Rewritten);
            trees = null;
            Assert.Equal(candidate, CollectDirectory(@"\\?\D:\repo", @"\\?\D:\repo",
                [], ids[0], ref trees));
            return candidate;
        }

        var write = (file, (UInt128)4, 4U, false);
        var close = (file, (UInt128)4, closed, false);
        var remove = (file, (UInt128)4, deleted, false);
        var folder = ((UInt128)4, (UInt128)5, deleted, true);
        Assert.True(Candidate(write, close, remove, folder));
        Assert.False(Candidate(write, remove, folder));
        Assert.False(Candidate(write, close, (file, 4, 0x1000, false),
            (file, 4, 0x2000, false), (file, 4, 0x80002000, false), remove, folder));
        Assert.False(Candidate(write, close, (other, 4, deleted, false), folder));
        Assert.False(Candidate(write, (other, 4, 1, false), close, remove, folder));
        Assert.False(Candidate(write, close, (file, 4, deleted | 1, false), folder));
        Assert.False(Candidate(write, close, (file, 4, deleted, true), folder));
        Assert.False(Candidate(write, close, remove, (other, 4, deleted, false), folder));
        Assert.False(Candidate(write, close, remove, folder, (6, 5, deleted, false)));
        Assert.False(Candidate((6, 5, deleted, false), write, close, remove, folder));
        Assert.False(Candidate(write, close, remove, folder, (5, 6, deleted, true)));
        foreach (uint reason in new uint[] { 0x100, 0x800, 0x1000, 0x8000, 0x10000 })
            Assert.False(Candidate((file, 4, reason, false), write, close, remove, folder));
    }

    private static byte[] ChildPage(long start, ushort version,
        UInt128 child, UInt128 parent, uint reason, bool directory)
    {
        byte[] page = Page(start, start + 100, (version, parent));
        var record = page.AsSpan(8);
        if (version == 2)
            WriteUInt64LittleEndian(record[8..], (ulong)child);
        else
            WriteUInt128LittleEndian(record[8..], child);
        int offset = version == 2 ? 40 : 56;
        WriteUInt32LittleEndian(record[offset..], reason);
        if (directory)
            WriteUInt32LittleEndian(record[(offset + 12)..], 0x10);
        return page;
    }

    [Fact]
    public void InvalidAndOversizedPagesRequireFullValidation()
    {
        byte[] valid = Page(100, 200, (3, 1));
        foreach (int length in new[] { 0, 7, 8, 9, valid.Length - 1 })
            Reject(valid[..length]);
        foreach (int length in new[] { -1, 0, 64, 79, 88 })
        {
            var invalid = valid.ToArray();
            WriteInt32LittleEndian(invalid.AsSpan(8), length);
            Reject(invalid);
        }
        Reject(Page(100, 100, (3, 1)));
        Reject(Page(99, 200, (3, 1)));
        Reject(Page(100, 200, (4, 1)));
        Reject(Page(100, 200, (2, 0)), PageError.MissingParent);
        Reject(Page(100, 200, (3, 0)), PageError.MissingParent);
        Reject(Page(100, 200, (3, 1), (3, 2)), PageError.ParentLimit);

        static void Reject(byte[] page, PageError expected = PageError.Invalid)
        {
            long position = 100;
            int count = 0;
            Assert.False(ParsePage(page, ref position, new ParentId[1],
                ref count, out var error));
            Assert.Equal(expected, error);
            Assert.Equal(100, position);
        }
    }

    [Fact]
    public void DeletedSequencerDirectoriesStayInTheMetadataStream()
    {
        const string root = @"\\?\E:\Work\Repo";
        List<string> changed = [];
        var id = new ParentId(1, true) { DeletedSubtree = true };
        List<DeletedTree>? candidate = null;
        bool Collect(string path) =>
            CollectDirectory(root, path, changed, id, ref candidate);
        Assert.True(Collect(root + @"\.git"));
        Assert.True(Collect(root + @"\.git\refs"));
        Assert.False(Collect(root + @"\.github"));
        Assert.False(Collect(root + @"\src\.git"));
        Assert.False(Collect(root));
        Assert.Null(candidate);
        Assert.Equal(new[] { ".git", ".git/refs" }, changed);
    }

    [Fact]
    public void PublishesOnlyRelativeDirectoriesInsideThePhysicalRoot()
    {
        const string root = @"\\?\E:\Work\Repo";
        List<string> changed = [];
        List<DeletedTree>? candidate = null;
        bool Collect(string path) =>
            CollectDirectory(root, path, changed, default, ref candidate);
        Assert.True(Collect(root + @"\"));
        Assert.True(Collect(root + "\\Code\\\u811a\u672c"));
        Assert.True(Collect(root + @"-2\Other"));
        Assert.True(Collect(@"\\?\E:\Work"));
        Assert.True(Collect(@"\\?\D:\Work\Repo\Other"));
        Assert.False(Collect(@"\\?\E:\Work\repo\Other"));
        Assert.Null(candidate);
        Assert.Equal(new[] { "", "Code/脚本" }, changed);
    }

    [Fact]
    public void ResolveWriteRequiresTheOriginalParentAndOneLink()
    {
        var temp = Directory.CreateTempSubdirectory("fastgit-write-");
        try
        {
            string root = temp.CreateSubdirectory("repo").FullName;
            var parent = temp.CreateSubdirectory(@"repo\Saved\Db");
            string file = Path.Combine(parent.FullName, "test-wal");
            File.WriteAllText(file, "before");
            using var fence = TryOpen(root);
            if (fence == null) return;
            for (int attempt = 0; attempt < 8; attempt++)
            {
                File.AppendAllText(file, "x");
                var observed = new HashSet<UInt128>();
                HashSet<string> paths = [];
                var result = fence.Drain(paths, out _, out var deleted,
                    out var edits, observeFile: id => observed.Add(id));
                if (result.Outcome != DrainOutcome.Complete)
                {
                    Assert.Equal(default, edits);
                    Assert.Empty(paths);
                    continue;
                }
                Assert.Null(deleted);
                var write = Assert.IsType<FileWrite>(edits.DataWrite);
                Assert.Equal(write, edits.RuleWrite);
                Assert.Null(edits.LinkParents);
                Assert.Contains(write.Child, observed);
                Assert.Equal("Saved/Db", Assert.Single(paths));
                Assert.Equal("Saved/Db", write.Parent);
                Assert.Equal("Saved/Db/test-wal", fence.ResolveWrite(write));
                Assert.Null(fence.ResolveWrite(write with
                {
                    Parent = "saved/Db"
                }));
                Assert.Null(fence.ResolveWrite(write with
                {
                    Child = write.ParentId
                }));

                string alias = Path.Combine(temp.FullName, "alias");
                Assert.NotEqual(0, CreateHardLinkW(alias, file, 0));
                Assert.Equal(FileIdentity.Links.Multiple,
                    FileIdentity.Inspect(file));
                Assert.Null(fence.ResolveWrite(write));
                File.Delete(alias);
                string moved = Path.Combine(temp.FullName, "outside");
                File.Move(file, moved);
                File.WriteAllText(file, "replacement");
                Assert.Null(fence.ResolveWrite(write));
                File.Move(moved, file, overwrite: true);
                using var held = File.Open(file, FileMode.Open,
                    FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                File.Delete(file);
                Assert.Null(fence.ResolveWrite(write));
                return;
            }
            Assert.Fail("Unable to read a continuous file write batch.");
        }
        finally { temp.Delete(recursive: true); }
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CreateHardLinkW(string link, string existing,
        nint security);

    [Fact]
    public void LocalJournalWhenAvailableSeparatesSiblingWorktrees()
    {
        var temp = Directory.CreateTempSubdirectory("fastgit-usn-");
        try
        {
            string root = temp.CreateSubdirectory("repo").FullName;
            string nested = temp.CreateSubdirectory(@"repo\Src\Child").FullName;
            string sibling = temp.CreateSubdirectory(@"repo-2\Other").FullName;
            File.WriteAllText(Path.Combine(root, "a"), "a");
            File.WriteAllText(Path.Combine(nested, "b"), "b");
            using var fence = TryOpen(root);
            if (fence is null)
                return; // 支持关闭 USN 的本地卷, 不替用户启用.

            HashSet<string> changed = new(StringComparer.OrdinalIgnoreCase);
            // 测试进程共享整卷日志, 别处删除目录可让一次读取合法地失效.
            for (int attempt = 0; attempt < 8; attempt++)
            {
                var scratch = Directory.CreateDirectory(
                    Path.Combine(sibling, "scratch"));
                File.AppendAllText(Path.Combine(scratch.FullName, "x"), "a");
                scratch.Delete(recursive: true);
                File.AppendAllText(Path.Combine(sibling, "ignored"), "a");
                File.AppendAllText(Path.Combine(root, "a"), "a");
                File.AppendAllText(Path.Combine(nested, "b"), "b");
                var observed = new HashSet<UInt128>();
                var result = fence.Drain(changed, out _, out var candidate,
                    out var edits, observeFile: id => observed.Add(id));
                Assert.Null(edits.DataWrite);
                Assert.Null(edits.RuleWrite);
                if (result.Outcome != DrainOutcome.Complete)
                {
                    Assert.Equal(default, edits);
                    Assert.Empty(changed);
                    continue;
                }
                // All file IDs reach tickets, including writes through
                // an alias outside the worktree. Only local paths are returned.
                foreach (var file in new[] { Path.Combine(root, "a"),
                    Path.Combine(nested, "b"), Path.Combine(sibling, "ignored") })
                    Assert.Contains(FileIdentity.At(file)!.Value.Id, observed);
                Assert.Null(candidate);
                var read = Assert.IsType<ReadMetrics>(fence.LastRead);
                Assert.True(read.Pages > 0);
                Assert.True(read.Records >= read.Parents);
                Assert.True(read.Lookups >= 2);
                Assert.True(read.Lookups + read.OutsideHits >= read.Parents);
                Assert.InRange(read.ResolveMs, 0, read.ElapsedMs);
                Assert.Null(read.TimeoutStage);
                Assert.Equal(new[] { "", "Src/Child" }, changed.Order(StringComparer.Ordinal));
                AssertBoundaryTimeout(fence, read);
                return;
            }
            Assert.Fail("Unable to resolve any continuous USN batch.");
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static byte[] Page(long start, long next, params (ushort Version, UInt128 Parent)[] records)
    {
        byte[] page = new byte[8 + records.Sum(record => record.Version == 2 ? 64 : 80)];
        WriteInt64LittleEndian(page, next);
        var data = page.AsSpan(8);
        foreach (var (version, parent) in records)
        {
            int length = version == 2 ? 64 : 80;
            WriteInt32LittleEndian(data, length);
            WriteUInt16LittleEndian(data[4..], version);
            if (version == 2)
                WriteUInt64LittleEndian(data[16..], (ulong)parent);
            else
                WriteUInt128LittleEndian(data[24..], parent);
            WriteInt64LittleEndian(data[(version == 2 ? 24 : 40)..], start++);
            data = data[length..];
        }
        return page;
    }
}
