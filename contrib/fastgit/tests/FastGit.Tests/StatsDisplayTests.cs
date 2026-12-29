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
        Assert.DoesNotContain("session", Display(old).Utf8);
        using var full = JsonDocument.Parse(Display(old, "--full", "--json").Output);
        Assert.False(full.RootElement.TryGetProperty("sessionId", out _));
        Assert.DoesNotContain("Idle cache", Display(old, "--full").Utf8);
        Assert.DoesNotContain("Index cache", Display(old, "--full").Utf8);
        Assert.DoesNotContain("USN scope", Display(old, "--full").Utf8);
        Assert.DoesNotContain("Rebuild", Display(old, "--wait", "--full").Utf8);
    }

    [Fact]
    public void ClientSessionComesOnlyFromTheLocalProcess()
    {
        int daemon = Service.SessionId == 0 ? 1 : 0;
        string payload = $$"""
            {"running":true,"pid":42,"sessionId":{{daemon}},"clientSessionId":{{daemon}}}
            """;
        using var summary = JsonDocument.Parse(Display(payload, "--json").Output);
        using var full = JsonDocument.Parse(Display(payload, "--full", "--json").Output);
        Assert.False(summary.RootElement.TryGetProperty("clientSessionId", out _));
        Assert.Equal(daemon, full.RootElement.GetProperty("sessionId").GetInt32());
        if (Service.SessionId is { } session)
        {
            var field = Assert.Single(full.RootElement.EnumerateObject(), f => f.Name == "clientSessionId");
            Assert.Equal(session, field.Value.GetInt32());
            Assert.Contains($"session {daemon}   client session {session}", Display(payload).Utf8);
            Assert.DoesNotContain("client session", Display($$"""
                {"running":true,"pid":42,"sessionId":{{session}}}
                """).Utf8);
        }
        else
            Assert.False(full.RootElement.TryGetProperty("clientSessionId", out _));
    }

    [Fact]
    public void RunningSessionZeroAppearsInTextAndDetailedJson()
    {
        const string payload = """{"running":true,"pid":42,"sessionId":0}""";
        Assert.Contains("(PID 42)   session 0", Display(payload).Utf8);
        Assert.Contains("(PID 42)   session 0", Display(payload, "--full").Utf8);
        using var summary = JsonDocument.Parse(Display(payload, "--json").Output);
        using var details = JsonDocument.Parse(Display(payload, "--full", "--json").Output);
        Assert.False(summary.RootElement.TryGetProperty("sessionId", out _));
        Assert.Equal(0, details.RootElement.GetProperty("sessionId").GetInt32());
        const string invalid = """{"running":true,"pid":42,"sessionId":-1}""";
        Assert.DoesNotContain("session", Display(invalid).Utf8);
        Assert.DoesNotContain("sessionId", Display(invalid, "--full", "--json").Utf8);
    }

    [Fact]
    public void RebuildDiagnosticsOnlyAppearInFullStats()
    {
        const string payload = """
            {"running":true,"pid":42,"rebuilding":true,"rebuildPid":78,
             "rebuildsStarted":4,"rebuildsCompleted":2,"rebuildsFailed":1,
             "rebuildBypasses":8,"lastRebuildMs":12.5}
            """;
        string full = Display(payload, "--full").Utf8;
        Assert.Contains($"in progress   PID 78   last {12.5:F2} ms", full);
        Assert.Contains("started 4   completed 2   failed 1   bypasses 8", full);
        Assert.DoesNotContain("Rebuild", Display(payload).Utf8);
        using var summary = JsonDocument.Parse(Display(payload, "--json").Output);
        using var details = JsonDocument.Parse(Display(payload, "--full", "--json").Output);
        foreach (string key in new[] { "rebuilding", "rebuildPid", "rebuildsStarted",
            "rebuildsCompleted", "rebuildsFailed", "rebuildBypasses", "lastRebuildMs" })
        {
            Assert.False(summary.RootElement.TryGetProperty(key, out _));
            Assert.True(details.RootElement.TryGetProperty(key, out _));
        }
    }

    [Fact]
    public void IdleStatsDoNotInventAWorkerOrDuration()
    {
        const string payload = """
            {"running":true,"pid":42,"rebuilding":false,"rebuildPid":null,
             "lastRebuildMs":null,"rebuildsStarted":0,"rebuildsCompleted":0,
             "rebuildsFailed":0,"rebuildBypasses":0}
            """;
        string full = Display(payload, "--wait", "--full").Utf8;
        Assert.Matches(@"Rebuild +idle\n", full);
        Assert.Contains("started 0   completed 0   failed 0   bypasses 0", full);
    }

    [Fact]
    public void DeferredProbesAreDistinctFromMonitoringGaps()
    {
        const string payload = """
            {"running":true,"pid":42,"deferredProbes":3,"overflows":1,
             "lastGap":"USN time limit","lastGapPhase":"prefetch"}
            """;
        string full = Display(payload, "--full").Utf8;
        Assert.Matches(@"Deferred probes +3\n", full);
        Assert.Matches(@"Gap phase +prefetch\n", full);
        using var summary = JsonDocument.Parse(Display(payload, "--json").Output);
        Assert.Equal(1, summary.RootElement.GetProperty("overflows").GetInt32());
        Assert.False(summary.RootElement.TryGetProperty("deferredProbes", out _));
        Assert.False(summary.RootElement.TryGetProperty("lastGapPhase", out _));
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
    [InlineData("renewalBlocker", "renewalDetail")]
    [InlineData("lastRenewalBlocker", "lastRenewalDetail")]
    public void LegacyRenewalDetailsOnlyAppearInFullJson(string blocker, string detail)
    {
        string payload = $$"""
            {"running":true,"pid":42,"{{blocker}}":"lfs","{{detail}}":"temporary name"}
            """;
        Assert.DoesNotContain("temporary name", Display(payload, "--full").Utf8);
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
    public void DataCountersAndDirectoryCapacityOnlyAppearInFullStats()
    {
        const string payload = """
            {"running":true,"pid":42,"hits":9,"misses":4,"trackedHits":3,
             "trackedMisses":1,"trackedPublishes":2,"cleanEntries":7,
             "directoryHits":5,"directoryMisses":2,"directoryRefreshes":3,
             "directoryPublishes":1,"directoryViews":4,"directoryBytes":1048576,
             "indexHits":1,"indexMisses":1,"indexEntries":8,"rejectedPublishes":2}
            """;
        var full = Display(payload, "--full").Utf8;
        Assert.Contains("hits 3   misses 1   publishes 2   clean entries 7", full);
        Assert.Contains("hits 5 (3 partial)   misses 2   publishes 1", full);
        Assert.Contains($"4 views   {1.0:N1} MiB", full);
        Assert.Contains("hits 1   misses 1   entries 8", full);
        Assert.Contains("rejected 2", full);
        Assert.DoesNotContain("forwarded", full);
        Assert.DoesNotContain("Scans", full);
        var brief = Display(payload).Utf8;
        Assert.Contains("hits 9   misses 4", brief);
        Assert.DoesNotContain("Directory data", brief);
        using var details = JsonDocument.Parse(Display(payload, "--full", "--json").Output);
        using var summary = JsonDocument.Parse(Display(payload, "--json").Output);
        foreach (var field in details.RootElement.EnumerateObject())
        {
            if (field.Name is "running" or "pid" or "hits" or "misses" or
                "clientVersion" or "daemonVersion") continue;
            Assert.False(summary.RootElement.TryGetProperty(field.Name, out _));
        }
        Assert.Equal(3, details.RootElement.GetProperty("directoryRefreshes").GetInt32());
        Assert.Equal(1048576, details.RootElement.GetProperty("directoryBytes").GetInt64());
        Assert.Contains("4 views   128 B",
            Display(payload.Replace("1048576", "128"), "--full").Utf8);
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
             "clientVersion":"stale","lastGap":"USN missing parent",
             "hits":9223372036854775807,"futureCounter":100}
            """;
        using var doc = JsonDocument.Parse(Display(newer, "--json").Output);
        var summary = doc.RootElement;
        Assert.Equal(Program.Version, summary.GetProperty("clientVersion").GetString());
        Assert.Equal("9.2.3", summary.GetProperty("daemonVersion").GetString());
        Assert.Equal(long.MaxValue, summary.GetProperty("hits").GetInt64());
        Assert.Equal("USN missing parent", summary.GetProperty("lastGap").GetString());
        Assert.False(summary.TryGetProperty("futureCounter", out _));
        var full = Display(newer, "--full", "--json");
        Assert.Contains("工作树", full.Utf8);
        Assert.DoesNotContain('\r', full.Utf8);
        Assert.EndsWith("}\n", full.Utf8);
        using var detail = JsonDocument.Parse(full.Output);
        Assert.Equal(100, detail.RootElement.GetProperty("futureCounter").GetInt32());
        Assert.Equal("USN missing parent", detail.RootElement.GetProperty("lastGap").GetString());
        Assert.Single(detail.RootElement.EnumerateObject(), p => p.Name == "clientVersion");
        Assert.Contains("will reload the daemon", Display(newer).Utf8);
    }

    [Fact]
    public void SummaryOmitsEmptyGapAndOldCommandRouting()
    {
        const string payload = """
            {"running":true,"pid":42,"lastGap":null,"lastFallback":"snapshot expired",
             "forwarded":3,"fullScans":7,"incrementalScans":2,"cachedReplies":9}
            """;
        using var brief = JsonDocument.Parse(Display(payload, "--json").Output);
        using var full = JsonDocument.Parse(Display(payload, "--full", "--json").Output);
        foreach (string name in new[] { "lastGap", "lastFallback", "forwarded",
            "fullScans", "incrementalScans", "cachedReplies" })
        {
            Assert.False(brief.RootElement.TryGetProperty(name, out _));
            Assert.True(full.RootElement.TryGetProperty(name, out _));
        }
        Assert.Equal(JsonValueKind.Null, full.RootElement.GetProperty("lastGap").ValueKind);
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
