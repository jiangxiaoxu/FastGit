using System.Text;
using System.Text.Json;

namespace FastGit;

public sealed class StatsDisplayTests
{
    private static Result Display(string payload, params string[] options) =>
        StatsDisplay.Format(["stats", .. options], Encoding.UTF8.GetBytes(payload), null);

    [Fact]
    public void UnknownOldImageIsNotLabeledWithTheClientVersion()
    {
        const string old = """
            {"running":true,"pid":42,"root":"Z:\\repo","hits":0,"misses":0}
            """;
        using var doc = JsonDocument.Parse(Display(old, "--json").Output);
        var summary = doc.RootElement;
        Assert.Equal(Program.Version, summary.GetProperty("clientVersion").GetString());
        Assert.Equal(JsonValueKind.Null, summary.GetProperty("daemonVersion").ValueKind);
        Assert.Equal(@"Z:\repo", summary.GetProperty("root").GetString());
        Assert.False(summary.TryGetProperty("processorAffinity", out _));
        Assert.Contains("daemon unknown (PID 42)", Display(old).Utf8);
        Assert.DoesNotContain("Idle cache", Display(old, "--full").Utf8);
        Assert.DoesNotContain("Reply cache", Display(old, "--full").Utf8);
        Assert.DoesNotContain("USN scope", Display(old, "--full").Utf8);
    }

    [Fact]
    public void RetainedHistoryIsASubsetOfVerifiedDeletes()
    {
        const string payload = """
            {"running":true,"pid":42,"recoveredDeletes":8,
             "recoveredDeletesFromMemory":4}
            """;
        Assert.Contains("late final deletes 8   from retained history 4",
            Display(payload, "--full").Utf8);
        Assert.DoesNotContain("recoveredDeletes", Display(payload, "--json").Utf8);
    }

    [Theory]
    [InlineData(7)]
    [InlineData(0)]
    public void JournalScopeCountersOnlyAppearInFullStats(int parents)
    {
        string payload = $$"""
            {"running":true,"pid":42,"cachedOutsideParents":{{parents}},
             "outsideParentHits":19,"transientDirectories":3}
            """;
        string full = Display(payload, "--full").Utf8;
        Assert.Contains($"cached outside parents {parents}   cache hits 19   " +
            "verified transient directories 3", full);
        Assert.DoesNotContain("NTFS unlinks", full);
        using var details = JsonDocument.Parse(Display(payload, "--full", "--json").Output);
        Assert.False(details.RootElement.TryGetProperty("ntfsUnlinks", out _));
        Assert.DoesNotContain("USN scope", Display(payload).Utf8);
        using var doc = JsonDocument.Parse(Display(payload, "--json").Output);
        Assert.False(doc.RootElement.TryGetProperty("cachedOutsideParents", out _));
        Assert.False(doc.RootElement.TryGetProperty("outsideParentHits", out _));
        Assert.False(doc.RootElement.TryGetProperty("transientDirectories", out _));
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(long.MaxValue)]
    public void NtfsUnlinksOnlyAppearInFullStats(long unlinks)
    {
        string payload = $$"""
            {"running":true,"pid":42,"ntfsUnlinks":{{unlinks}}}
            """;
        string text = Display(payload, "--full").Utf8;
        Assert.Matches($@"NTFS unlinks +verified {unlinks:N0}\n", text);
        Assert.DoesNotContain("USN pages", text);
        Assert.DoesNotContain("NTFS unlinks", Display(payload).Utf8);
        using var full = JsonDocument.Parse(Display(payload, "--full", "--json").Output);
        Assert.Equal(unlinks, full.RootElement.GetProperty("ntfsUnlinks").GetInt64());
        Assert.False(full.RootElement.TryGetProperty("ntfsUnlinksFromHistory", out _));
        Assert.False(full.RootElement.TryGetProperty("journalPagesPrefetched", out _));
        Assert.False(full.RootElement.TryGetProperty("journalPagesReused", out _));
        using var summary = JsonDocument.Parse(Display(payload, "--json").Output);
        Assert.False(summary.RootElement.TryGetProperty("ntfsUnlinks", out _));
    }

