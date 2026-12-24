using System.Runtime.InteropServices;
using System.Text.Json;

namespace FastGit;

public sealed class FillTimingTests
{
    [Fact]
    public void WorkerHintsSeparateSkippedDirectChecksFromSkippedFsCacheVerification()
    {
        var timing = new FillTiming(100, 0, FillMode.Direct, Checked: 7, Reused: 3, ReusedChecks: 2);
        Span<byte> bytes = stackalloc byte[FillTiming.Size];
        timing.Write(bytes);
        var worker = new ActivityEntry("cache", "tracked", 1, "partial fill") { WorkerPid = 1 };
        worker.FillTime(FillTiming.Read(bytes), TimeSpan.FromMilliseconds(1));
        Assert.Equal(7, worker.TrackedChecked);
        Assert.Equal(3, worker.TrackedHits);
        Assert.Equal(2, worker.TrackedSkipped);
        Assert.Null(worker.TrackedVerifySkipped);
        var line = JsonSerializer.Serialize(worker, ActivityJson.Default.ActivityEntry);
        Assert.Contains("trackedSkipped=2", LogCommand.Format([line], LogFormat.Text).Utf8);

        var reader = new ActivityEntry("cache", "tracked", 1, "partial fill");
        reader.FillTime(timing, TimeSpan.Zero);
        Assert.Null(reader.TrackedSkipped);
        var fscache = timing with { Mode = FillMode.FsCache };
        reader.FillTime(fscache, TimeSpan.Zero);
        Assert.Null(reader.TrackedVerifySkipped);
        var warm = new ActivityEntry("cache", "tracked", 1, "cold fill") { WorkerPid = 1 };
        warm.FillTime(fscache, TimeSpan.Zero);
        Assert.Equal(7, warm.TrackedChecked);
        Assert.Null(warm.TrackedSkipped);
        Assert.Equal(2, warm.TrackedVerifySkipped);
        line = JsonSerializer.Serialize(warm, ActivityJson.Default.ActivityEntry);
        Assert.Contains("trackedVerifySkipped=2", LogCommand.Format([line], LogFormat.Text).Utf8);
        var invalid = new ActivityEntry("cache", "tracked", 1, "cold fill") { WorkerPid = 1 };
        invalid.FillTime(fscache with { Checked = 1 }, TimeSpan.Zero);
        Assert.Null(invalid.TrackedVerifySkipped);
    }

    [Theory]
    [InlineData("workerPid", "clientPid")]
    [InlineData("\"tracked\"", "\"directory\"")]
    [InlineData("\"cache\"", "\"foreground\"")]
    [InlineData("fscache", "serial")]
    [InlineData("trackedChecked\":7", "trackedChecked\":1")]
    public void SkipCountersRequireTheAssociatedWorkerAndMode(string from, string to)
    {
        const string original = """
            {"kind":"cache","command":"tracked","reason":"partial fill","workerPid":123,
             "trackedMode":"fscache","trackedChecked":7,"trackedVerifySkipped":2,"trackedSkipped":4}
            """;
        string line = original.Replace(from, to);
        Assert.NotEqual(original, line);
        foreach (var format in new[] { LogFormat.Text, LogFormat.Json })
        {
            string result = LogCommand.Format([line], format).Utf8;
            Assert.Contains("trackedChecked", result);
            Assert.DoesNotContain("trackedVerifySkipped", result);
            Assert.DoesNotContain("trackedSkipped", result);
        }
    }

