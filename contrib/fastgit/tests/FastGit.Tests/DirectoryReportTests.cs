using System.Text.Json;

namespace FastGit;

public sealed class DirectoryReportTests
{
	[Fact]
	public void PrefetchChangesAndWatchErrorsKeepSeparateUsageTotals()
	{
		const string prefix = """{"kind":"foreground","command":"ls-files","directoryQuery":"ls-files","directoryFallback":"rebuild",""";
		string[] lines =
		[
			prefix + """ "prefetchDetail":"changed","prefetched":8,"prefetchUnused":8}""",
			prefix + """ "prefetchDetail":"scoped change","prefetched":8,"prefetchUnused":3}""",
			prefix + """ "prefetchDetail":"watch error"}""",
			prefix + """ "prefetched":8,"prefetchUnused":0}""",
			prefix + """ "prefetchDetail":"private"}"""
		];
		using var doc = JsonDocument.Parse(ActivityReport.Format(lines, 100, true).Output);
		var groups = doc.RootElement.GetProperty("foregroundDirectories");
		Assert.Equal(4, groups.GetArrayLength());
		Assert.Equal(JsonValueKind.Null, groups[0].GetProperty("prefetchDetail").ValueKind);
		Assert.Equal(2, groups[0].GetProperty("samples").GetInt32());
		Assert.Equal(8, groups[0].GetProperty("prefetchUsed").GetInt32());
		Assert.Equal("changed", groups[1].GetProperty("prefetchDetail").GetString());
		Assert.Equal(0, groups[1].GetProperty("prefetchUsed").GetInt32());
		Assert.Equal("scoped change", groups[2].GetProperty("prefetchDetail").GetString());
		Assert.Equal(5, groups[2].GetProperty("prefetchUsed").GetInt32());
		Assert.Equal("watch error", groups[3].GetProperty("prefetchDetail").GetString());
		Assert.Equal(JsonValueKind.Null, groups[3].GetProperty("prefetchUnused").ValueKind);
		string text = ActivityReport.Format(lines, 100, false).Utf8;
		Assert.DoesNotContain("private", text);
		Assert.Contains("prefetch used 5/8  prefetch scoped change", text);
		Assert.Contains("prefetch watch error", text);
	}

	[Fact]
	public void CountsPrefetchUseAndCopiedNodesOnlyWithMatchingTotals()
	{
		const string prefix = """{"kind":"foreground","command":"ls-files","directoryQuery":"ls-files","elapsedMs":600,""";
		string[] lines =
		[
			prefix + """
			"directoryPrepareMs":10,"directoryPrefetchMs":2,"prefetched":10,"prefetchUnused":4,
			"untrackedEncoded":15,"untrackedCopied":9}
			""",
			prefix + """ "directoryPrefetchMs":0,"prefetched":9,"prefetchUnused":0,"untrackedEncoded":0,"untrackedCopied":0}""",
			prefix + """ "prefetched":44,"prefetchUsed":1000,"untrackedEncoded":1,"untrackedCopied":2}""",
			prefix + """ "prefetched":7,"prefetchUnused":9,"untrackedCopied":3}""",
			prefix + """ "directoryDisplay":"all","prefetched":4,"prefetchUsed":4,"untrackedEncoded":4}"""
		];
		using var doc = JsonDocument.Parse(ActivityReport.Format(lines, 100, true).Output);
		var groups = doc.RootElement.GetProperty("foregroundDirectories");
		var hot = groups[0];
		Assert.Equal(10, hot.GetProperty("directoryPrepare").GetProperty("p95Ms").GetDecimal());
		var prefetch = hot.GetProperty("directoryPrefetch");
		Assert.Equal(2, prefetch.GetProperty("timed").GetInt32());
		Assert.Equal(1, prefetch.GetProperty("medianMs").GetDecimal());
		Assert.Equal(15, hot.GetProperty("prefetchUsed").GetInt32());
		Assert.Equal(4, hot.GetProperty("prefetchUnused").GetInt32());
		Assert.Equal(16, hot.GetProperty("untrackedEncoded").GetInt32());
		Assert.Equal(9, hot.GetProperty("untrackedCopied").GetInt32());
		foreach (string field in new[] { "prefetchUsed", "prefetchUnused", "untrackedCopied" })
			Assert.Equal(JsonValueKind.Null, groups[1].GetProperty(field).ValueKind);
		string text = ActivityReport.Format(lines, 100, false).Utf8;
		Assert.Contains("prefetch (within prepare)", text);
		Assert.Contains("encoded 16  copied 9  prefetch used 15/19", text);
	}