    [Theory]
    [InlineData(11L, 3L, 7L, 4L)]
    [InlineData(0L, 0L, 0L, 0L)]
    [InlineData(long.MinValue, long.MinValue, long.MinValue, long.MinValue)]
    [InlineData(long.MaxValue, long.MaxValue, long.MaxValue, long.MaxValue)]
    public void JournalHistoryAndPageCountersOnlyAppearInFullStats(
        long unlinks, long history, long prefetched, long reused)
    {
        string payload = FormattableString.Invariant($$"""
            {"running":true,"pid":42,"ntfsUnlinks":{{unlinks}},
             "ntfsUnlinksFromHistory":{{history}},"journalPagesPrefetched":{{prefetched}},
             "journalPagesReused":{{reused}}}
            """);
        string text = Display(payload, "--full").Utf8;
        Assert.Contains($"verified {unlinks:N0}   from history {history:N0}", text);
        Assert.Contains($"prefetched {prefetched:N0}   reused {reused:N0}", text);
        string brief = Display(payload).Utf8;
        Assert.DoesNotContain("NTFS unlinks", brief);
        Assert.DoesNotContain("USN pages", brief);
        using var full = JsonDocument.Parse(Display(payload, "--full", "--json").Output);
        Assert.Equal(unlinks, full.RootElement.GetProperty("ntfsUnlinks").GetInt64());
        Assert.Equal(history, full.RootElement.GetProperty("ntfsUnlinksFromHistory").GetInt64());
        Assert.Equal(prefetched, full.RootElement.GetProperty("journalPagesPrefetched").GetInt64());
        Assert.Equal(reused, full.RootElement.GetProperty("journalPagesReused").GetInt64());
        using var summary = JsonDocument.Parse(Display(payload, "--json").Output);
        Assert.False(summary.RootElement.TryGetProperty("ntfsUnlinksFromHistory", out _));
        Assert.False(summary.RootElement.TryGetProperty("journalPagesPrefetched", out _));
        Assert.False(summary.RootElement.TryGetProperty("journalPagesReused", out _));
    }

    [Theory]
    [InlineData("renewalBlocker", "renewalDetail", "Renewal detail", "Expiry detail")]
    [InlineData("lastRenewalBlocker", "lastRenewalDetail", "Expiry detail", "Renewal detail")]
    public void RenewalDetailsOnlyAppearInFullStats(string blocker, string detail,
        string label, string other)
    {
        string payload = $$"""
            {"running":true,"pid":42,"{{blocker}}":"lfs","{{detail}}":"temporary name"}
            """;
        string full = Display(payload, "--full").Utf8;
        Assert.Matches($@"{label} +temporary name\n", full);
        Assert.DoesNotContain(other, full);
        using var doc = JsonDocument.Parse(Display(payload, "--full", "--json").Output);
        Assert.Equal("temporary name", doc.RootElement.GetProperty(detail).GetString());
        Assert.DoesNotContain("temporary name", Display(payload).Utf8);
        Assert.DoesNotContain("temporary name", Display(payload, "--json").Utf8);
    }

    [Fact]
    public void RenewalDetailsMustMatchTheCorrespondingBlocker()
    {
        const string payload = """
            {"running":true,"pid":42,"renewalBlocker":"index","renewalDetail":"temporary name",
             "lastRenewalBlocker":"lfs","lastRenewalDetail":"temporary name: private"}
            """;
        Assert.DoesNotContain("temporary name", Display(payload, "--full").Utf8);
        Assert.DoesNotContain("temporary name", Display(payload, "--full", "--json").Utf8);
    }