    [Fact]
    public void PublishPrefixIsIndependentOfTheTwoBinarySections()
    {
        // Durations above 4 s must survive the DLL / daemon boundary.
        var timing = new FillTiming(48_000_000_000, 40_123_456_789,
            FillMode.FsCache, Checked: 517_391);
        Span<byte> bytes = stackalloc byte[FillTiming.Size + 16];
        bytes.Fill(0xa5);
        timing.Write(bytes);
        Assert.Equal(timing, FillTiming.Read(bytes));
        Assert.Equal(192, FillTiming.Size);
        Assert.True(bytes[FillTiming.Size..].IndexOfAnyExcept((byte)0xa5) < 0);

        var row = new ActivityEntry("cache", "tracked", 48_443.54, "cold fill");
        row.FillTime(timing, TimeSpan.FromMilliseconds(48_300.005));
        var json = JsonSerializer.SerializeToElement(row, ActivityJson.Default.ActivityEntry);
        Assert.Equal(40_123.46m, json.GetProperty("gitMs").GetDecimal());
        Assert.Equal(7_876.54m, json.GetProperty("fastGitClientMs").GetDecimal());
        Assert.Equal(8_320.08m, json.GetProperty("fastGitMs").GetDecimal());
        Assert.Equal("fscache", json.GetProperty("trackedMode").GetString());
        Assert.Equal(517_391, json.GetProperty("trackedChecked").GetInt32());
        Assert.Equal(0, json.GetProperty("trackedHits").GetInt32());
        Assert.Equal(0, json.GetProperty("pathspecItems").GetInt32());
        Assert.False(json.TryGetProperty("directoriesVisited", out _));
        Assert.NotNull(LogCommand.ReadFillTiming(json, 48_443.54m));
    }

    [Fact]
    public void DirectoryCountersFollowTheNativeLayoutAndOnlyReportActiveBranches()
    {
        // struct fastgit_fill after its two uint64 durations.
        ReadOnlySpan<int> words = [4, 13, 0, 32, 0, 0, 0, 27, 22, 24];
        Span<byte> bytes = stackalloc byte[FillTiming.Size];
        new FillTiming(1_000_000, 800_000).Write(bytes);
        MemoryMarshal.AsBytes(words).CopyTo(bytes[16..]);
        var timing = FillTiming.Read(bytes);
        Assert.Equal(new FillTiming(1_000_000, 800_000, FillMode.Cold,
            FillFlags.Preloaded | FillFlags.Untracked | FillFlags.NativeUntracked,
            Checked: 32, UntrackedCandidates: 27, UntrackedHits: 22, UntrackedNodes: 24), timing);
        var row = new ActivityEntry("cache", "directory", 2, "cold fill");
        row.FillTime(timing, TimeSpan.FromMilliseconds(1));
        var json = JsonSerializer.SerializeToElement(row, ActivityJson.Default.ActivityEntry);
        Assert.Equal("cold", json.GetProperty("directoryRestore").GetString());
        Assert.Equal(32, json.GetProperty("directoriesVisited").GetInt32());
        Assert.True(json.GetProperty("preloaded").GetBoolean());
        Assert.Equal(27, json.GetProperty("untrackedCandidates").GetInt32());
        Assert.Equal(22, json.GetProperty("untrackedHits").GetInt32());
        Assert.Equal(24, json.GetProperty("untrackedNodes").GetInt32());
        Assert.False(json.TryGetProperty("prefetched", out _));
        Assert.False(json.TryGetProperty("prefetchUnused", out _));
        Assert.False(json.TryGetProperty("directoryPrefetchMs", out _));
        Assert.False(json.TryGetProperty("untrackedCopied", out _));
        Assert.False(json.TryGetProperty("trackedChecked", out _));
        Assert.False(json.TryGetProperty("directoryQuery", out _));
        Assert.False(json.TryGetProperty("directoryWalkMs", out _));
    }

