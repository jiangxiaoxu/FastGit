using System.Text.Json;

namespace FastGit;

public sealed class RebuildReportTests
{
	private static JsonDocument Report(string[] lines) =>
		JsonDocument.Parse(ActivityReport.Format(lines, lines.Length, true).Output);

	[Fact]
	public void WorkersReportSkippedLookupsAndExtraVerificationsSeparately()
	{
		const string row = """
			{"kind":"cache","command":"tracked","reason":"partial fill","workerPid":42,
			 "trackedMode":"fscache","trackedChecked":10,"trackedVerifySkipped":7,"trackedSkipped":3}
			""";
		using var doc = Report([
			row,
			row.Replace("fscache", "direct"),
			row.Replace("trackedChecked\":10", "trackedChecked\":6"),
			row.Replace("workerPid", "clientPid"),
			row.Replace("\"tracked\"", "\"directory\"")
		]);
		Assert.Equal(3, doc.RootElement.GetProperty("trackedSkipped").GetInt64());
		Assert.Equal(7, doc.RootElement.GetProperty("trackedVerifySkipped").GetInt64());
	}

	private const string Contributions = """
		{"kind":"rebuild","command":"watch","reason":"completed","rebuildId":5,"indexEntries":10,
		 "foregroundOffers":4,"foregroundBatches":2,"foregroundRejected":2,"foregroundRejectReason":"stale ticket",
		 "foregroundVerified":9,"workerVerified":8}
		""";

	[Fact]
	public void ReportsCumulativeContributionsOncePerTaskWithTheLastRejection()
	{
		string[] lines =
		[
			Contributions, Contributions, Contributions.Replace("completed", "started"),
			Contributions.Replace(":5,", ":6,").Replace("stale ticket", "capacity"),
			"""{"kind":"rebuild","command":"watch","reason":"completed","rebuildId":7}""",
			"""
			{"kind":"rebuild","command":"watch","reason":"cancelled","rebuildId":8,
			 "foregroundOffers":0,"foregroundBatches":0,"foregroundRejected":0,"foregroundRejectReason":"capacity",
			 "foregroundVerified":0,"workerVerified":0}
			"""
		];
		using var doc = Report(lines);
		var rebuilds = doc.RootElement.GetProperty("rebuilds");
		Assert.Equal(4, rebuilds.GetProperty("tasks").GetInt32());
		var groups = rebuilds.GetProperty("outcomes").EnumerateArray().ToArray();
		Assert.Equal(4, groups.Length);
		Assert.Equal(3, groups.Sum(g => g.GetProperty("supplementTasks").GetInt32()));
		var stale = groups.Single(g => g.GetProperty("foregroundRejectReason").GetString() == "stale ticket");
		Assert.Equal(4, stale.GetProperty("foregroundOffers").GetInt32());
		Assert.Equal(2, stale.GetProperty("foregroundBatches").GetInt32());
		Assert.Equal(2, stale.GetProperty("foregroundRejected").GetInt32());
		Assert.Equal(9, stale.GetProperty("foregroundVerified").GetInt32());
		Assert.Equal(8, stale.GetProperty("workerVerified").GetInt32());
		var cancelled = groups.Single(g => g.GetProperty("reason").GetString() == "cancelled");
		Assert.Equal(0, cancelled.GetProperty("workerVerified").GetInt32());
		Assert.Equal(JsonValueKind.Null, cancelled.GetProperty("foregroundRejectReason").ValueKind);
		var missing = groups.Single(g => g.GetProperty("supplementTasks").GetInt32() == 0);
		Assert.Equal(JsonValueKind.Null, missing.GetProperty("workerVerified").ValueKind);
		var text = ActivityReport.Format(lines, lines.Length, false).Utf8;
		Assert.Contains("Cumulative verified (n=1)  worker 8  foreground 9", text);
		Assert.Contains("Foreground offers 4  merged 2  rejected 2", text);
		Assert.Contains("Last foreground rejection: stale ticket", text);
		using var logs = JsonDocument.Parse(LogCommand.Format(lines, LogFormat.Json).Output);
		Assert.Equal(9, logs.RootElement[0].GetProperty("foregroundVerified").GetInt32());
		Assert.False(logs.RootElement[2].TryGetProperty("foregroundVerified", out _));
		Assert.False(logs.RootElement[5].TryGetProperty("foregroundRejectReason", out _));
	}

	[Theory]
	[InlineData("stale ticket", "capacity")]
	[InlineData("Verified\":9", "Verified\":11")]
	public void ConflictingContributionsCannotSelectAnArbitraryTerminalRecord(string from, string to)
	{
		using var doc = Report([Contributions, Contributions.Replace(from, to), Contributions]);
		var rebuilds = doc.RootElement.GetProperty("rebuilds");
		Assert.Equal(1, rebuilds.GetProperty("conflictingEnds").GetInt32());
		var result = Assert.Single(rebuilds.GetProperty("outcomes").EnumerateArray());
		Assert.Equal(0, result.GetProperty("supplementTasks").GetInt32());
		Assert.Equal(JsonValueKind.Null, result.GetProperty("foregroundVerified").ValueKind);
		Assert.Equal(JsonValueKind.Null, result.GetProperty("foregroundRejectReason").ValueKind);
	}

