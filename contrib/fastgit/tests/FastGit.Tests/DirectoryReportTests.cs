using System.Text.Json;

namespace FastGit;

public sealed class DirectoryReportTests
{
	private const string ProtectedQuery = """
		{"kind":"foreground","command":"status","directoryQuery":"status","prefetchDetail":"scoped change",
		 "prefetchStage":"read","prefetchCandidates":16,"prefetchPlanned":12,"prefetchAttempted":9,
		 "prefetched":8,"prefetchUnused":3,"prefetchAccepted":6,"prefetchSkipped":2,"prefetchExpired":18,
		 "prefetchCovered":11,"prefetchScopes":4,"prefetchInvalidated":1,"listingsAvailable":3,"listingsReused":7,
		 "listingsCovered":2,"listingsScopes":1,"listingsInvalidated":0,"listingsExpired":9}
		""";

	[Fact]
	public void RepeatedPolicyChecksAreIndependentOfWatchFailuresAndOmittedOnOlderRows()
	{
		string original = ProtectedQuery.Replace("\"prefetchStage\":\"read\",", "")
			.Replace(",\"prefetchDetail\":\"scoped change\"", "").Replace("Skipped\":2", "Skipped\":0")
			.Replace("Accepted\":6", "Accepted\":8").Replace("Expired\":18", "Expired\":0")
			.Replace("Invalidated\":1", "Invalidated\":0").Replace("Expired\":9", "Expired\":0");
		string current = original[..^1] + ""","prefetchRechecked":2147483647,"listingsRechecked":0}""";
		string[] rows =
		[
			original, current, current,
			current.Replace("\"foreground\"", "\"cache\",\"reason\":\"partial fill\""),
			current.Replace("\"foreground\"", "\"reject\"")
		];
		using var doc = JsonDocument.Parse(ActivityReport.Format(rows, 100, true).Output);
		var group = Assert.Single(doc.RootElement.GetProperty("foregroundDirectories").EnumerateArray());
		Assert.Equal(3, group.GetProperty("prefetchSamples").GetInt32());
		Assert.Equal(4294967294L, group.GetProperty("prefetchRechecked").GetInt64());
		Assert.Equal(0, group.GetProperty("listingsRechecked").GetInt32());
		Assert.Equal(0, group.GetProperty("prefetchInvalidated").GetInt32());
		Assert.Equal(JsonValueKind.Null, group.GetProperty("prefetchStage").ValueKind);
		var summary = ActivityReport.Format(rows, 100, false).Utf8;
		Assert.Contains("expired opens 0  policy rechecks 4294967294", summary);
		Assert.Contains("expired opens 0  policy rechecks 0", summary);
		Assert.DoesNotContain("first invalidation", summary);
		using var logs = JsonDocument.Parse(LogCommand.Format(rows, LogFormat.Json).Output);
		Assert.False(logs.RootElement[0].TryGetProperty("prefetchRechecked", out _));
		Assert.False(logs.RootElement[0].TryGetProperty("listingsRechecked", out _));
		Assert.All(logs.RootElement.EnumerateArray().Skip(1), row =>
		{
			Assert.Equal(int.MaxValue, row.GetProperty("prefetchRechecked").GetInt32());
			Assert.Equal(0, row.GetProperty("listingsRechecked").GetInt32());
		});
		var text = LogCommand.Format(rows, LogFormat.Text).Utf8;
		Assert.Contains("prefetchRechecked=2147483647", text);
		Assert.Contains("listingsRechecked=0", text);
	}