    [Fact]
    public void DirectoryPhasesShareOneLayoutAcrossPublishAndForeground()
    {
        // Native order, with explicit zero timings and values longer than 4s.
        ReadOnlySpan<ulong> times = [12_000_000_000, 1_234_567_890];
        ReadOnlySpan<int> counts = [6, 1010 | 1024 | 4096, 2, 3, 7, 4, 14, 0, 0, 0, 1741, 2, 13, 15];
        ReadOnlySpan<ulong> stages = [5_000_000_000, 4_987_654_321, 0, 350_001, 0];
        ReadOnlySpan<int> unusedAndCopied = [3, 11];
        ReadOnlySpan<ulong> prefetch = [9_654_321];
        ReadOnlySpan<int> scopes = [93, 49, 40, 12, 9, 2, 37, 6, 4, 21, 8, 3, 1, 2, 17, 6];
        Span<byte> bytes = stackalloc byte[FillTiming.Size];
        MemoryMarshal.AsBytes(times).CopyTo(bytes);
        MemoryMarshal.AsBytes(counts).CopyTo(bytes[16..]);
        MemoryMarshal.AsBytes(stages).CopyTo(bytes[72..]);
        MemoryMarshal.AsBytes(unusedAndCopied).CopyTo(bytes[112..]);
        MemoryMarshal.AsBytes(prefetch).CopyTo(bytes[120..]);
        MemoryMarshal.AsBytes(scopes).CopyTo(bytes[128..]);
        var timing = new FillTiming(times[0], times[1], FillMode.Partial,
            FillFlags.Prepare | FillFlags.Walk | FillFlags.Hooks | FillFlags.Encode |
            FillFlags.Verify | FillFlags.Write | FillFlags.Prefetch | FillFlags.PrefetchChanged |
            FillFlags.PrefetchScoped, 2, 3, 7, 4, Prefetched: 14,
            Query: FillQuery.Present | FillQuery.Writable | FillQuery.HasUntracked |
                FillQuery.Collapsed | FillQuery.Prefix | FillQuery.Exclude | FillQuery.ICase,
            Fallback: FillFallback.DirtyPath, VerifiedNodes: 13, EncodedNodes: 15,
            PrepareNs: stages[0], VerifyNs: stages[1], EncodeNs: stages[3],
            PrefetchUnused: 3, UntrackedCopied: 11, PrefetchNs: prefetch[0],
            PrefetchCandidates: 93, PrefetchPlanned: 49, PrefetchAttempted: 40,
            PrefetchAccepted: 12, PrefetchSkipped: 9, PrefetchExpired: 2,
            PrefetchCovered: 37, PrefetchScopes: 6, PrefetchInvalidated: 4,
            ListingsCovered: 21, ListingsScopes: 8, ListingsInvalidated: 3,
            ListingsExpired: 1, PrefetchStage: 2, PrefetchRechecked: 17, ListingsRechecked: 6);
        Assert.Equal(timing, FillTiming.Read(bytes));
        Assert.Equal(timing, MemoryMarshal.Read<FillTiming>(bytes));
        Span<byte> encoded = stackalloc byte[FillTiming.Size];
        timing.Write(encoded);
        Assert.True(bytes.SequenceEqual(encoded));

        var row = new ActivityEntry("cache", "directory", 12_002, "partial fill");
        row.FillTime(timing, TimeSpan.FromSeconds(12));
        Assert.Equal("status", row.DirectoryQuery);
        Assert.Equal("normal", row.DirectoryDisplay);
        Assert.Equal("dirty path", row.DirectoryFallback);
        Assert.Equal("exclude", row.PathspecKind);
        Assert.True(row.DirectoryPrefix);
        Assert.True(row.DirectoryWritable);
        Assert.True(row.DirectoryUntracked);
        Assert.Equal(5_000, row.DirectoryPrepareMs);
        Assert.Equal(9.654, row.DirectoryPrefetchMs);
        Assert.Equal(14, row.Prefetched);
        Assert.Equal(3, row.PrefetchUnused);
        Assert.Equal(12, row.PrefetchAccepted);
        Assert.Equal(37, row.PrefetchCovered);
        Assert.Equal(6, row.PrefetchScopes);
        Assert.Equal(4, row.PrefetchInvalidated);
        Assert.Equal("accept", row.PrefetchStage);
        Assert.Equal(17, row.PrefetchRechecked);
        Assert.Null(row.ListingsRechecked);
        Assert.Null(row.ListingsCovered);
        Assert.Equal(4_987.654, row.UntrackedVerifyMs);
        Assert.Equal(13, row.UntrackedVerified);
        Assert.Equal(1_234.568, row.DirectoryWalkMs);
        Assert.Equal(0, row.DirectoryHooksMs);
        Assert.Equal(0.35, row.DirectoryEncodeMs);
        Assert.Equal(0, row.UntrackedEncodeMs);
        Assert.Equal(15, row.UntrackedEncoded);
        Assert.Equal(11, row.UntrackedCopied);
        var line = JsonSerializer.Serialize(row, ActivityJson.Default.ActivityEntry);
        var text = LogCommand.Format([line], LogFormat.Text).Utf8;
        Assert.Contains("directoryFallback=dirty path", text);
        Assert.Contains("directoryHooksMs=0", text);
        Assert.Contains("directoryPrefetchMs=9.654", text);
        Assert.Contains("prefetchUnused=3", text);
        Assert.Contains("prefetchDetail=scoped change", text);
        Assert.Contains("untrackedCopied=11", text);
        Assert.Contains("untrackedVerifyMs=4987.654", text);
        Assert.Equal(line + "\n", LogCommand.Format([line], LogFormat.JsonLines).Utf8);
    }

