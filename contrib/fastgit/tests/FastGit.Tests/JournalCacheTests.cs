using static System.Buffers.Binary.BinaryPrimitives;
using static FastGit.JournalFence;

namespace FastGit;

public sealed partial class JournalFenceTests
{
    private static readonly Watermark PreviewStart = new(7, 50, 100);

    private static bool Warm(JournalCache cache, byte[] page) =>
        cache.TryWarm((_, _, buffer) =>
        {
            page.CopyTo(buffer);
            return page.Length;
        });

    [Fact]
    public void JournalPreviewPreservesOrderedObserversAndOnlyRequiredFields()
    {
        var end = PreviewStart with { Next = 300 };
        var clock = new TestClock();
        using var cache = new JournalCache(PreviewStart, () => end, clock);
        byte[][] pages =
        [
            ChildPage(100, 2, 3, 1, 1, false),
            ChildPage(200, 3, (UInt128)1 << 80, 2, 0x10000, false)
        ];
        for (int i = 0; i < pages.Length; i++)
        {
            int reason = 8 + (i == 0 ? 40 : 56);
            WriteUInt32LittleEndian(pages[i].AsSpan(reason + 4), 2);
            WriteUInt32LittleEndian(pages[i].AsSpan(reason + 12), 32);
            var input = pages[i].ToArray();
            input.AsSpan(reason - 8, 8).Fill(1);
            input.AsSpan(reason + 8, 4).Fill(2);
            input.AsSpan(reason + 18).Fill(3);
            Assert.True(Warm(cache, input));
        }
        Assert.False(cache.CanWarm);
        clock.Milliseconds = 100;
        var budget = new ReadBudget(clock);
        var batch = new ParentBatch(stackalloc ParentId[4]);
        List<UInt128> observed = [];
        long position = PreviewStart.Next;
        var buffer = new byte[128];
        try
        {
            foreach (var page in pages)
            {
                Assert.True(cache.TryRead(PreviewStart, end, position, buffer, out int size));
                Assert.Equal(page, buffer[..size]);
                Assert.True(budget.TryBeginPage());
                Assert.True(batch.Append(buffer.AsSpan(0, size), ref position,
                    ref budget, out _, observeFile: observed.Add));
                Array.Fill(buffer, (byte)0xff);
            }
            Assert.Equal(end.Next, position);
            Assert.Equal(new UInt128[] { 3, (UInt128)1 << 80 }, observed);
            Assert.Equal(2, batch.Items.Length);
            Assert.False(cache.TryRead(PreviewStart, end, 100, buffer, out _));
        }
        finally { batch.Dispose(); }
    }

    [Theory]
    [InlineData(101, 7, 50, 300, 100)] // new cursor
    [InlineData(100, 8, 50, 300, 100)] // recreated journal
    [InlineData(100, 7, 101, 300, 100)] // trimmed prefix
    [InlineData(100, 7, 50, 250, 100)] // regressed target
    [InlineData(100, 7, 50, 300, 200)] // skipped page
    public void JournalPreviewRequiresTheOriginalContinuousRange(long start,
        int journal, long first, long next, long position)
    {
        var target = PreviewStart with { Next = 300 };
        using var cache = new JournalCache(PreviewStart, () => target, new TestClock());
        Assert.True(Warm(cache, Page(100, 200, (3, 1))));
        var before = PreviewStart with { Next = start };
        var end = new Watermark((ulong)journal, first, next);
        byte[] buffer = new byte[128];
        Assert.False(cache.TryRead(before, end, position, buffer, out int size));
        Assert.Equal(0, size);
        Assert.False(cache.TryRead(PreviewStart, target, 100, buffer, out _));
        Assert.False(cache.CanWarm);
    }

    [Fact]
    public void JournalPreviewLeavesAGrowingLastPageForTheLiveReader()
    {
        var target = PreviewStart with { Next = 300 };
        using var cache = new JournalCache(PreviewStart, () => target, new TestClock());
        Assert.True(Warm(cache, Page(100, 200, (3, 1))));
        Assert.True(Warm(cache, Page(200, 300, (3, 2))));
        var latest = target with { Next = 350 };
        byte[] buffer = new byte[128];
        Assert.True(cache.TryRead(PreviewStart, latest, 100, buffer, out _));
        Assert.False(cache.TryRead(PreviewStart, latest, 200, buffer, out _));
    }