	[Fact]
	public void APartialEndCannotAttachARejectionToAZeroCountInEitherOrder()
	{
		const string zero = """
			{"kind":"rebuild","command":"watch","reason":"completed","rebuildId":5,
			 "foregroundOffers":0,"foregroundBatches":0,"foregroundRejected":0,
			 "foregroundVerified":0,"workerVerified":0}
			""";
		const string partial = """
			{"kind":"rebuild","command":"watch","reason":"completed","rebuildId":5,
			 "foregroundRejected":1,"foregroundRejectReason":"capacity"}
			""";
		foreach (var rows in new[] { new[] { zero, partial }, new[] { partial, zero } })
		{
			using var doc = Report(rows);
			var rebuilds = doc.RootElement.GetProperty("rebuilds");
			Assert.Equal(1, rebuilds.GetProperty("conflictingEnds").GetInt32());
			var result = Assert.Single(rebuilds.GetProperty("outcomes").EnumerateArray());
			Assert.Equal(0, result.GetProperty("supplementTasks").GetInt32());
			Assert.Equal(JsonValueKind.Null, result.GetProperty("foregroundRejectReason").ValueKind);
			Assert.DoesNotContain("capacity", ActivityReport.Format(rows, 10, false).Utf8);
		}
		using var single = Report([partial]);
		var outcome = Assert.Single(single.RootElement.GetProperty("rebuilds").GetProperty("outcomes").EnumerateArray());
		Assert.Equal("capacity", outcome.GetProperty("foregroundRejectReason").GetString());
		Assert.Equal(0, outcome.GetProperty("supplementTasks").GetInt32());
	}

	[Fact]
	public void DiscardsUnbalancedContributionsWithoutInventingZeroesOrLosingValidLabels()
	{
		string[] lines =
		[
			Contributions.Replace("Offers\":4", "Offers\":3"),
			Contributions.Replace(":5,", ":6,").Replace("Batches\":2", "Batches\":0")
				.Replace("Rejected\":2", "Rejected\":4").Replace("stale ticket", "private/path")
		];
		using var doc = Report(lines);
		var groups = doc.RootElement.GetProperty("rebuilds").GetProperty("outcomes").EnumerateArray().ToArray();
		Assert.Equal(2, groups.Length);
		Assert.All(groups, g => Assert.Equal(0, g.GetProperty("supplementTasks").GetInt32()));
		Assert.Contains("stale ticket", doc.RootElement.GetRawText());
		Assert.DoesNotContain("private", doc.RootElement.GetRawText());
		foreach (var format in new[] { LogFormat.Json, LogFormat.JsonLines, LogFormat.Text })
		{
			var log = LogCommand.Format(lines, format).Utf8;
			Assert.DoesNotContain("foregroundVerified", log);
			Assert.DoesNotContain("private", log);
		}
	}

	[Fact]
	public void TemporaryIdleExitsDistinguishEmptyIndexesFromMissingMeasurements()
	{
		const string stop = """{"kind":"service","command":"watch","reason":"stopped","serviceDetail":"temporary idle",""";
		string[] lines =
		[
			stop + """ "indexEntries":0}""", stop + """ "indexEntries":7}""",
			stop + """ "indexEntries":-1}""", stop + """ "serviceId":3}""",
			stop.Replace("stopped", "started") + """ "indexEntries":900}""",
			stop.Replace("temporary idle", "stop") + """ "indexEntries":800}"""
		];
		using var doc = Report(lines);
		var groups = doc.RootElement.GetProperty("service").EnumerateArray().ToArray();
		var idle = groups.Single(g => g.GetProperty("serviceDetail").GetString() == "temporary idle");
		Assert.Equal(4, idle.GetProperty("events").GetInt32());
		Assert.Equal(2, idle.GetProperty("indexSamples").GetInt32());
		Assert.Equal(7, idle.GetProperty("indexEntriesMax").GetInt32());
		Assert.Equal(2, groups.Sum(g => g.GetProperty("indexSamples").GetInt32()));
		Assert.Contains("stopped (temporary idle)   max index entries 7 (n=2)",
			ActivityReport.Format(lines, 100, false).Utf8);
		var text = LogCommand.Format(lines, LogFormat.Text).Utf8;
		Assert.Contains("serviceDetail=temporary idle  indexEntries=0", text);
		Assert.DoesNotContain("indexEntries=900", text);
		Assert.DoesNotContain("indexEntries=800", text);
	}