    [Theory]
    [InlineData(2, null)]
    [InlineData(2 | 4096, null)]
    [InlineData(2 | 1024, "changed")]
    [InlineData(2 | 1024 | 4096, "scoped change")]
    [InlineData(2 | 1024 | 4096 | 2048, "watch error")]
    [InlineData(2048, "watch error")]
    public void RebuildWalkReportsPrefetchWithoutInventingARestore(int flags, string? detail)
    {
        var row = new ActivityEntry("foreground", "status", 50, "rebuild in progress");
        row.DirectoryWork(new(10_000_000, 9_000_000, Flags: FillFlags.Walk | (FillFlags)flags,
            Prefetched: 8, PrefetchUnused: 3, PrefetchNs: 500_000,
            Query: FillQuery.Present | FillQuery.Matching, Fallback: FillFallback.Rebuild), 50_000_000);
        Assert.Equal("rebuild", row.DirectoryFallback);
        Assert.Null(row.DirectoryRestore);
        Assert.Null(row.DirectoriesReused);
        Assert.Null(row.ChecksReused);
        Assert.Null(row.Preloaded);
        Assert.Null(row.UntrackedCandidates);
        Assert.Equal(detail, row.PrefetchDetail);
        bool measured = (flags & 2) != 0;
        Assert.Equal(measured ? 8 : (int?)null, row.Prefetched);
        Assert.Equal(measured ? 3 : (int?)null, row.PrefetchUnused);
        Assert.Equal(measured ? 0.5 : (double?)null, row.DirectoryPrefetchMs);
        string line = JsonSerializer.Serialize(row, ActivityJson.Default.ActivityEntry);
        Assert.Equal(line + "\n", LogCommand.Format([line], LogFormat.JsonLines).Utf8);
        if (detail == null) Assert.DoesNotContain("prefetchDetail", line);
        else Assert.Contains($"prefetchDetail={detail}", LogCommand.Format([line], LogFormat.Text).Utf8);
    }