	[Fact]
	public void RechecksRequireTheirOwnCompleteGroupAndCannotInvalidateOtherCounters()
	{
		string current = ProtectedQuery[..^1] + ""","prefetchRechecked":25,"listingsRechecked":11}""";
		string[] rows =
		[
			current.Replace("\"prefetchPlanned\":12,", ""),
			current.Replace("\"listingsAvailable\":3,", ""),
			current.Replace("Rechecked\":25", "Rechecked\":-1").Replace("Rechecked\":11", "Rechecked\":2147483648"),
			current.Replace("Rechecked\":25", "Rechecked\":0.5").Replace("Rechecked\":11", "Rechecked\":\"private\"")
		];
		using var doc = JsonDocument.Parse(ActivityReport.Format(rows, 100, true).Output);
		var group = Assert.Single(doc.RootElement.GetProperty("foregroundDirectories").EnumerateArray());
		Assert.Equal(3, group.GetProperty("prefetchSamples").GetInt32());
		Assert.Equal(3, group.GetProperty("listingsSamples").GetInt32());
		Assert.Equal(25, group.GetProperty("prefetchRechecked").GetInt32());
		Assert.Equal(11, group.GetProperty("listingsRechecked").GetInt32());
		using var logs = JsonDocument.Parse(LogCommand.Format(rows, LogFormat.Json).Output);
		Assert.False(logs.RootElement[0].TryGetProperty("prefetchRechecked", out _));
		Assert.True(logs.RootElement[0].TryGetProperty("listingsRechecked", out _));
		Assert.True(logs.RootElement[1].TryGetProperty("prefetchRechecked", out _));
		Assert.False(logs.RootElement[1].TryGetProperty("listingsRechecked", out _));
		foreach (var format in new[] { LogFormat.Text, LogFormat.Json, LogFormat.JsonLines })
			Assert.DoesNotContain("Rechecked", LogCommand.Format(rows[2..], format).Utf8);
	}

	[Fact]
	public void SeparatesFirstInvalidationStagesAndCountsOnlyMeasuredProtection()
	{
		string[] lines =
		[
			ProtectedQuery, ProtectedQuery,
			ProtectedQuery.Replace("read", "accept"),
			ProtectedQuery.Replace("read", "borrow").Replace("Skipped\":2", "Skipped\":0")
				.Replace("Accepted\":6", "Accepted\":8").Replace("Expired\":18", "Expired\":0"),
			ProtectedQuery.Replace("foreground", "cache").Replace("status", "directory"),
			"""{"kind":"foreground","command":"status","directoryQuery":"status","prefetchDetail":"scoped change","prefetched":8,"prefetchUnused":2}"""
		];
		using var doc = JsonDocument.Parse(ActivityReport.Format(lines, 100, true).Output);
		var groups = doc.RootElement.GetProperty("foregroundDirectories");
		Assert.Equal(4, groups.GetArrayLength());
		var read = groups[0];
		Assert.Equal("read", read.GetProperty("prefetchStage").GetString());
		Assert.Equal(2, read.GetProperty("prefetchSamples").GetInt32());
		Assert.Equal(32, read.GetProperty("prefetchCandidates").GetInt32());
		Assert.Equal(24, read.GetProperty("prefetchPlanned").GetInt32());
		Assert.Equal(18, read.GetProperty("prefetchAttempted").GetInt32());
		Assert.Equal(16, read.GetProperty("prefetched").GetInt32());
		Assert.Equal(12, read.GetProperty("prefetchAccepted").GetInt32());
		Assert.Equal(10, read.GetProperty("prefetchUsed").GetInt32());
		Assert.Equal(36, read.GetProperty("prefetchExpired").GetInt32());
		Assert.Equal(2, read.GetProperty("listingsSamples").GetInt32());
		Assert.Equal(0, read.GetProperty("listingsInvalidated").GetInt32());
		Assert.Equal(18, read.GetProperty("listingsExpired").GetInt32());
		Assert.Equal(JsonValueKind.Null, read.GetProperty("prefetchRechecked").ValueKind);
		Assert.Equal(JsonValueKind.Null, read.GetProperty("listingsRechecked").ValueKind);
		Assert.Equal(JsonValueKind.Null, groups[1].GetProperty("prefetchStage").ValueKind);
		Assert.Equal(6, groups[1].GetProperty("prefetchUsed").GetInt32());
		Assert.Equal(0, groups[1].GetProperty("prefetchSamples").GetInt32());
		Assert.Equal(JsonValueKind.Null, groups[1].GetProperty("prefetchAccepted").ValueKind);
		Assert.Equal(JsonValueKind.Null, groups[1].GetProperty("listingsInvalidated").ValueKind);
		Assert.Equal("accept", groups[2].GetProperty("prefetchStage").GetString());
		Assert.Equal("borrow", groups[3].GetProperty("prefetchStage").GetString());
		var text = ActivityReport.Format(lines, 100, false).Utf8;
		Assert.Contains("first invalidation at borrow", text);
		Assert.Contains("planned 24  attempted 18  skipped 4  read 16  accepted 12", text);
		Assert.Contains("covered 22  scopes invalidated 2/8  expired opens 36", text);
		Assert.Contains("Shared listings (n=2)  covered 4  scopes invalidated 0/2  expired opens 18", text);
	}