	[Fact]
	public void CountsLongQueriesPerRowAndKeepsMeasuredPreloadTimesSeparateFromEstimates()
	{
		string[] lines =
		[
			"""{"kind":"foreground","command":"status","elapsedMs":10000,"directoryWalkMs":4000,"directoryPrefetchMs":1000,"directoryPrepareMs":2500,"indexEntries":9,"preloadLstat":5,"preloadMs":0,"preloadRoute":"direct","limitedScans":1}""",
			"""{"kind":"foreground","command":"status","elapsedMs":10001,"directoryWalkMs":4500,"directoryPrepareMs":4000,"indexEntries":9,"preloadLstat":18,"preloadMs":413.725,"preloadRoute":"fscache","limitedScans":2}""",
			"""{"kind":"foreground","command":"status","elapsedMs":11000,"directoryWalkMs":5500,"preloadLstat":10000}""",
			"""{"kind":"foreground","command":"status","elapsedMs":9999,"directoryPrefetchMs":6000,"indexEntries":10,"preloadLstat":10,"preloadRoute":"mixed"}""",
			"""{"kind":"foreground","command":"status","elapsedMs":10000,"directoryWalkMs":9000,"directoryPrefetchMs":3000,"indexEntries":0,"preloadLstat":1,"preloadMs":10001,"preloadRoute":"private/path","limitedScans":0}"""
		];
		using var doc = Report(lines);
		var group = Assert.Single(doc.RootElement.GetProperty("foreground").EnumerateArray());
		Assert.Equal(4, group.GetProperty("over10s").GetInt32());
		Assert.Equal(2, group.GetProperty("longDirectory").GetInt32());
		Assert.Equal(2, group.GetProperty("longPreload").GetInt32());
		Assert.Equal(1, group.GetProperty("longBoth").GetInt32());
		Assert.Equal(2, group.GetProperty("preload").GetProperty("timed").GetInt32());
		Assert.Equal(413.725m, group.GetProperty("preload").GetProperty("p95Ms").GetDecimal());
		Assert.Equal(3, group.GetProperty("limitedScans").GetInt32());
		foreach (var key in new[] { "directRoutes", "fsCacheRoutes", "mixedRoutes" })
			Assert.Equal(1, group.GetProperty(key).GetInt32());
		var text = ActivityReport.Format(lines, lines.Length, false).Utf8;
		Assert.Contains("Preload P95", text);
		Assert.Contains("direct 1   FSCache 1   mixed 1", text);
		using var logs = JsonDocument.Parse(LogCommand.Format([lines[^1]], LogFormat.Json).Output);
		var bad = logs.RootElement[0];
		Assert.False(bad.TryGetProperty("preloadMs", out _));
		Assert.False(bad.TryGetProperty("limitedScans", out _));
		Assert.False(bad.TryGetProperty("preloadRoute", out _));
	}