    [Fact]
    public void UnmeasuredOrInconsistentStagesDoNotInventWork()
    {
        var work = new FillTiming(1_000_000, 0, FillMode.Restored,
            FillFlags.Prepare | FillFlags.Verify | FillFlags.Hooks | FillFlags.Prefetch | FillFlags.Write,
            PathspecItems: -1, Query: FillQuery.Present, Fallback: (FillFallback)99,
            VerifiedNodes: -1, EncodedNodes: -1, PrepareNs: 1_000, VerifyNs: 1_001,
            HooksNs: ulong.MaxValue, WriteNs: ulong.MaxValue, PrefetchUnused: 1, PrefetchNs: 1_001);
        var row = new ActivityEntry("cache", "directory", 2, "partial fill");
        row.FillTime(work, TimeSpan.FromMilliseconds(1));
        Assert.Equal("restored", row.DirectoryRestore);
        Assert.Equal(0.001, row.DirectoryPrepareMs);
        Assert.Null(row.DirectoryFallback);
        Assert.Null(row.PathspecKind);
        Assert.Null(row.PathspecItems);
        Assert.Null(row.DirectoryWalkMs);
        Assert.Null(row.DirectoryHooksMs);
        Assert.Null(row.DirectoryPrefetchMs);
        Assert.Equal(0, row.Prefetched);
        Assert.Null(row.PrefetchUnused);
        Assert.Null(row.DirectoryEncodeMs);
        Assert.Null(row.UntrackedVerifyMs);
        Assert.Null(row.UntrackedVerified);
        Assert.Null(row.UntrackedEncodeMs);
        Assert.Null(row.UntrackedEncoded);
        Assert.Null(row.UntrackedCopied);
        foreach (var query in new[] { FillQuery.Glob, (FillQuery)0x4001 })
        {
            row = new ActivityEntry("cache", "directory", 2, "partial fill");
            row.FillTime(work with { Query = query }, TimeSpan.FromMilliseconds(1));
            Assert.Null(row.DirectoryQuery);
            Assert.Null(row.DirectoryPrepareMs);
            Assert.NotNull(row.FastGitMs);
        }
    }

    [Fact]
    public void NativeWalkAndAbandonedPublicationKeepOnlyCompletedPhases()
    {
        var native = new ActivityEntry("foreground", "status", 50, "rebuild in progress");
        native.DirectoryWork(new(10_000_000, 9_000_000,
            Flags: FillFlags.Walk | FillFlags.Hooks, Query: FillQuery.Present | FillQuery.Collapsed,
            Fallback: FillFallback.Rebuild, HooksNs: 1_000_000), 50_000_000);
        Assert.Equal("rebuild", native.DirectoryFallback);
        Assert.Equal(9, native.DirectoryWalkMs);
        Assert.Equal(1, native.DirectoryHooksMs);
        Assert.Null(native.DirectoryRestore);
        Assert.Null(native.DirectoryPrepareMs);
        Assert.Null(native.DirectoriesReused);

        var abandoned = new ActivityEntry("foreground", "status", 501, "slow command");
        abandoned.DirectoryWork(new(20_000_000, 5_000_000, FillMode.Cold,
            FillFlags.Prepare | FillFlags.Walk | FillFlags.Write,
            Query: FillQuery.Present | FillQuery.HasUntracked | FillQuery.Writable,
            EncodedNodes: 10, WriteNs: 2_000_000), 501_000_000);
        Assert.Equal(2, abandoned.UntrackedEncodeMs);
        Assert.Equal(10, abandoned.UntrackedEncoded);
        Assert.Equal(0, abandoned.UntrackedCopied);
        Assert.Null(abandoned.DirectoryEncodeMs);
    }