    [Theory]
    [InlineData(199, false)]
    [InlineData(200, true)]
    [InlineData(201, false)]
    public void JournalPreviewReadPastTargetNeedsForegroundCoverage(long through, bool valid)
    {
        var target = PreviewStart with { Next = 150 };
        using var cache = new JournalCache(PreviewStart, () => target, new TestClock());
        Assert.True(Warm(cache, Page(100, 200, (3, 1))));
        Assert.False(cache.CanWarm);
        Assert.Equal(valid, cache.TryRead(PreviewStart, target with { Next = through },
            100, new byte[128], out _));
    }

    [Fact]
    public void JournalPreviewStopsAtItsTimeAndPageLimits()
    {
        var target = PreviewStart with { Next = 1000 };
        var clock = new TestClock();
        using var cache = new JournalCache(PreviewStart, () => target, clock);
        int reads = 0;
        int Read(ulong journal, long position, Span<byte> buffer)
        {
            Assert.Equal(PreviewStart.Journal, journal);
            Assert.Equal(PreviewStart.Next + 100 * reads++, position);
            Assert.Equal(PageSize, buffer.Length);
            var page = Page(position, position + 100, (3, 1));
            page.CopyTo(buffer);
            return page.Length;
        }
        for (int i = 0; i < 4; i++) Assert.True(cache.TryWarm(Read));
        Assert.False(cache.TryWarm(Read));
        Assert.Equal(4, reads);
        reads = 0;
        using var slow = new JournalCache(PreviewStart, () => target, clock);
        Assert.True(slow.TryWarm(Read));
        clock.Milliseconds = 2;
        Assert.False(slow.TryWarm(Read));
        Assert.True(slow.TryRead(PreviewStart, target, 100, new byte[128], out _));
        using var delayed = new JournalCache(PreviewStart, () =>
        {
            clock.Milliseconds += 2;
            return target;
        }, clock);
        Assert.False(delayed.TryWarm(Read));
        Assert.Equal(1, reads);
    }

    [Fact]
    public void JournalPreviewDoesNotPollAnIdleOrDiscontinuousVolume()
    {
        Watermark?[] targets =
        [
            null, PreviewStart, new(8, 50, 200), new(7, 101, 200), new(7, 50, 99)
        ];
        foreach (var target in targets)
        {
            using var cache = new JournalCache(PreviewStart, () => target, new TestClock());
            Assert.Equal(target == PreviewStart, cache.EmptyRange);
            Assert.False(cache.TryWarm((_, _, _) => throw new InvalidOperationException()));
        }
    }

    [Fact]
    public void JournalPreviewReadFailureKeepsOnlyTheConfirmedPrefix()
    {
        var target = PreviewStart with { Next = 300 };
        using var cache = new JournalCache(PreviewStart, () => target, new TestClock());
        Assert.True(Warm(cache, Page(100, 200, (3, 1))));
        Assert.False(cache.TryWarm((_, _, _) => 0));
        Assert.False(cache.CanWarm);
        byte[] buffer = new byte[128];
        Assert.True(cache.TryRead(PreviewStart, target, 100, buffer, out _));
        Assert.False(cache.TryRead(PreviewStart, target, 200, buffer, out _));
    }

    [Fact]
    public void JournalPreviewNeverPublishesPartialOrNamedPages()
    {
        var target = PreviewStart with { Next = 200 };
        var valid = Page(100, 200, (2, 1), (3, 2));
        var named = valid.ToArray();
        WriteUInt16LittleEndian(named.AsSpan(8 + 64 + 72), 2);
        var duplicate = valid.ToArray();
        WriteInt64LittleEndian(duplicate.AsSpan(8 + 64 + 40), 100);
        var minor = valid.ToArray();
        minor[8 + 6] = 1;
        byte[][] invalid = [[], new byte[8], valid[..^1], named, duplicate, minor];
        foreach (var page in invalid)
        {
            using var cache = new JournalCache(PreviewStart, () => target, new TestClock());
            Assert.False(Warm(cache, page));
            Assert.False(cache.CanWarm);
            Assert.False(cache.TryRead(PreviewStart, target, 100, new byte[256], out _));
        }
    }
}