	[Fact]
	public void CountsOnlyObservedLateHitsAndIndependentCpuAndWarningMeasurements()
	{
		// Keep the same measurements in the offline ActivityImpact regression.
		string[] lines =
		[
			"""{"version":"0.5.38","kind":"foreground","command":"status","elapsedMs":1200,"trackedHits":4}""",
			"""
			{"version":"0.5.39","kind":"foreground","command":"status","elapsedMs":500,"mainThreadCpuMs":500.002,
			 "directoryQuery":"status","directoryWalkMs":10,"directoryOpenWarnings":2,"directoryWarningMs":100.125,
			 "preloadRoute":"direct","trackedHits":7,"trackedLateHits":3}
			""",
			"""
			{"version":"0.5.39","kind":"foreground","command":"status","elapsedMs":600,"mainThreadCpuMs":0,
			 "directoryWalkMs":5,"directoryOpenWarnings":0,"directoryWarningMs":1,
			 "preloadRoute":"mixed","trackedHits":0,"trackedLateHits":0}
			""",
			"""
			{"version":"0.5.39","kind":"foreground","command":"status","elapsedMs":500,"mainThreadCpuMs":"private",
			 "directoryOpenWarnings":1,"directoryWarningMs":0,"preloadRoute":"direct","trackedLateHits":1}
			""",
			"""
			{"version":"0.5.39","kind":"foreground","command":"status","elapsedMs":499.999,"mainThreadCpuMs":8,
			 "directoryOpenWarnings":4,"directoryWarningMs":500,"preloadRoute":"direct","trackedHits":2,"trackedLateHits":3}
			""",
			"""
			{"version":"0.5.39","kind":"foreground","command":"status","elapsedMs":20000000000000,"mainThreadCpuMs":18446744073710,
			 "directoryOpenWarnings":3,"directoryWarningMs":18446744073710,"preloadRoute":"fscache","trackedHits":5,"trackedLateHits":5}
			""",
			"""
			{"version":"0.5.39","kind":"foreground","command":"status","elapsedMs":"private","mainThreadCpuMs":4,
			 "directoryOpenWarnings":2147483648,"directoryWarningMs":2,"trackedLateHits":true}
			""",
			"""
			{"version":"0.5.39","kind":"foreground","command":"diff-files","pathspecItems":3,"pathspecKind":"literal",
			 "preloadRoute":"fscache","trackedHits":0,"trackedLateHits":0}
			""",
			"""
			{"version":"0.5.39","kind":"cache","command":"tracked","elapsedMs":700,"mainThreadCpuMs":8,
			 "directoryOpenWarnings":1,"directoryWarningMs":1,"preloadRoute":"fscache","trackedHits":2,"trackedLateHits":1}
			"""
		];
		using var doc = Report(lines);
		var groups = doc.RootElement.GetProperty("foreground");
		Assert.Equal(3, groups.GetArrayLength());
		var diff = groups[0];
		Assert.Equal("diff-files", diff.GetProperty("command").GetString());
		Assert.Equal(0, diff.GetProperty("trackedLateHits").GetInt32());
		Assert.Equal(1, diff.GetProperty("trackedLateSamples").GetInt32());
		var directory = Assert.Single(doc.RootElement.GetProperty("foregroundDirectories").EnumerateArray());
		Assert.Equal("status", directory.GetProperty("command").GetString());
		Assert.Equal(10, directory.GetProperty("directoryWalk").GetProperty("maxMs").GetDecimal());
		var old = groups[1];
		Assert.Equal(JsonValueKind.Null, old.GetProperty("trackedLateHits").ValueKind);
		Assert.Equal(JsonValueKind.Null, old.GetProperty("directoryOpenWarnings").ValueKind);
		Assert.Equal(0, old.GetProperty("mainThreadCpu").GetProperty("timed").GetInt32());
		Assert.Equal(0, old.GetProperty("directoryWarning").GetProperty("timed").GetInt32());
		var group = groups[2];
		Assert.Equal(6, group.GetProperty("samples").GetInt32());
		Assert.Equal(14, group.GetProperty("trackedHits").GetInt32());
		Assert.Equal(3, group.GetProperty("trackedReused").GetInt32());
		Assert.Equal(8, group.GetProperty("trackedLateHits").GetInt32());
		Assert.Equal(3, group.GetProperty("trackedLateSamples").GetInt32());
		Assert.Equal(10, group.GetProperty("directoryOpenWarnings").GetInt32());
		Assert.Equal(4, group.GetProperty("directoryWarningSamples").GetInt32());
		var cpu = group.GetProperty("mainThreadCpu");
		Assert.Equal(2, cpu.GetProperty("timed").GetInt32());
		Assert.Equal(250.001m, cpu.GetProperty("medianMs").GetDecimal());
		Assert.Equal(500.002m, cpu.GetProperty("p95Ms").GetDecimal());
		var warning = group.GetProperty("directoryWarning");
		Assert.Equal(2, warning.GetProperty("timed").GetInt32());
		Assert.Equal(50.0625m, warning.GetProperty("medianMs").GetDecimal());
		Assert.Equal(100.125m, warning.GetProperty("maxMs").GetDecimal());
		var text = ActivityReport.Format(lines, lines.Length, false).Utf8;
		Assert.DoesNotContain("private", text);
		Assert.Contains("Late tracked hits 8 (n=3)", text);
		Assert.Contains("Main thread CPU P95", text);
		Assert.Contains("Directory open warnings 10 in 4 samples", text);
		Assert.DoesNotContain("Main thread CPU", ActivityReport.Format([lines[0]], 1, false).Utf8);
	}

	[Fact]
	public void GapKeepsTheInitiatingCommandWhenNoForegroundSampleArrives()
	{
		using var doc = Report([
			"""{"kind":"rebuild","command":"watch","reason":"queued","rebuildId":8,"trigger":"monitoring gap","triggerCommand":"diff","triggerPlan":"all"}""",
			"""{"kind":"rebuild","command":"watch","reason":"started","rebuildId":8,"ownerExitCode":-1073741819}""",
			"""{"kind":"rebuild","command":"watch","reason":"cancelled","rebuildId":8,"ownerExitCode":-1073741819,"workerExitCode":-1,"rebuildDetail":"index unavailable"}"""
		]);
		var jobs = doc.RootElement.GetProperty("rebuilds");
		Assert.Equal(1, jobs.GetProperty("tasks").GetInt32());
		var outcome = Assert.Single(jobs.GetProperty("outcomes").EnumerateArray());
		Assert.Equal("diff", outcome.GetProperty("triggerCommand").GetString());
		Assert.Equal("all", outcome.GetProperty("triggerPlan").GetString());
		Assert.Equal(-1073741819, outcome.GetProperty("ownerExitCode").GetInt32());
		Assert.Equal(-1, outcome.GetProperty("workerExitCode").GetInt32());
	}