    [Fact]
    public void ScopeObservationsMustBelongToConsistentBatches()
    {
        var work = new FillTiming(22_000_000, 6_000_000, FillMode.Cold,
            FillFlags.Listings | FillFlags.Walk | FillFlags.Prefetch | FillFlags.PrefetchChanged,
            Reused: 128, ReusedChecks: 99, Prefetched: 41, PrefetchUnused: 6,
            Query: FillQuery.Present | FillQuery.Listing, PrefetchCandidates: 49, PrefetchPlanned: 49,
            PrefetchAttempted: 47, PrefetchAccepted: 41, PrefetchSkipped: 0,
            PrefetchExpired: 59, PrefetchCovered: 47, PrefetchScopes: 5, PrefetchInvalidated: 1,
            ListingsCovered: 127, ListingsScopes: 12, ListingsInvalidated: 3, ListingsExpired: 250,
            PrefetchStage: 3, PrefetchRechecked: 8, ListingsRechecked: 160);
        static ActivityEntry Sample(FillTiming value)
        {
            var entry = new ActivityEntry("foreground", "ls-files", 500, "slow command");
            entry.DirectoryWork(value, 500_000_000);
            return entry;
        }
        var row = Sample(work);
        Assert.Equal("borrow", row.PrefetchStage);
        Assert.Equal(59, row.PrefetchExpired);
        Assert.Equal(127, row.ListingsCovered);
        Assert.Equal(12, row.ListingsScopes);
        Assert.Equal(3, row.ListingsInvalidated);
        Assert.Equal(250, row.ListingsExpired);
        Assert.Equal(160, row.ListingsRechecked);
        Assert.Equal(8, row.PrefetchRechecked);
        var overflow = Sample(work with { PrefetchRechecked = -1, ListingsRechecked = -1 });
        Assert.Null(overflow.ListingsRechecked);
        Assert.Null(overflow.PrefetchRechecked);
        Assert.Equal(59, overflow.PrefetchExpired);
        Assert.Equal(250, overflow.ListingsExpired);
        Assert.Null(Sample(work with { PrefetchSkipped = 2 }).PrefetchStage);
        Assert.Null(Sample(work with { PrefetchStage = 1 }).PrefetchStage);
        Assert.Null(Sample(work with { PrefetchStage = 2 }).PrefetchStage);
        foreach (var invalid in new[]
        {
            work with { PrefetchCandidates = 48 }, work with { PrefetchPlanned = 0 },
            work with { PrefetchAttempted = 40 }, work with { PrefetchSkipped = int.MaxValue },
            work with { PrefetchAccepted = 34 }, work with { PrefetchAccepted = 42 },
            work with { PrefetchCovered = 50 }, work with { PrefetchInvalidated = 6 },
            work with { PrefetchExpired = -1 }, work with { PrefetchStage = -1 }
        })
        {
            var sample = Sample(invalid);
            Assert.Null(sample.PrefetchCandidates);
            Assert.Null(sample.PrefetchStage);
            Assert.Null(sample.PrefetchRechecked);
            Assert.Equal(41, sample.Prefetched);
            Assert.Equal(3, sample.ListingsInvalidated);
        }
        row = Sample(work with { ListingsInvalidated = 13 });
        Assert.Null(row.ListingsScopes);
        Assert.Null(row.ListingsRechecked);
        Assert.Equal(128, row.ListingsAvailable);
        Assert.Equal("borrow", row.PrefetchStage);
    }

    [Fact]
    public void RawListingsMeasureOpensIndependentlyOfExactSubtreeHits()
    {
        var row = new ActivityEntry("foreground", "ls-files", 600, "slow command");
        var work = new FillTiming(30_000_000, 20_000_000, FillMode.Cold, FillFlags.Listings | FillFlags.Walk,
            Reused: 9, ReusedChecks: 11, Query: FillQuery.Present | FillQuery.Listing);
        Span<byte> bytes = stackalloc byte[FillTiming.Size];
        work.Write(bytes);
        row.DirectoryWork(FillTiming.Read(bytes), 600_000_000);
        Assert.Equal(0, row.DirectoriesReused);
        Assert.Equal(0, row.ChecksReused);
        var line = JsonSerializer.Serialize(row, ActivityJson.Default.ActivityEntry);
        var text = LogCommand.Format([line], LogFormat.Text).Utf8;
        Assert.Contains("listingsAvailable=9", text);
        Assert.Contains("listingsReused=11", text);
        using var json = JsonDocument.Parse(ActivityReport.Format([line], 1, true).Output);
        var group = json.RootElement.GetProperty("foregroundDirectories")[0];
        Assert.Equal(9, group.GetProperty("listingsAvailable").GetInt32());
        Assert.Equal(11, group.GetProperty("listingsReused").GetInt32());
    }