	[Theory]
	[InlineData("read", 0, 6)]
	[InlineData("accept", 2, 8)]
	[InlineData("borrow", 0, 6)]
	[InlineData("borrow", 2, 8)]
	public void ContradictedStagesAreDroppedWithoutChangingCounters(string stage, int skipped, int accepted)
	{
		string row = ProtectedQuery.Replace("read", stage).Replace("Skipped\":2", $"Skipped\":{skipped}")
			.Replace("Accepted\":6", $"Accepted\":{accepted}");
		using var doc = JsonDocument.Parse(ActivityReport.Format([row], 100, true).Output);
		var group = Assert.Single(doc.RootElement.GetProperty("foregroundDirectories").EnumerateArray());
		Assert.Equal(JsonValueKind.Null, group.GetProperty("prefetchStage").ValueKind);
		Assert.Equal(1, group.GetProperty("prefetchSamples").GetInt32());
		Assert.Equal(accepted, group.GetProperty("prefetchAccepted").GetInt32());
		foreach (var format in new[] { LogFormat.Text, LogFormat.Json, LogFormat.JsonLines })
		{
			var log = LogCommand.Format([row], format).Utf8;
			Assert.DoesNotContain("prefetchStage", log);
			Assert.Contains("prefetchAccepted", log);
		}
	}

	[Fact]
	public void AStageCanStandAloneButCountsCannotSupplyAMissingStage()
	{
		string[] lines =
		[
			"""{"kind":"foreground","command":"status","directoryQuery":"status","prefetchStage":"accept"}""",
			ProtectedQuery.Replace("\"prefetchStage\":\"read\",", "")
		];
		using var doc = JsonDocument.Parse(ActivityReport.Format(lines, 100, true).Output);
		var groups = doc.RootElement.GetProperty("foregroundDirectories").EnumerateArray();
		Assert.Equal("accept", groups.Single(g => g.GetProperty("prefetchSamples").GetInt32() == 0)
			.GetProperty("prefetchStage").GetString());
		Assert.Equal(JsonValueKind.Null, groups.Single(g => g.GetProperty("prefetchSamples").GetInt32() == 1)
			.GetProperty("prefetchStage").ValueKind);
		using var log = JsonDocument.Parse(LogCommand.Format(lines, LogFormat.Json).Output);
		Assert.Equal("accept", log.RootElement[0].GetProperty("prefetchStage").GetString());
		Assert.False(log.RootElement[1].TryGetProperty("prefetchStage", out _));
	}

	[Theory]
	[InlineData("prefetchPlanned", 12, 17)]
	[InlineData("prefetchAttempted", 9, 7)]
	[InlineData("prefetchAccepted", 6, 4)]
	[InlineData("prefetchAccepted", 6, 9)]
	[InlineData("prefetchSkipped", 2, 2147483647)]
	[InlineData("prefetchInvalidated", 1, 5)]
	[InlineData("prefetchCovered", 11, 13)]
	[InlineData("prefetchExpired", 18, -1)]
	[InlineData("listingsCovered", 2, 4)]
	[InlineData("listingsInvalidated", 0, 2)]
	public void RejectsInconsistentCountersWithoutLosingIndependentObservations(string key, int before, int after)
	{
		var row = ProtectedQuery.Replace($"\"{key}\":{before}", $"\"{key}\":{after}").Replace("read", "private");
		bool validListings = key.StartsWith("prefetch", StringComparison.Ordinal);
		using var doc = JsonDocument.Parse(ActivityReport.Format([row], 100, true).Output);
		var group = Assert.Single(doc.RootElement.GetProperty("foregroundDirectories").EnumerateArray());
		Assert.Equal(validListings ? 1 : 0, group.GetProperty("listingsSamples").GetInt32());
		Assert.Equal(validListings ? 0 : 1, group.GetProperty("prefetchSamples").GetInt32());
		Assert.Equal(5, group.GetProperty("prefetchUsed").GetInt32());
		Assert.Equal(JsonValueKind.Null, group.GetProperty("prefetchStage").ValueKind);
		using var logs = JsonDocument.Parse(LogCommand.Format([row], LogFormat.Json).Output);
		Assert.Equal(validListings, logs.RootElement[0].TryGetProperty("listingsScopes", out _));
		Assert.NotEqual(validListings, logs.RootElement[0].TryGetProperty("prefetchScopes", out _));
		Assert.DoesNotContain("private", logs.RootElement.GetRawText());
	}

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