	[Fact]
	public void EarlierMissingStopsAreDistinctFromTheLatestServiceAndFromLateStops()
	{
		string[] lines =
		[
			"""{"kind":"service","command":"watch","reason":"started","pid":21,"serviceId":101,"jobObject":"kill on close"}""",
			"""{"kind":"service","command":"watch","reason":"started","pid":21,"serviceId":102,"jobObject":"none"}""",
			"""{"kind":"service","command":"watch","reason":"started","pid":22,"serviceId":103}""",
			"""{"kind":"service","command":"watch","reason":"stopped","pid":21,"serviceId":102}""",
			"""{"kind":"service","command":"watch","reason":"started","version":"0.5.31","pid":21}""",
			"""{"kind":"service","command":"watch","reason":"stopped","version":"0.5.31","serviceId":101}""",
			"""{"kind":"rebuild","command":"watch","reason":"started","rebuildId":1,"handoffEntries":12}""",
			"""{"kind":"rebuild","command":"watch","reason":"completed","rebuildId":1,"handoffEntries":12}""",
			"""{"kind":"rebuild","command":"watch","reason":"completed","rebuildId":2,"handoffEntries":5}"""
		];
		using var doc = Report(lines);
		var services = doc.RootElement.GetProperty("service").EnumerateArray().ToArray();
		Assert.Equal(1, services.Sum(s => s.GetProperty("earlierStartsWithoutStop").GetInt32()));
		Assert.Equal(1, services.Sum(s => s.GetProperty("killOnClose").GetInt32()));
		var outcome = Assert.Single(doc.RootElement.GetProperty("rebuilds").GetProperty("outcomes").EnumerateArray());
		Assert.Equal(17, outcome.GetProperty("handoffEntries").GetInt32());
		var text = ActivityReport.Format(lines, 100, false).Utf8;
		Assert.Contains("earlier starts without stop 1", text);
		Assert.Contains("handoff=17", text);
	}

	[Fact]
	public void SeparatesVersionsAndCountsOnlyObservedProgressAndTrackedReuse()
	{
		const string end = """
			{"kind":"rebuild","version":"0.5.30","command":"watch","reason":"completed","rebuildId":1,
			 "progressBatches":2,"firstVerifiedMs":180,"workerExitCode":0,"ownerExitCode":-1,"elapsedMs":321}
			""";
		string[] lines =
		[
			"""
			{"kind":"foreground","version":"0.5.29","command":"status","reason":"rebuild in progress",
			 "rebuildId":1,"elapsedMs":601}
			""",
			"""{"kind":"service","command":"watch","version":"0.5.30","reason":"started","serviceDetail":"cold start","rebuildId":1}""",
			"""{"kind":"service","command":"watch","version":"0.5.30","reason":"started","serviceDetail":"cold start","rebuildId":3}""",
			"""
			{"kind":"foreground","version":"0.5.30","command":"status","reason":"rebuild in progress",
			 "rebuildId":1,"trackedHits":30,"trackedChecked":3,"preloadLstat":2,"refreshLstat":0}
			""",
			"""
			{"kind":"foreground","version":"0.5.30","command":"status","reason":"rebuild in progress",
			 "rebuildId":1,"trackedHits":0,"trackedChecked":5,"directoryHit":true}
			""",
			end, end,
			"""
			{"kind":"rebuild","version":"0.5.30","command":"watch","reason":"queued","rebuildId":1,
			 "trigger":"cold start","triggerKind":"tracked","triggerCommand":"status","triggerPlan":"normal",
			 "progressBatches":0}
			""",
			"""
			{"kind":"rebuild","version":"0.5.30","command":"watch","reason":"queued","rebuildId":2,
			 "triggerKind":"private","triggerCommand":"private","triggerPlan":"private",
			 "progressBatches":0,"workerExitCode":2147483648}
			"""
		];
		using var doc = Report(lines);
		var root = doc.RootElement;
		Assert.DoesNotContain("private", root.GetRawText());
		var service = Assert.Single(root.GetProperty("service").EnumerateArray());
		Assert.Equal("cold start", service.GetProperty("serviceDetail").GetString());
		Assert.Equal(2, service.GetProperty("withRebuildId").GetInt32());
		Assert.Equal(1, service.GetProperty("unlinked").GetInt32());
		Assert.Equal(1, root.GetProperty("rebuilds").GetProperty("queuedOnly").GetInt32());
		var samples = root.GetProperty("foreground");
		Assert.Equal(2, samples.GetArrayLength());
		Assert.Equal("0.5.29", samples[0].GetProperty("version").GetString());
		Assert.Equal(1, samples[0].GetProperty("unlinked").GetInt32());
		Assert.Equal(JsonValueKind.Null, samples[0].GetProperty("trackedHits").ValueKind);
		var group = samples[1];
		Assert.Equal("cold start", group.GetProperty("trigger").GetString());
		Assert.Equal(2, group.GetProperty("trackedSamples").GetInt32());
		Assert.Equal(1, group.GetProperty("trackedReused").GetInt32());
		Assert.Equal(2, group.GetProperty("reused").GetInt32());
		Assert.Equal(30, group.GetProperty("trackedHits").GetInt32());
		Assert.Equal(8, group.GetProperty("trackedChecked").GetInt32());
		Assert.Equal(2, group.GetProperty("preloadLstat").GetInt32());
		Assert.Equal(0, group.GetProperty("refreshLstat").GetInt32());
		var outcomes = root.GetProperty("rebuilds").GetProperty("outcomes");
		Assert.Equal(2, outcomes.GetArrayLength());
		Assert.Equal(0, outcomes[0].GetProperty("progressBatches").GetInt32());
		Assert.Equal(JsonValueKind.Null, outcomes[0].GetProperty("workerExitCode").ValueKind);
		var done = outcomes[1];
		Assert.Equal("tracked", done.GetProperty("triggerKind").GetString());
		Assert.Equal("status", done.GetProperty("triggerCommand").GetString());
		Assert.Equal("normal", done.GetProperty("triggerPlan").GetString());
		Assert.Equal(2, done.GetProperty("progressBatches").GetInt32());
		Assert.Equal(1, done.GetProperty("firstVerified").GetProperty("timed").GetInt32());
		Assert.Equal(180, done.GetProperty("firstVerified").GetProperty("p95Ms").GetDecimal());
		Assert.Equal(0, done.GetProperty("workerExitCode").GetInt32());
		Assert.Equal(-1, done.GetProperty("ownerExitCode").GetInt32());
		var text = ActivityReport.Format(lines, 100, false).Utf8;
		Assert.Contains("Tracked reuse 1/2 samples", text);
		Assert.Contains("batches=2", text);
		Assert.Contains("first verified P95=", text);
		Assert.Contains("may still be running", text);
	}