	[Fact]
	public void MeasuresOnlyClassifiedForegroundQueriesAndKeepsNestedTimersSeparate()
	{
		string[] lines =
		[
			"""
			{"kind":"foreground","command":"status","version":"0.5.29","elapsedMs":20000,
			 "directoryHit":false,"directoriesVisited":100}
			""",
			"""
			{"kind":"cache","command":"directory","version":"0.5.30","reason":"cold fill","workerPid":12,
			 "directoryQuery":"status","directoryWalkMs":8000,"elapsedMs":9000}
			""",
			"""
			{"kind":"foreground","command":"status","version":"0.5.30","elapsedMs":501,
			 "directoryQuery":"status","directoryDisplay":"normal","directoryFallback":"dirty path",
			 "pathspecKind":"glob","directoryRestore":"partial","directoryPrefix":false,
			 "directoryWritable":true,"directoryUntracked":true,"directoryWalkMs":100,
			 "directoryPrepareMs":40,"untrackedVerifyMs":37.5,"directoryHooksMs":10,
			 "directoryEncodeMs":50,"untrackedEncodeMs":45,"directoriesVisited":1,"directoriesReused":20,
			 "untrackedVerified":70,"untrackedEncoded":75}
			""",
			"""
			{"kind":"foreground","command":"status","version":"0.5.30","elapsedMs":701,
			 "directoryQuery":"status","directoryDisplay":"normal","directoryFallback":"dirty path",
			 "pathspecKind":"glob","directoryRestore":"partial","directoryPrefix":false,
			 "directoryWritable":true,"directoryUntracked":true,"directoryWalkMs":0,
			 "directoryPrepareMs":-1,"directoryEncodeMs":"private","directoriesVisited":0,
			 "directoriesReused":2,"untrackedVerified":2147483648}
			""",
			"""
			{"kind":"foreground","command":"ls-files","version":"0.5.30","elapsedMs":502,
			 "directoryQuery":"ls-files","directoryFallback":"pathspec","pathspecKind":"exclude",
			 "directoryRestore":"scope","directoryPrefix":"private","directoryDisplay":"private"}
			""",
			"""{"kind":"foreground","command":"status","version":"0.5.30","directoryQuery":"private"}""",
			"""{"kind":"foreground","command":"status","version":"0.5.30","directoryQuery":"status","directoryDisplay":"\ud800"}"""
		];
		var json = ActivityReport.Format(lines, 100, true).Utf8;
		Assert.DoesNotContain("private", json);
		using var doc = JsonDocument.Parse(json);
		var report = doc.RootElement;
		Assert.True(report.GetProperty("mixedVersions").GetBoolean());
		Assert.Equal(5, report.GetProperty("foregroundEvents").GetInt32());
		Assert.Equal(1, report.GetProperty("workerFills").GetInt32());
		var groups = report.GetProperty("foregroundDirectories");
		Assert.Equal(2, groups.GetArrayLength());
		var hot = groups[0];
		Assert.Equal("0.5.30", hot.GetProperty("version").GetString());
		Assert.Equal("dirty path", hot.GetProperty("directoryFallback").GetString());
		Assert.Equal("glob", hot.GetProperty("pathspecKind").GetString());
		Assert.True(hot.GetProperty("directoryWritable").GetBoolean());
		Assert.False(hot.GetProperty("directoryPrefix").GetBoolean());
		Assert.True(hot.GetProperty("directoryUntracked").GetBoolean());
		Assert.Equal(2, hot.GetProperty("samples").GetInt32());
		Assert.Equal(601, hot.GetProperty("medianMs").GetDecimal());
		Assert.Equal(701, hot.GetProperty("p95Ms").GetDecimal());
		Assert.Equal(2, hot.GetProperty("directoryWalk").GetProperty("timed").GetInt32());
		Assert.Equal(50, hot.GetProperty("directoryWalk").GetProperty("medianMs").GetDecimal());
		Assert.Equal(1, hot.GetProperty("directoryPrepare").GetProperty("timed").GetInt32());
		Assert.Equal(40, hot.GetProperty("directoryPrepare").GetProperty("maxMs").GetDecimal());
		Assert.Equal(37.5m, hot.GetProperty("untrackedVerify").GetProperty("p95Ms").GetDecimal());
		Assert.Equal(10, hot.GetProperty("directoryHooks").GetProperty("p95Ms").GetDecimal());
		Assert.Equal(50, hot.GetProperty("directoryEncode").GetProperty("p95Ms").GetDecimal());
		Assert.Equal(45, hot.GetProperty("untrackedEncode").GetProperty("p95Ms").GetDecimal());
		Assert.Equal(1, hot.GetProperty("directoriesVisited").GetInt32());
		Assert.Equal(22, hot.GetProperty("directoriesReused").GetInt32());
		Assert.Equal(70, hot.GetProperty("untrackedVerified").GetInt32());
		Assert.Equal(75, hot.GetProperty("untrackedEncoded").GetInt32());
		var bypass = groups[1];
		Assert.Equal("ls-files", bypass.GetProperty("command").GetString());
		Assert.Equal("exclude", bypass.GetProperty("pathspecKind").GetString());
		Assert.Equal(0, bypass.GetProperty("directoryWalk").GetProperty("timed").GetInt32());
		Assert.Equal(JsonValueKind.Null, bypass.GetProperty("directoriesVisited").ValueKind);
		Assert.Equal(JsonValueKind.Null, bypass.GetProperty("directoryPrefix").ValueKind);
		var text = ActivityReport.Format(lines, 100, false).Utf8;
		Assert.DoesNotContain("private", text);
		Assert.Contains("Mixed versions: 0.5.29, 0.5.30", text);
		Assert.Contains("Foreground directory queries: 3", text);
		Assert.Contains("glob / partial / dirty path", text);
		Assert.Contains("UNTR verify (within prepare)", text);
		Assert.Contains("visited 1  reused 22", text);
	}
}
