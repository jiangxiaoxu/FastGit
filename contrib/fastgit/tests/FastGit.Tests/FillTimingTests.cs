using System.Text.Json;

namespace FastGit;

public sealed class FillTimingTests
{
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
        Assert.Equal(56, FillTiming.Size);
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
        System.Runtime.InteropServices.MemoryMarshal.AsBytes(words).CopyTo(bytes[16..]);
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
        Assert.False(json.TryGetProperty("trackedChecked", out _));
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
             "trackedMode":"private-path","trackedHits":-1,"trackedChecked":11,
             "pathspecItems":["private"],"directoryRestore":"private","checksReused":4294967296,
             "preloaded":"private","untrackedNodes":1.5,"prefetched":null}
            """;
        foreach (var format in new[] { LogFormat.Text, LogFormat.Json, LogFormat.JsonLines })
        {
            var output = LogCommand.Format([line], format).Utf8;
            Assert.Contains("trackedChecked", output);
            Assert.DoesNotContain("private", output);
            Assert.DoesNotContain("trackedHits", output);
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