	[Fact]
	public void MatchesTasksByIdRegardlessOfOrderAndSeparatesForegroundTimeFromWorkerFills()
	{
		const string end = """
			{"kind":"rebuild","command":"watch","reason":"completed","rebuildId":1780000000000000,
			 "rebuildDetail":"ready","elapsedMs":2910.54,"startupMs":80,
			 "queueMs":40,"workerMs":2870,"validationMs":0.54}
			""";
		string[] lines =
		[
			"""
			{"kind":"foreground","reason":"after rebuild","command":"status","elapsedMs":20,
			 "rebuildId":1780000000000000,"trackedHits":1,"directoryHit":true}
			""",
			end,
			"""
			{"kind":"cache","command":"tracked","reason":"cold fill","workerPid":42,
			 "rebuildId":1780000000000000,"elapsedMs":2700}
			""",
			"""
			{"kind":"foreground","reason":"rebuild trigger","command":"status","elapsedMs":87.43,
			 "rebuildId":1780000000000000,"cacheBeginMs":2,"cachePublishMs":0,"sampleDrops":3,
			 "context":"shared","treeMs":4,"recoveredDeletes":1}
			""",
			"""
			{"kind":"foreground","reason":"rebuild in progress","command":"diff","elapsedMs":21,
			 "rebuildId":1780000000000000,"directoryHit":true}
			""",
			"""
			{"kind":"foreground","reason":"slow command","command":"show","elapsedMs":500}
			""",
			"""
			{"kind":"rebuild","command":"watch","reason":"started","rebuildId":1780000000000000,
			 "elapsedMs":40,"workerPid":42}
			""",
			"""
			{"kind":"rebuild","command":"watch","reason":"queued","rebuildId":1780000000000000,
			 "trigger":"monitoring gap","elapsedMs":0,"queueDrops":1,"sampleDrops":2}
			""",
			end
		];
		using var doc = Report(lines);
		var report = doc.RootElement;
		Assert.Equal(lines.Length, report.GetProperty("loggedEvents").GetInt32());
		Assert.Equal(1, report.GetProperty("queueDrops").GetInt32());
		Assert.Equal(5, report.GetProperty("sampleDrops").GetInt32());
		Assert.Equal(0, report.GetProperty("statusScans").GetInt32());
		Assert.Equal(0, report.GetProperty("loggedRecoveredDeletes").GetInt32());
		Assert.Equal(2700, report.GetProperty("cacheMs").GetInt32());
		Assert.Equal(1, report.GetProperty("workerFills").GetInt32());
		Assert.Equal(2700, report.GetProperty("workerFillMs").GetInt32());
		Assert.Single(report.GetProperty("eventReasons").EnumerateArray());
		Assert.Equal(4, report.GetProperty("foregroundEvents").GetInt32());
		var groups = report.GetProperty("foreground");
		Assert.Equal(4, groups.GetArrayLength());
		Assert.All(groups.EnumerateArray(), g => Assert.Equal(0, g.GetProperty("unlinked").GetInt32()));
		Assert.Equal("rebuild trigger", groups[0].GetProperty("reason").GetString());
		Assert.Equal("monitoring gap", groups[0].GetProperty("trigger").GetString());
		Assert.Equal(87.43m, groups[0].GetProperty("maxMs").GetDecimal());
		Assert.Equal(2, groups[0].GetProperty("cacheBegin").GetProperty("p95Ms").GetInt32());
		Assert.Equal(0, groups[0].GetProperty("cachePublish").GetProperty("medianMs").GetInt32());
		Assert.Equal(0, groups[1].GetProperty("cacheBegin").GetProperty("timed").GetInt32());
		Assert.Equal("rebuild in progress", groups[1].GetProperty("reason").GetString());
		Assert.Equal(1, groups[1].GetProperty("reused").GetInt32());
		Assert.Equal("after rebuild", groups[2].GetProperty("reason").GetString());
		Assert.Equal(1, groups[2].GetProperty("reuseSamples").GetInt32());
		Assert.Equal(1, groups[2].GetProperty("reused").GetInt32());
		Assert.Equal("show", groups[3].GetProperty("command").GetString());
		Assert.Equal(1, groups[3].GetProperty("slow").GetInt32());
		Assert.Equal(4, report.GetProperty("rebuildEvents").GetInt32());
		var jobs = report.GetProperty("rebuilds");
		foreach (string field in new[] { "tasks", "queued", "started", "completed" })
			Assert.Equal(1, jobs.GetProperty(field).GetInt32());
		var outcome = Assert.Single(jobs.GetProperty("outcomes").EnumerateArray());
		Assert.Equal("ready", outcome.GetProperty("rebuildDetail").GetString());
		Assert.Equal(1, outcome.GetProperty("timed").GetInt32());
		Assert.Equal(2910.54m, outcome.GetProperty("medianMs").GetDecimal());
		Assert.Equal(1, outcome.GetProperty("startup").GetProperty("timed").GetInt32());
		Assert.Equal(80, outcome.GetProperty("startup").GetProperty("medianMs").GetInt32());
		Assert.Equal(40, outcome.GetProperty("queue").GetProperty("p95Ms").GetInt32());
		Assert.Equal(2870, outcome.GetProperty("worker").GetProperty("maxMs").GetInt32());
		Assert.Equal(0.54m, outcome.GetProperty("validation").GetProperty("medianMs").GetDecimal());
		var text = ActivityReport.Format(lines, lines.Length, false).Utf8;
		Assert.Contains("Reported sample drops: 5", text);
		Assert.Contains("Foreground Git samples: 4", text);
		Assert.Contains("status / rebuild trigger / monitoring gap", text);
		Assert.Contains("Background rebuilds in window: 1   events 4", text);
		Assert.Contains("Background fills in this total 1", text);
		Assert.Contains("Slow 1   >=10s 0   unlinked 0", text);
		Assert.Contains("completed (ready) / monitoring gap", text);
	}