    [Fact]
    public void ReplyCapacityIsReportedOnlyInFullStats()
    {
        const string payload = """
            {"running":true,"pid":42,"cachedReplies":9,
             "cachedReplyBytes":1048576,"replyEvictions":3}
            """;
        var full = Display(payload, "--full").Utf8;
        Assert.Contains("Reply cache", full);
        Assert.Contains("9 entries", full);
        Assert.Contains("capacity evictions 3", full);
        Assert.DoesNotContain("Reply cache", Display(payload).Utf8);
        Assert.DoesNotContain("cachedReplies", Display(payload, "--json").Utf8);
    }

    [Theory]
    [InlineData(1800000, "timeout 00:30:00   evictions 1")]
    [InlineData(0, "eviction disabled")]
    public void IdleCacheDetailsStayOutOfTheSummary(int delay, string label)
    {
        string payload = $$"""
            {"running":true,"pid":42,"idleTimeoutMs":{{delay}},"idleEvictions":1}
            """;
        Assert.Contains(label, Display(payload, "--full").Utf8);
        Assert.DoesNotContain("Idle cache", Display(payload).Utf8);
        Assert.DoesNotContain("idle", Display(payload, "--json").Utf8);
    }

    [Fact]
    public void SummaryPreservesCountersAndShowsOnlyApplicableReasons()
    {
        const string newer = """
            {"running":true,"pid":43,"daemonVersion":"9.2.3","root":"Z:\\工作树",
             "clientVersion":"stale","lastGap":null,"lastFallback":"snapshot expired",
             "hits":9223372036854775807,"futureCounter":100}
            """;
        using var doc = JsonDocument.Parse(Display(newer, "--json").Output);
        var summary = doc.RootElement;
        Assert.Equal(Program.Version, summary.GetProperty("clientVersion").GetString());
        Assert.Equal("9.2.3", summary.GetProperty("daemonVersion").GetString());
        Assert.Equal(long.MaxValue, summary.GetProperty("hits").GetInt64());
        Assert.False(summary.TryGetProperty("lastGap", out _));
        Assert.Equal("snapshot expired", summary.GetProperty("lastFallback").GetString());
        Assert.False(summary.TryGetProperty("futureCounter", out _));
        var full = Display(newer, "--full", "--json");
        Assert.Contains("工作树", full.Utf8);
        Assert.DoesNotContain('\r', full.Utf8);
        Assert.EndsWith("}\n", full.Utf8);
        using var detail = JsonDocument.Parse(full.Output);
        Assert.Equal(100, detail.RootElement.GetProperty("futureCounter").GetInt32());
        Assert.Equal(JsonValueKind.Null, detail.RootElement.GetProperty("lastGap").ValueKind);
        Assert.Single(detail.RootElement.EnumerateObject(), p => p.Name == "clientVersion");
        Assert.Contains("will reload the daemon", Display(newer).Utf8);
    }

    [Theory]
    [InlineData("true", "yes")]
    [InlineData("false", "no")]
    [InlineData("null", "unknown")]
    public void DetailedTextDistinguishesUnknownEfficiency(string value, string label)
    {
        var detail = Display($$"""
            {"running":true,"pid":43,"processorAffinity":"0xFF",
             "priorityClass":"Normal","efficiencyCoresOnly":{{value}}}
            """, "--full");
        Assert.Equal(0, detail.Code);
        Assert.Contains("mask 0xFF", detail.Utf8);
        Assert.Matches($@"E-cores only +{label}\n", detail.Utf8);
        Assert.DoesNotContain('\r', detail.Utf8);
        Assert.EndsWith("\n", detail.Utf8);
    }

    [Theory]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("""{"running":true}""")]
    [InlineData("""{"running":true,"pid":0}""")]
    [InlineData("""{"running":true,"pid":43,"daemonVersion":"\ud800"}""")]
    public void InvalidReplyDoesNotDescribeAStoppedService(string payload)
    {
        var error = Display(payload, "--json");
        Assert.Equal(128, error.Code);
        Assert.Empty(error.Output);
        Assert.NotEmpty(error.Error);
    }
}
