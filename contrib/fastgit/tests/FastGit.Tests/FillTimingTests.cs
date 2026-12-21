using System.Text.Json;

namespace FastGit;

public sealed class FillTimingTests
{
    [Fact]
    public void PublishPrefixIsIndependentOfTheTwoBinarySections()
    {
        // Durations above 4 s must survive the DLL / daemon boundary.
        var timing = new FillTiming(48_000_000_000, 40_123_456_789);
        Span<byte> bytes = stackalloc byte[FillTiming.Size + 16];
        bytes.Fill(0xa5);
        timing.Write(bytes);
        Assert.Equal(timing, FillTiming.Read(bytes));
        Assert.Equal(16, FillTiming.Size);
        Assert.True(bytes[FillTiming.Size..].IndexOfAnyExcept((byte)0xa5) < 0);

        var row = new ActivityEntry("cache", "tracked", 48_443.54, "cold fill");
        row.FillTime(timing, TimeSpan.FromMilliseconds(48_300.005));
        var json = JsonSerializer.SerializeToElement(row, ActivityJson.Default.ActivityEntry);
        Assert.Equal(40_123.46m, json.GetProperty("gitMs").GetDecimal());
        Assert.Equal(7_876.54m, json.GetProperty("fastGitClientMs").GetDecimal());
        Assert.Equal(8_320.08m, json.GetProperty("fastGitMs").GetDecimal());
        Assert.NotNull(LogCommand.ReadFillTiming(json, 48_443.54m));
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