	[Fact]
	public void UsesOnlyMeasuredSamplesForPercentilesAndSlowThresholds()
	{
		string Row(string ms) => $$"""
			{"kind":"foreground","reason":"after rebuild","command":"status","trigger":"cold cache",
			 "rebuildId":77,"elapsedMs":{{ms}},"trackedChecked":12,"trackedHits":0,"directoryHit":false}
			""";
		string[] lines = [
			.. Enumerable.Range(0, 18).Select(i => Row(i.ToString())),
			Row("500"), Row("10000"), Row("null"), Row("1e300"), Row("-1"), Row("\"10\"")
		];
		using var doc = Report(lines);
		var group = Assert.Single(doc.RootElement.GetProperty("foreground").EnumerateArray());
		Assert.Equal(lines.Length, group.GetProperty("samples").GetInt32());
		Assert.Equal(lines.Length, group.GetProperty("unlinked").GetInt32());
		Assert.Equal(20, group.GetProperty("timed").GetInt32());
		Assert.Equal(9.5m, group.GetProperty("medianMs").GetDecimal());
		Assert.Equal(500, group.GetProperty("p95Ms").GetInt32());
		Assert.Equal(10000, group.GetProperty("maxMs").GetInt32());
		Assert.Equal(2, group.GetProperty("slow").GetInt32());
		Assert.Equal(1, group.GetProperty("over10s").GetInt32());
		Assert.Equal(lines.Length, group.GetProperty("reuseSamples").GetInt32());
		Assert.Equal(0, group.GetProperty("reused").GetInt32());
		Assert.Equal(0, doc.RootElement.GetProperty("rebuilds").GetProperty("tasks").GetInt32());
		Assert.Contains("Slow 2   >=10s 1   unlinked 24", ActivityReport.Format(lines, lines.Length, false).Utf8);
	}