    [Fact]
    public void ListingProtectionIsReportedSeparatelyFromPrefetch()
    {
        const FillFlags watch = FillFlags.Listings | FillFlags.Walk | FillFlags.ListingsChanged;
        var sample = new FillTiming(30_000_000, 20_000_000, FillMode.Cold,
            watch | FillFlags.PrefetchChanged, Reused: 9, ReusedChecks: 4,
            Query: FillQuery.Present | FillQuery.Listing);
        Span<byte> bytes = stackalloc byte[FillTiming.Size];
        foreach (var (flags, detail) in new (FillFlags, string)[]
        {
            (0, "changed"), (FillFlags.ListingsScoped, "scoped reuse"),
            (FillFlags.ListingsRetry, "retry"), (FillFlags.ListingsScoped | FillFlags.ListingsRetry, "scoped reuse and retry")
        })
        {
            var row = new ActivityEntry("foreground", "ls-files", 600, "slow command");
            (sample with { Flags = sample.Flags | flags }).Write(bytes);
            row.DirectoryWork(FillTiming.Read(bytes), 600_000_000);
            Assert.Equal("changed", row.PrefetchDetail);
            Assert.Equal(detail, row.ListingsDetail);
            var line = JsonSerializer.Serialize(row, ActivityJson.Default.ActivityEntry);
            Assert.Contains($"listingsDetail={detail}", LogCommand.Format([line], LogFormat.Text).Utf8);
            using var json = JsonDocument.Parse(ActivityReport.Format([line], 1, true).Output);
            var group = json.RootElement.GetProperty("foregroundDirectories")[0];
            Assert.Equal(detail, group.GetProperty("listingsDetail").GetString());
        }
        var unprotected = new ActivityEntry("foreground", "ls-files", 600, "slow command");
        unprotected.DirectoryWork(sample with { Flags = watch | FillFlags.ListingsScoped, ReusedChecks = 0 }, 600_000_000);
        Assert.Equal("changed", unprotected.ListingsDetail);
    }

    [Fact]
    public void APartialFillCanRecheckEverythingOrSkipOnlySomeSubtrees()
    {
        var timing = new FillTiming(1_000_000, 800_000, FillMode.Partial,
            PathspecItems: 2, Checked: 3, Reused: 7, ReusedChecks: 4);
        var row = new ActivityEntry("cache", "directory", 2, "partial fill");
        row.FillTime(timing, TimeSpan.FromMilliseconds(1));
        var line = JsonSerializer.Serialize(row, ActivityJson.Default.ActivityEntry);
        var text = LogCommand.Format([line], LogFormat.Text).Utf8;
        Assert.Contains("directoryRestore=partial", text);
        Assert.Contains("pathspecItems=2", text);
        Assert.Contains("directoriesVisited=3", text);
        Assert.Contains("directoriesReused=7", text);
        Assert.Contains("checksReused=4", text);

        row = new ActivityEntry("cache", "directory", 2, "partial fill");
        row.FillTime(new(1_000_000, 800_000, FillMode.Untracked, FillFlags.Prefetch,
            Checked: 58), TimeSpan.FromMilliseconds(1));
        Assert.Equal("untracked", row.DirectoryRestore);
        Assert.Equal(0, row.DirectoriesReused);
        Assert.Equal(0, row.Prefetched);
        Assert.Null(row.UntrackedHits);
    }