	[Fact]
	public void ReportsMissingAndConflictingStagesWithoutInferringTaskState()
	{
		string Job(int id, string reason, string? detail = null) => $$"""
			{"kind":"rebuild","command":"watch","rebuildId":{{id}},"reason":"{{reason}}",
			 "trigger":"cold start","rebuildDetail":"{{detail}}","elapsedMs":5}
			""";
		string[] lines =
		[
			Job(1, "queued"), Job(1, "queued"), Job(2, "cancelled", "stop"),
			Job(3, "started"), Job(3, "failed", "worker timeout"),
			Job(4, "completed", "index only"), Job(5, "completed", "empty"),
			Job(6, "completed", "directory only"), Job(7, "completed", "ready"),
			Job(7, "failed", "validation"), Job(7, "completed", "ready")
		];
		using var doc = Report(lines);
		Assert.True(doc.RootElement.GetProperty("atLimit").GetBoolean());
		var jobs = doc.RootElement.GetProperty("rebuilds");
		Assert.Equal(7, jobs.GetProperty("tasks").GetInt32());
		Assert.Equal(3, jobs.GetProperty("completed").GetInt32());
		Assert.Equal(1, jobs.GetProperty("failed").GetInt32());
		Assert.Equal(1, jobs.GetProperty("cancelled").GetInt32());
		Assert.Equal(6, jobs.GetProperty("missingQueue").GetInt32());
		Assert.Equal(6, jobs.GetProperty("missingStart").GetInt32());
		Assert.Equal(1, jobs.GetProperty("missingEnd").GetInt32());
		Assert.Equal(1, jobs.GetProperty("conflictingEnds").GetInt32());
		var outcomes = jobs.GetProperty("outcomes");
		foreach (string reason in new[] { "missing end", "conflicting ends" })
		{
			var item = Assert.Single(outcomes.EnumerateArray(), o => o.GetProperty("reason").GetString() == reason);
			Assert.Equal(0, item.GetProperty("timed").GetInt32());
			Assert.Equal(JsonValueKind.Null, item.GetProperty("medianMs").ValueKind);
		}
		var text = ActivityReport.Format(lines, lines.Length, false).Utf8;
		Assert.Contains("Missing in window: queued 6   started 6   end 1", text);
		foreach (string detail in new[] { "index only", "empty", "directory only", "stop", "worker timeout" })
			Assert.Contains($"({detail})", text);
		Assert.DoesNotContain("ready", text);
	}

	[Fact]
	public void RejectsBrokenIdsAndUnsafeFieldsWithoutPartialUpdates()
	{
		string[] lines =
		[
			"""
			{"kind":"foreground","reason":"rebuild trigger","command":"private","trigger":"\u001bprivate",
			 "rebuildId":0,"directoryHit":"true","trackedHits":2147483648,"sampleDrops":9223372036854775807}
			""",
			"""
			{"kind":"foreground","reason":"private","command":"private","elapsedMs":-2,
			 "rebuildId":"10","trackedHits":"1","sampleDrops":1}
			""",
			"""{"kind":"foreground","reason":"after rebuild","trigger":"\ud800","sampleDrops":42}""",
			"""{"kind":"rebuild","command":"watch","reason":"completed","rebuildId":11,"rebuildDetail":"\ud800"}""",
			"""{"kind":"rebuild","command":"watch","reason":"queued","rebuildId":9223372036854775808}""",
			"""{"kind":"rebuild","command":"watch","reason":"private","rebuildId":10,"sampleDrops":-1}""",
			"""{"kind":"rebuild","command":"watch","reason":"failed","rebuildId":-1,"sampleDrops":"2"}""",
			"""
			{"kind":"rebuild","command":"watch","reason":"completed","trigger":"private",
			 "rebuildId":10,"rebuildDetail":"ready: private","elapsedMs":1e300}
			"""
		];
		foreach (bool json in new[] { true, false })
		{
			var text = ActivityReport.Format(lines, 100, json).Utf8;
			Assert.DoesNotContain("private", text);
			Assert.DoesNotContain('\u001b', text);
			Assert.Contains("other", text);
		}
		using var doc = Report(lines);
		var report = doc.RootElement;
		Assert.Equal(6, report.GetProperty("loggedEvents").GetInt32());
		Assert.Equal(9223372036854775808m, report.GetProperty("sampleDrops").GetDecimal());
		Assert.Equal(2, report.GetProperty("foregroundEvents").GetInt32());
		Assert.Equal(4, report.GetProperty("rebuildEvents").GetInt32());
		var groups = report.GetProperty("foreground");
		Assert.Equal(1, groups[0].GetProperty("unlinked").GetInt32());
		Assert.All(groups.EnumerateArray(), g =>
		{
			Assert.Equal(0, g.GetProperty("timed").GetInt32());
			Assert.Equal(0, g.GetProperty("reuseSamples").GetInt32());
			Assert.Equal(0, g.GetProperty("reused").GetInt32());
			Assert.Equal(JsonValueKind.Null, g.GetProperty("maxMs").ValueKind);
		});
		var jobs = report.GetProperty("rebuilds");
		Assert.Equal(3, jobs.GetProperty("unlinkedEvents").GetInt32());
		var outcome = Assert.Single(jobs.GetProperty("outcomes").EnumerateArray());
		Assert.Equal(JsonValueKind.Null, outcome.GetProperty("trigger").ValueKind);
		Assert.Equal(JsonValueKind.Null, outcome.GetProperty("rebuildDetail").ValueKind);
		Assert.Equal(JsonValueKind.Null, outcome.GetProperty("p95Ms").ValueKind);
	}
}