    [Fact]
    public void UnknownScopeOrBadCountersDoNotInventWorkOrLoseTimings()
    {
        var row = new ActivityEntry("reject", "tracked", 2, "tracked data rejected");
        row.FillTime(new(1_000_000, 0, FillMode.Serial, PathspecItems: -1,
            Checked: 1, Reused: 2), TimeSpan.FromMilliseconds(1));
        Assert.Null(row.PathspecItems);
        Assert.Equal("serial", row.TrackedMode);
        Assert.Equal(2, row.TrackedHits);
        Assert.Equal(0, row.GitMs);
        foreach (var work in new FillTiming[] { new(1, 0), new(1, 0, (FillMode)999),
            new(1, 0, FillMode.Cold), new(1, 0, FillMode.Direct, Checked: -1) })
        {
            row = new ActivityEntry("cache", "tracked", 1, "cold fill");
            row.FillTime(work, TimeSpan.FromMilliseconds(1));
            Assert.Null(row.TrackedMode);
            Assert.Null(row.TrackedHits);
            Assert.Null(row.TrackedChecked);
            Assert.NotNull(row.FastGitMs);
        }
    }

    [Fact]
    public void LogReadersRejectNonNumericCountsAndUnrecognizedModeNames()
    {
        const string line = """
            {"kind":"cache","command":"tracked","reason":"partial fill",
             "trackedMode":"private-path","trackedHits":-1,"trackedChecked":11,"trackedSkipped":-1,
             "trackedVerifySkipped":-1,
             "pathspecItems":["private"],"directoryRestore":"private","checksReused":4294967296,
             "preloaded":"private","untrackedNodes":1.5,"prefetched":null,"prefetchDetail":"private","listingsDetail":"private"}
            """;
        foreach (var format in new[] { LogFormat.Text, LogFormat.Json, LogFormat.JsonLines })
        {
            var output = LogCommand.Format([line], format).Utf8;
            Assert.Contains("trackedChecked", output);
            Assert.DoesNotContain("private", output);
            Assert.DoesNotContain("trackedHits", output);
            Assert.DoesNotContain("trackedSkipped", output);
            Assert.DoesNotContain("trackedVerifySkipped", output);
            Assert.DoesNotContain("checksReused", output);
            Assert.DoesNotContain("untrackedNodes", output);
            Assert.DoesNotContain("prefetched", output);
        }
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(4_999, 4_999)]
    [InlineData(5_000, 0)]
    [InlineData(5_001, 5_000)]
    [InlineData(1_000_000, 15_001)]
    public void RoundedBoundariesBalanceForNativeAndAcceleratedWork(long clientNs, long gitNs)
    {
        var row = new ActivityEntry("cache", "directory", 1.04, "partial fill");
        row.FillTime(new((ulong)clientNs, (ulong)gitNs), TimeSpan.FromMilliseconds(1));
        var json = JsonSerializer.SerializeToElement(row, ActivityJson.Default.ActivityEntry);
        if (clientNs == 0)
            Assert.False(json.TryGetProperty("gitMs", out _));
        else
            Assert.NotNull(LogCommand.ReadFillTiming(json, 1.04m));
    }

    [Fact]
    public void BadClientClocksLeaveTheOriginalEventUntouched()
    {
        foreach (var timing in new FillTiming[] { new(2, 3), new(1_000_001, 1), new(ulong.MaxValue, 0) })
        {
            var row = new ActivityEntry("reject", "tracked", 2, "index unavailable");
            row.FillTime(timing, TimeSpan.FromMilliseconds(1));
            var json = JsonSerializer.SerializeToElement(row, ActivityJson.Default.ActivityEntry);
            Assert.Equal(2, json.GetProperty("elapsedMs").GetInt32());
            Assert.False(json.TryGetProperty("gitMs", out _));
            Assert.False(json.TryGetProperty("fastGitMs", out _));
        }
    }

    [Fact]
    public void SlowBeginIsServiceOnlyAndDoesNotBecomeAFill()
    {
        var row = new ActivityEntry("cache", "tracked", 762.27, "slow request");
        row.RequestTime();
        var json = JsonSerializer.SerializeToElement(row, ActivityJson.Default.ActivityEntry);
        Assert.Equal(0, json.GetProperty("gitMs").GetInt32());
        Assert.Equal(762.27m, json.GetProperty("fastGitMs").GetDecimal());
        Assert.False(json.TryGetProperty("fastGitPublishMs", out _));
    }
}
