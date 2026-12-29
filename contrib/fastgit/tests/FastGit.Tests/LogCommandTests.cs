using System.Text;
using System.Text.Json;

namespace FastGit;

public sealed class LogCommandTests
{
	private static string[] CheckProjection(string[] lines, string[] expected)
	{
		Assert.Equal($"[{string.Join(',', expected)}]\n", LogCommand.Format(lines, LogFormat.Json).Utf8);
		Assert.Equal(string.Join('\n', expected) + "\n", LogCommand.Format(lines, LogFormat.JsonLines).Utf8);
		string text = LogCommand.Format(lines, LogFormat.Text).Utf8;
		Assert.Equal(LogCommand.Format(expected, LogFormat.Text).Utf8, text);
		return text.TrimEnd().Split('\n');
	}

	[Fact]
	public void SessionsAcceptZeroAndKeepTheClientOnForegroundRows()
	{
		string[] valid =
		[
			"""{"kind":"service","sessionId":0}""",
			"""{"kind":"rebuild","sessionId":4}""",
			"""{"kind":"usn","sessionId":4}""",
			"""{"kind":"cache","sessionId":4}""",
			"""{"kind":"foreground","sessionId":4,"clientPid":5,"clientSessionId":0}"""
		];
		var rows = CheckProjection([
			.. valid,
			"""{"kind":"cache","sessionId":-1,"clientPid":5,"clientSessionId":2}""",
			"""{"kind":"service","sessionId":"private"}""",
			"""{"kind":"foreground","sessionId":2147483648,"clientPid":5,"clientSessionId":1.5}""",
			"""{"kind":"foreground","clientPid":0,"clientSessionId":1}"""
		], [
			.. valid,
			"""{"kind":"cache","clientPid":5}""",
			"""{"kind":"service"}""",
			"""{"kind":"foreground","clientPid":5}""",
			"""{"kind":"foreground"}"""
		]);
		Assert.Contains("sessionId=0", rows[0]);
		Assert.All(rows[1..5], row => Assert.Contains("sessionId=4", row));
		Assert.Contains("clientSessionId=0", rows[4]);
	}

	[Fact]
	public void ForegroundMeasurementsKeepObservedZeroesAndUseTheirOwnTimeWindows()
	{
		string[] lines =
		[
			"""{"kind":"foreground","command":"status","elapsedMs":600,"trackedHits":8}""",
			"""{"kind":"foreground","command":"status","elapsedMs":500,"mainThreadCpuMs":502.125,"directoryWalkMs":3,"directoryOpenWarnings":2,"directoryWarningMs":500,"preloadRoute":"mixed","trackedHits":8,"trackedLateHits":8}""",
			"""{"kind":"foreground","command":"diff-files","elapsedMs":600,"mainThreadCpuMs":0,"pathspecItems":2,"pathspecKind":"literal","preloadRoute":"direct","trackedHits":0,"trackedLateHits":0}""",
			"""{"kind":"foreground","elapsedMs":11,"directoryOpenWarnings":0}""",
			"""{"kind":"foreground","elapsedMs":18446744073710,"mainThreadCpuMs":18446744073709.552,"directoryOpenWarnings":2147483647,"directoryWarningMs":0}"""
		];
		var rows = CheckProjection(lines, lines);
		Assert.EndsWith("trackedHits=8", rows[0]);
		Assert.Contains("mainThreadCpuMs=502.125  directoryWalkMs=3  directoryOpenWarnings=2  directoryWarningMs=500", rows[1]);
		Assert.Contains("trackedHits=8  trackedLateHits=8", rows[1]);
		Assert.Contains("mainThreadCpuMs=0  pathspecItems=2  pathspecKind=literal", rows[2]);
		Assert.EndsWith("trackedLateHits=0", rows[2]);
		Assert.EndsWith("directoryOpenWarnings=0", rows[3]);
		Assert.EndsWith("directoryWarningMs=0", rows[4]);
	}

	[Fact]
	public void ForegroundMeasurementsRequireValidEvidenceOnTheSameRow()
	{
		string[] lines =
		[
			"""{"kind":"foreground","elapsedMs":499.999,"mainThreadCpuMs":0,"directoryOpenWarnings":0,"directoryWarningMs":0,"trackedLateHits":0,"preloadRoute":"direct"}""",
			"""{"kind":"foreground","elapsedMs":500,"mainThreadCpuMs":-1,"directoryOpenWarnings":2,"directoryWarningMs":500.001,"trackedHits":2,"trackedLateHits":3,"preloadRoute":"mixed"}""",
			"""{"kind":"foreground","elapsedMs":600,"mainThreadCpuMs":"private","directoryOpenWarnings":2147483648,"directoryWarningMs":1,"trackedHits":2,"trackedLateHits":1,"preloadRoute":"fscache"}""",
			"""{"kind":"foreground","trackedHits":2,"trackedLateHits":1,"preloadRoute":"private"}""",
			"""{"kind":"foreground","elapsedMs":18446744073710,"mainThreadCpuMs":18446744073709.553,"directoryOpenWarnings":1,"directoryWarningMs":18446744073709.553,"trackedHits":2,"trackedLateHits":0}""",
			"""{"kind":"foreground","mainThreadCpuMs":1,"directoryOpenWarnings":1,"directoryWarningMs":0,"preloadRoute":"direct","trackedHits":1,"trackedLateHits":-1,"pathspecKind":"private/path","warning":"private"}""",
			"""{"kind":"foreground","elapsedMs":500,"directoryOpenWarnings":1.5,"directoryWarningMs":"private","trackedLateHits":{},"mainThreadCpuMs":false}""",
			"""{"kind":"cache","reason":"partial fill","elapsedMs":501,"mainThreadCpuMs":1,"directoryOpenWarnings":1,"directoryWarningMs":1,"preloadRoute":"direct","trackedHits":2,"trackedLateHits":1}"""
		];
		CheckProjection(lines,
		[
			"""{"kind":"foreground","elapsedMs":499.999,"directoryOpenWarnings":0,"preloadRoute":"direct"}""",
			"""{"kind":"foreground","elapsedMs":500,"directoryOpenWarnings":2,"trackedHits":2,"preloadRoute":"mixed"}""",
			"""{"kind":"foreground","elapsedMs":600,"trackedHits":2,"trackedLateHits":1,"preloadRoute":"fscache"}""",
			"""{"kind":"foreground","trackedHits":2}""",
			"""{"kind":"foreground","elapsedMs":18446744073710,"directoryOpenWarnings":1,"trackedHits":2}""",
			"""{"kind":"foreground","directoryOpenWarnings":1,"preloadRoute":"direct","trackedHits":1}""",
			"""{"kind":"foreground","elapsedMs":500}""",
			"""{"kind":"cache","reason":"partial fill","elapsedMs":501,"trackedHits":2}"""
		]);
	}

	[Fact]
	public void UsnWatchEventsExposeOnlyFixedReasonsAndQueueDrops()
	{
		string[] reasons = ["requesting", "ready", "denied", "failed", "proven"];
		var valid = reasons.Select(reason => JsonSerializer.Serialize(
			new ActivityEntry("usn", "watch", 0, reason), ActivityJson.Default.ActivityEntry)).ToArray();
		string[] lines =
		[
			.. valid,
			"""{"kind":"usn","command":"watch","reason":"ready","queueDrops":4294967296,"generation":1,"sampleDrops":22,"clientPid":5,"serviceId":4,"deleteStage":"index named","path":"private/file","error":"private"}""",
			"""{"kind":"usn","command":"status","reason":"proven","context":"original","treeMs":5,"recoveredDeletes":4}""",
			"""{"kind":"usn","command":"watch","reason":"private","timeUtc":"private","version":"private","pid":0,"elapsedMs":-1,"queueDrops":-1}"""
		];
		var rows = CheckProjection(lines,
		[
			.. valid,
			"""{"kind":"usn","command":"watch","reason":"ready","queueDrops":4294967296}""",
			"""{"kind":"usn"}""", """{"kind":"usn","command":"watch"}"""
		]);
		for (int i = 0; i < reasons.Length; i++)
			Assert.Contains($"usn watch  {reasons[i]}", rows[i]);
		Assert.EndsWith("queueDrops=4294967296", rows[^3]);
		using var doc = JsonDocument.Parse(ActivityReport.Format(lines, 100, true).Output);
		var report = doc.RootElement;
		var events = report.GetProperty("eventReasons").EnumerateArray().ToArray();
		Assert.Equal(reasons.Length, events.Length);
		foreach (string reason in reasons)
		{
			var e = Assert.Single(events, row => row.GetProperty("reason").GetString() == reason);
			Assert.Equal("usn", e.GetProperty("kind").GetString());
			Assert.Equal("watch", e.GetProperty("command").GetString());
			Assert.Equal(reason == "ready" ? 2 : 1, e.GetProperty("events").GetInt32());
		}
		Assert.Equal(4294967296L, report.GetProperty("queueDrops").GetInt64());
		foreach (string name in new[] { "sampleDrops", "statusScans", "loggedRecoveredDeletes", "lockEvents", "cacheEvents" })
			Assert.Equal(0, report.GetProperty(name).GetInt32());
		Assert.Empty(report.GetProperty("service").EnumerateArray());
		Assert.Empty(report.GetProperty("monitoring").EnumerateArray());
		Assert.DoesNotContain("private", report.GetRawText());
	}

	[Fact]
	public void IndexStagesKeepInvalidationsSeparateFromGaps()
	{
		string[] lines =
		[
			"""{"kind":"invalidate","command":"watch","deleteStage":"index sampled"}""",
			"""{"kind":"invalidate","command":"watch","deleteStage":"index named"}""",
			"""{"kind":"gap","command":"watch","deleteStage":"index named"}""",
			"""{"kind":"invalidate","command":"watch","deleteStage":"index named private"}"""
		];
		var rows = CheckProjection(lines, [.. lines[..3], """{"kind":"invalidate","command":"watch"}"""]);
		Assert.EndsWith("deleteStage=index sampled", rows[0]);
		Assert.EndsWith("deleteStage=index named", rows[1]);
		using var doc = JsonDocument.Parse(ActivityReport.Format(lines, 100, true).Output);
		var groups = doc.RootElement.GetProperty("monitoring").EnumerateArray()
			.Select(g => (g.GetProperty("kind").GetString(), g.GetProperty("deleteStage").GetString())).ToArray();
		Assert.Equal(3, groups.Length);
		Assert.Contains(("invalidate", "index sampled"), groups);
		Assert.Contains(("invalidate", "index named"), groups);
		Assert.Contains(("gap", "index named"), groups);
	}

	[Fact]
	public void MonitoringSeparatesSecondaryFailuresFromSuccessfulHistoryAndPreservesWideTotals()
	{
		const string gap = """
			{"kind":"gap","command":"watch","version":"0.5.36","gapDetail":"mixed sibling","boundaryDetail":"attributes",
			 "invalidatedEntries":500000,"deleteStage":"link window","deleteFiles":4,"deletePending":0,
			 "deleteReused":0,"deleteAttempts":2,"deleteRetainedBytes":4294967296,"deleteLookbackBytes":4000000000,
			 "deleteReadBytes":9223372036854775807}
			""";
		const string recovered = """
			{"kind":"invalidate","command":"watch","version":"0.5.36","invalidatedEntries":0,"deleteStage":"memory",
			 "deleteFiles":4,"deletePending":1,"deleteReused":4,"deleteAttempts":0,"deleteRetainedBytes":1024,
			 "deleteLookbackBytes":0,"deleteReadBytes":23}
			""";
		string[] lines =
		[
			gap, gap, recovered, gap.Replace("attributes", "sequence").Replace("500000", "4"),
			recovered.Replace("\"deleteReused\":4", "\"deleteReused\":5"),
			"""{"kind":"gap","command":"watch","version":"0.5.35","gapDetail":"mixed sibling","invalidatedEntries":800000}""",
			"""{"kind":"gap","command":"watch","version":"0.5.36","boundaryDetail":"suffix","deleteStage":"verified","deleteFiles":99}"""
		];
		using var doc = JsonDocument.Parse(ActivityReport.Format(lines, 100, true).Output);
		var groups = doc.RootElement.GetProperty("monitoring").EnumerateArray().ToArray();
		Assert.Equal(4, groups.Length);
		var failed = groups.Single(g => g.GetProperty("boundaryDetail").GetString() == "attributes");
		Assert.Equal("mixed sibling", failed.GetProperty("gapDetail").GetString());
		Assert.Equal("link window", failed.GetProperty("deleteStage").GetString());
		Assert.Equal(2, failed.GetProperty("deleteSamples").GetInt32());
		Assert.Equal(2, failed.GetProperty("largeGaps").GetInt32());
		Assert.Equal(1000000, failed.GetProperty("invalidatedEntries").GetInt32());
		Assert.Equal(8589934592L, failed.GetProperty("deleteRetainedBytes").GetInt64());
		Assert.Equal(18446744073709551614m, failed.GetProperty("deleteReadBytes").GetDecimal());
		Assert.Equal(0, failed.GetProperty("deleteReused").GetInt32());
		var memory = groups.Single(g => g.GetProperty("kind").GetString() == "invalidate");
		Assert.Equal(2, memory.GetProperty("events").GetInt32());
		Assert.Equal(1, memory.GetProperty("deleteSamples").GetInt32());
		Assert.Equal(4, memory.GetProperty("deleteReused").GetInt32());
		Assert.Equal(0, memory.GetProperty("deleteAttempts").GetInt32());
		Assert.Equal(23, memory.GetProperty("deleteReadBytes").GetInt32());
		var incomplete = groups.Single(g => g.GetProperty("boundaryDetail").GetString() == "suffix");
		Assert.Equal(0, incomplete.GetProperty("deleteSamples").GetInt32());
		Assert.Equal(JsonValueKind.Null, incomplete.GetProperty("deleteFiles").ValueKind);
		Assert.Equal(JsonValueKind.Null, incomplete.GetProperty("deleteReadBytes").ValueKind);
		string text = ActivityReport.Format(lines, 100, false).Utf8;
		Assert.Contains("(mixed sibling)  boundary attributes  delete link window", text);
		Assert.Contains("files 4  pending 1  reused 4  attempts 0", text);
		var log = LogCommand.Format([gap], LogFormat.Text).Utf8;
		Assert.Contains("boundaryDetail=attributes", log);
		Assert.Contains("deleteStage=link window", log);
		Assert.Contains("deleteReadBytes=9223372036854775807", log);
	}

	[Fact]
	public void LimitsNewLabelsAndCountersToTheirOwningEvents()
	{
		string[] lines =
		[
			"""{"kind":"gap","command":"watch","boundaryDetail":"private/file","deleteStage":"private","deleteReadBytes":"private"}""",
			"""{"kind":"invalidate","command":"watch","boundaryDetail":"ancestry","deleteStage":"memory private","prefetchStage":"read"}""",
			"""{"kind":"cache","command":"directory","reason":"cold fill","boundaryDetail":"capture","deleteStage":"verified","foregroundRejectReason":"capacity"}""",
			"""{"kind":"rebuild","command":"watch","reason":"started","foregroundRejected":3,"foregroundRejectReason":"stale ticket"}""",
			"""{"kind":"foreground","command":"status","prefetchStage":"private","foregroundOffers":22,"workerVerified":0}"""
		];
		foreach (var format in new[] { LogFormat.Json, LogFormat.JsonLines, LogFormat.Text })
		{
			var rendered = LogCommand.Format(lines, format).Utf8;
			foreach (string field in new[] { "private", "deleteStage", "boundaryDetail", "deleteReadBytes",
				"prefetchStage", "foregroundReject", "foregroundOffers", "workerVerified" })
				Assert.DoesNotContain(field, rendered);
		}
		using var doc = JsonDocument.Parse(ActivityReport.Format(lines, 100, true).Output);
		Assert.DoesNotContain("private", doc.RootElement.GetRawText());
		Assert.Empty(doc.RootElement.GetProperty("monitoring").EnumerateArray());
	}

	[Fact]
	public void FullStatsShowOnlyKnownSecondaryBoundaryDetails()
	{
		const string payload = """{"running":true,"pid":72,"lastGapDetail":"mixed sibling","lastBoundaryDetail":"sequence"}""";
		static string Display(string json, params string[] options) =>
			StatsDisplay.Format(["stats", .. options], Encoding.UTF8.GetBytes(json), null).Utf8;
		Assert.Contains("Boundary detail", Display(payload, "--full"));
		Assert.Contains("sequence", Display(payload, "--full", "--json"));
		Assert.Contains("journal overrun", Display(payload.Replace("mixed sibling", "journal overrun"), "--full", "--json"));
		Assert.DoesNotContain("sequence", Display(payload, "--json"));
		string corrupt = payload.Replace("sequence", "unexpected/path").Replace("mixed sibling", "journal overrun: unexpected/path");
		Assert.DoesNotContain("Boundary detail", Display(corrupt, "--full"));
		Assert.DoesNotContain("unexpected/path", Display(corrupt, "--full"));
		Assert.DoesNotContain("unexpected/path", Display(corrupt, "--full", "--json"));
	}

	[Fact]
	public void ReadsUseBoundedLimitsInEitherOptionOrder()
	{
		Assert.Equal((LogFormat.Text, 20), LogCommand.Query([], report: false));
		Assert.Equal((LogFormat.Json, 20), LogCommand.Query(["--json"], report: false));
		Assert.Equal((LogFormat.JsonLines, 20), LogCommand.Query(["--jsonl"], report: false));
		Assert.Equal((LogFormat.Text, 1000), LogCommand.Query([], report: true));
		Assert.Equal((LogFormat.Json, 1000), LogCommand.Query(["--json"], report: true));
		Assert.Equal((LogFormat.Text, 37),
			LogCommand.Query(["--limit", "37"], report: false));
		Assert.Equal((LogFormat.Json, 1),
			LogCommand.Query(["--json", "--limit", "1"], report: true));
		Assert.Equal((LogFormat.Json, 1000),
			LogCommand.Query(["--limit", "1000", "--json"], report: false));
		Assert.Equal((LogFormat.JsonLines, 1),
			LogCommand.Query(["--jsonl", "--limit", "1"], report: false));
		Assert.Equal((LogFormat.JsonLines, 1000),
			LogCommand.Query(["--limit", "1000", "--jsonl"], report: false));
	}

	[Theory]
	[InlineData("--limit")]
	[InlineData("--limit 0")]
	[InlineData("--limit -1")]
	[InlineData("--limit +1")]
	[InlineData("--limit 1001")]
	[InlineData("--limit 4294967297")]
	[InlineData("--limit xyz")]
	[InlineData("--limit 1 --limit 1")]
	[InlineData("--json --json")]
	[InlineData("--jsonl --jsonl")]
	[InlineData("--json --jsonl")]
	[InlineData("--jsonl --json")]
	[InlineData("--jsonl --limit 0")]
	[InlineData("--clear --jsonl")]
	[InlineData("--jsonl --path")]
	[InlineData("--clear --json")]
	[InlineData("--json --path")]
	[InlineData("--path --clear")]
	[InlineData("--limit 10 --clear")]
	[InlineData("--clear --clear")]
	[InlineData("--all")]
	public void InvalidArgumentsFailLocallyBeforeOpeningLogs(string args)
	{
		foreach (string command in new[] { "logs", "report" })
		{
			var result = Local(command, args.Split(' '));
			Assert.Equal(2, result.Code);
			Assert.Empty(result.Output);
			Assert.Contains($"{command} --help",
				Encoding.UTF8.GetString(result.Error));
		}
	}

	[Fact]
	public void ReportIsReadOnlyAndHasLocalHelp()
	{
		var help = Local("report", "--help");
		Assert.Equal(0, help.Code);
		Assert.Contains("--limit", help.Utf8);
		Assert.Contains("default 1000", help.Utf8);
		Assert.DoesNotContain("--jsonl", help.Utf8);
		Assert.Equal(help.Utf8, Local("help", "report").Utf8);
		Assert.Contains("report", Local("capabilities").Utf8);
		Assert.Equal(2, Local("report", "--clear").Code);
		Assert.Equal(2, Local("report", "--path").Code);
		Assert.Equal(2, Local("report", "--jsonl").Code);
		var query = Local("report", "--limit", "5", "--json");
		Assert.Equal(1, query.Code);
		Assert.Empty(query.Output);
		Assert.Contains("worktree root", Encoding.UTF8.GetString(query.Error));
	}

	[Fact]
	public void OnlyHelpWorksOutsideAWorktree()
	{
		var help = Local("logs", "--help");
		Assert.Equal(0, help.Code);
		Assert.Contains("--limit", help.Utf8);
		Assert.Contains("--path", help.Utf8);
		Assert.Contains("--clear", help.Utf8);
		Assert.Contains("--jsonl", help.Utf8);
		Assert.Equal(help.Utf8, Local("help", "logs").Utf8);
		Assert.Contains("logs", Local("capabilities").Utf8);
		foreach (var option in new[] { "--json", "--jsonl", "--path", "--clear" })
		{
			var result = Local("logs", option);
			Assert.Equal(1, result.Code);
			Assert.Empty(result.Output);
			Assert.Contains("worktree root",
				Encoding.UTF8.GetString(result.Error));
		}
	}

	private static Result Local(string topic, params string[] args)
	{
		string missing = Path.Combine(Path.GetTempPath(),
			Guid.NewGuid().ToString("N"));
		var route = Assert.IsType<Route>(Route.Parse(["-C", missing, "self", topic, .. args]));
		return Assert.IsType<Result>(Help.Local(route));
	}

	[Fact]
	public void JsonAndJsonLinesPreserveOrderAndSkipBrokenRows()
	{
		string[] lines =
		[
			"""{"pid":3,"note":"\u001b[31m"}""", "null", "1", "[]",
			"""{"bad":"\ud800"}""", "{}{}", "{\"partial\":",
			"{\"pid\":7,\"note\":\"\u009b31m\"}"
		];
		var result = LogCommand.Format(lines, LogFormat.Json);
		Assert.Equal(0, result.Code);
		Assert.Empty(result.Error);
		Assert.DoesNotContain('\u001b', result.Utf8);
		Assert.DoesNotContain('\u009b', result.Utf8);
		using var doc = JsonDocument.Parse(result.Output);
		var items = doc.RootElement;
		Assert.Equal(2, items.GetArrayLength());
		Assert.Equal(3, items[0].GetProperty("pid").GetInt32());
		Assert.Equal(7, items[1].GetProperty("pid").GetInt32());
		Assert.Equal("\u009b31m",
			items[1].GetProperty("note").GetString());
		Assert.Equal("[]\n", LogCommand.Format([], LogFormat.Json).Utf8);

		var jsonl = LogCommand.Format(lines, LogFormat.JsonLines);
		Assert.Equal(0, jsonl.Code);
		Assert.Empty(jsonl.Error);
		Assert.Equal($"{items[0].GetRawText()}\n{items[1].GetRawText()}\n", jsonl.Utf8);
		Assert.Empty(LogCommand.Format([], LogFormat.JsonLines).Output);
		Assert.Empty(LogCommand.Format(["null", "{bad"], LogFormat.JsonLines).Output);
	}

	[Fact]
	public void CacheLogsShowMeasuredTimesIncludingZeroWithoutInventingMissingParts()
	{
		const string fill = """
			{"kind":"cache","command":"directory","reason":"cold fill","elapsedMs":4,
			 "gitMs":3,"fastGitMs":1,"fastGitClientMs":0,"fastGitTransferMs":0,"fastGitPublishMs":1}
			""";
		string[] lines =
		[
			fill, fill.Replace("cache", "reject").Replace("cold fill", "stale fill"),
			"""{"kind":"cache","command":"index","reason":"slow request","elapsedMs":511,"gitMs":0,"fastGitMs":511}""",
			fill.Replace("fastGitTransferMs", "missing"),
			fill.Replace("fastGitMs\":1", "fastGitMs\":-1"),
			"""{"kind":"cache","command":"tracked","reason":"cold fill","elapsedMs":123}"""
		];
		var rows = LogCommand.Format(lines, LogFormat.Text).Utf8.TrimEnd().Split('\n');
		Assert.Equal(lines.Length, rows.Length);
		const string timing = "gitMs=3  fastGitMs=1  fastGitClientMs=0  fastGitTransferMs=0  fastGitPublishMs=1";
		Assert.EndsWith(timing, rows[0]);
		Assert.EndsWith(timing, rows[1]);
		Assert.EndsWith("gitMs=0  fastGitMs=511", rows[2]);
		Assert.All(rows[3..], row => Assert.DoesNotContain("Ms=", row));
	}

	[Fact]
	public void RebuildAndForegroundLogsKeepRolesTimingsAndMeasuredWorkTogether()
	{
		string[] lines =
		[
			"""
			{"kind":"gap","command":"watch","clientPid":21,"rebuildId":1789000000000012}
			""",
			"""
			{"kind":"rebuild","command":"watch","reason":"queued","elapsedMs":0,"pid":42,
			 "rebuildId":1789000000000012,"trigger":"monitoring gap","triggerPid":21,"startupMs":18.75}
			""",
			"""
			{"kind":"foreground","command":"status","reason":"rebuild trigger","elapsedMs":81.5,
			 "timeUtc":"2026-12-14T00:00:00Z","version":"0.5.29","pid":42,"clientPid":21,
			 "rebuildId":1789000000000012,"trigger":"monitoring gap","indexEntries":60000,
			 "cacheBeginMs":1.25,"cachePublishMs":0,"preloadLstat":53000,"refreshLstat":17,
			 "directoriesVisited":321,"directoryHit":false,"sampleDrops":4294967296}
			""",
			"""
			{"kind":"cache","command":"tracked","reason":"cold fill","elapsedMs":225,"pid":42,"workerPid":32,
			 "rebuildId":1789000000000012,"trackedHits":0,"trackedChecked":60000}
			""",
			"""
			{"kind":"reject","command":"directory","reason":"stale fill","elapsedMs":14,
			 "rebuildId":1789000000000012,"workerPid":32,"directoriesVisited":312}
			""",
			"""
			{"kind":"rebuild","command":"watch","reason":"completed","elapsedMs":250,
			 "rebuildId":1789000000000012,"workerPid":32,"queueMs":0,"workerMs":245,"validationMs":5,
			 "cleanEntries":59993,"directoryViews":0,"journal":true,"rebuildDetail":"ready",
			 "generation":4294967297,"queueDrops":0}
			""",
			"""
			{"kind":"foreground","command":"ls-files","reason":"after rebuild","elapsedMs":10,
			 "rebuildId":1789000000000012,"clientPid":77,"triggerPid":21,"trackedHits":59993,"trackedChecked":7}
			""",
			"""
			{"kind":"bypass","command":"tracked","reason":"journal unavailable","rebuildId":1789000000000012}
			"""
		];
		var rows = LogCommand.Format(lines, LogFormat.Text).Utf8.TrimEnd().Split('\n');
		Assert.Equal(lines.Length, rows.Length);
		Assert.All(rows, row => Assert.Contains("rebuildId=1789000000000012", row));
		Assert.Contains("clientPid=21", rows[0]);
		Assert.Contains("trigger=monitoring gap  triggerPid=21  startupMs=18.75", rows[1]);
		Assert.Equal("2026-12-14T00:00:00Z     81.5 ms  foreground status  rebuild trigger" +
			"  rebuildId=1789000000000012  pid=42  clientPid=21  trigger=monitoring gap  indexEntries=60000" +
			"  cacheBeginMs=1.25  cachePublishMs=0  preloadLstat=53000  refreshLstat=17" +
			"  directoriesVisited=321  directoryHit=false  sampleDrops=4294967296", rows[2]);
		Assert.EndsWith("pid=42  workerPid=32  trackedHits=0  trackedChecked=60000", rows[3]);
		Assert.EndsWith("workerPid=32  directoriesVisited=312", rows[4]);
		Assert.EndsWith("workerPid=32  queueMs=0  workerMs=245  validationMs=5" +
			"  cleanEntries=59993  directoryViews=0  journal=true  rebuildDetail=ready" +
			"  generation=4294967297  queueDrops=0", rows[5]);
		Assert.EndsWith("clientPid=77  triggerPid=21  trackedHits=59993  trackedChecked=7", rows[6]);
		using var expected = JsonDocument.Parse($"[{string.Join(',', lines)}]");
		using var json = JsonDocument.Parse(LogCommand.Format(lines, LogFormat.Json).Output);
		Assert.True(JsonElement.DeepEquals(expected.RootElement, json.RootElement));
		Assert.Equal(string.Concat(json.RootElement.EnumerateArray().Select(row => row.GetRawText() + "\n")),
			LogCommand.Format(lines, LogFormat.JsonLines).Utf8);
	}

	[Fact]
	public void ServiceAndRebuildEventsRetainSignedExitCodesAndMeasuredZeroes()
	{
		ActivityEntry[] events =
		[
			new("service", "watch", 0, "started")
			{
				ServiceDetail = "cold start", TriggerPid = 21, RebuildId = 1,
				ServiceId = 1234567890123456, SystemUptimeMs = 5000000000, JobObject = "kill on close"
			},
			new("rebuild", "watch", 12, "failed")
			{
				RebuildId = 1, TriggerKind = "tracked", TriggerPlan = "tracked only",
				TriggerCommand = ForegroundSamples.CommandName(2), WorkerExitCode = -1073741819,
				OwnerExitCode = 0, ProgressBatches = 2, FirstVerifiedMs = 0, HandoffEntries = 0
			},
			new("service", "watch", 13, "stopped") { ServiceDetail = "retire", ServiceId = 1234567890123456 }
		];
		var lines = events.Select(e => JsonSerializer.Serialize(e, ActivityJson.Default.ActivityEntry)).ToArray();
		Assert.Equal(string.Join('\n', lines) + "\n", LogCommand.Format(lines, LogFormat.JsonLines).Utf8);
		var rows = LogCommand.Format(lines, LogFormat.Text).Utf8.TrimEnd().Split('\n');
		Assert.Contains("service watch  started", rows[0]);
		Assert.Contains("serviceDetail=cold start", rows[0]);
		Assert.Contains("rebuildId=1", rows[0]);
		Assert.Contains("triggerPid=21", rows[0]);
		Assert.Contains("systemUptimeMs=5000000000", rows[0]);
		Assert.Contains("jobObject=kill on close", rows[0]);
		Assert.Contains("serviceId=1234567890123456", rows[0]);
		Assert.Contains("triggerKind=tracked", rows[1]);
		Assert.Contains("triggerPlan=tracked only", rows[1]);
		Assert.Contains("triggerCommand=ls-files", rows[1]);
		Assert.Contains("workerExitCode=-1073741819", rows[1]);
		Assert.Contains("ownerExitCode=0", rows[1]);
		Assert.Contains("progressBatches=2", rows[1]);
		Assert.Contains("firstVerifiedMs=0", rows[1]);
		Assert.Contains("handoffEntries=0", rows[1]);
		Assert.Contains("service watch  stopped", rows[2]);
		Assert.Contains("serviceDetail=retire", rows[2]);
		Assert.Contains("serviceId=1234567890123456", rows[2]);
		Assert.DoesNotContain("rebuildId", rows[2]);
	}

	[Fact]
	public void OnlyTypedServiceAndHandoffEvidenceIsEmitted()
	{
		var visible = LogCommand.Format([
			"""{"kind":"service","reason":"started","jobObject":"private","serviceId":0,"systemUptimeMs":-1,"handoffEntries":1}""",
			"""{"kind":"service","reason":"stopped","jobObject":"none","systemUptimeMs":21,"serviceId":"private"}""",
			"""{"kind":"rebuild","handoffEntries":-1,"systemUptimeMs":0,"serviceId":23,"jobObject":"member"}"""
		], LogFormat.Json).Utf8.Trim();
		Assert.Equal("""[{"kind":"service","reason":"started"},{"kind":"service","reason":"stopped"},{"kind":"rebuild"}]""", visible);
	}

	[Fact]
	public void PrefetchAndCopyCountsNeedAValidTotalOnTheSameRow()
	{
		string[] lines =
		[
			"""{"kind":"foreground","prefetchUnused":0,"untrackedCopied":4}""",
			"""{"kind":"cache","reason":"partial fill","prefetched":2,"prefetchUnused":3,"untrackedEncoded":3,"untrackedCopied":4}""",
			"""{"kind":"foreground","prefetched":2,"untrackedEncoded":3}""",
			"""{"kind":"foreground","prefetchUnused":2,"untrackedCopied":3,"prefetched":2,"untrackedEncoded":3}"""
		];
		string[] expected =
		[
			"""{"kind":"foreground"}""",
			"""{"kind":"cache","reason":"partial fill","prefetched":2,"untrackedEncoded":3}""",
			lines[2], lines[3]
		];
		Assert.Equal(string.Join('\n', expected) + "\n", LogCommand.Format(lines, LogFormat.JsonLines).Utf8);
		Assert.Equal(LogCommand.Format(expected, LogFormat.Text).Utf8, LogCommand.Format(lines, LogFormat.Text).Utf8);
	}

	[Theory]
	[InlineData("index unavailable")]
	[InlineData("ticket invalidated")]
	public void CancelledRebuildsKeepTheInvalidationCause(string detail)
	{
		var entry = new ActivityEntry("rebuild", "watch", 12, "cancelled") { RebuildDetail = detail };
		string line = JsonSerializer.Serialize(entry, ActivityJson.Default.ActivityEntry);
		Assert.Contains($"rebuildDetail={detail}", LogCommand.Format([line], LogFormat.Text).Utf8);
		Assert.Equal(line + "\n", LogCommand.Format([line], LogFormat.JsonLines).Utf8);
		Assert.Null(ActivityEntry.SafeRebuildDetail(detail + " private"));
	}

	[Fact]
	public void InvalidDirectoryAndLifecycleFieldsCannotLeakThroughAnyLogFormat()
	{
		const string query = """
			{"kind":"foreground","command":"status","reason":"slow command","directoryQuery":"status",
			 "directoryDisplay":"private","directoryFallback":"private","pathspecKind":"glob private",
			 "directoryPrefix":1,"directoryWritable":"true","directoryUntracked":null,
			 "directoryWalkMs":-1,"directoryPrepareMs":1e40,"directoryHooksMs":"private",
			 "directoryEncodeMs":0,"directoryPrefetchMs":"private","untrackedVerifyMs":[],"untrackedEncodeMs":{},
			 "untrackedVerified":-1,"untrackedEncoded":2147483648,"triggerKind":"tracked"}
			""";
		string[] lines =
		[
			query, query.Replace("foreground", "cache").Replace("slow command", "partial fill"),
			"""
			{"kind":"rebuild","triggerKind":"tracked private","triggerPlan":"all private","triggerCommand":"add",
			 "workerExitCode":2147483648,"ownerExitCode":-2147483649,"firstVerifiedMs":-1,
			 "progressBatches":0.5,"serviceDetail":"start"}
			""",
			"""
			{"kind":"service","reason":"failed","command":"diff","serviceDetail":"start private",
			 "rebuildId":1,"triggerCommand":"status","workerExitCode":0,"note":"private"}
			"""
		];
		string[] expected =
		[
			"""{"kind":"foreground","command":"status","reason":"slow command","directoryQuery":"status","directoryEncodeMs":0}""",
			"""{"kind":"cache","command":"status","reason":"partial fill","directoryQuery":"status","directoryEncodeMs":0}""",
			"""{"kind":"rebuild"}""", """{"kind":"service"}"""
		];
		Assert.Equal(string.Join('\n', expected) + "\n", LogCommand.Format(lines, LogFormat.JsonLines).Utf8);
		Assert.Equal($"[{string.Join(',', expected)}]\n", LogCommand.Format(lines, LogFormat.Json).Utf8);
		Assert.Equal(LogCommand.Format(expected, LogFormat.Text).Utf8, LogCommand.Format(lines, LogFormat.Text).Utf8);
	}

	[Fact]
	public void UntrustedSamplesLoseOnlyInvalidFieldsWithoutInventingLinksOrChecks()
	{
		string[] lines =
		[
			"""
			{"kind":"foreground","reason":"rebuild in progress","command":"status private","pid":-1,
			 "elapsedMs":"private","timeUtc":"private","version":"private","clientPid":2147483648,
			 "rebuildId":0,"trigger":"manual private","preloadLstat":-1,"refreshLstat":0.5,
			 "cacheBeginMs":-1,"cachePublishMs":"private","trackedHits":null,"trackedChecked":0,
			 "directoryHit":"true","directoriesVisited":"private","sampleDrops":9223372036854775808}
			""",
			"""
			{"kind":"rebuild","command":"status","reason":"after rebuild","rebuildId":-1,
			 "triggerPid":0,"workerPid":"private","startupMs":-1,"queueMs":false,
			 "workerMs":1e40,"validationMs":[],"cleanEntries":-1,"directoryViews":2147483648,
			 "journal":"private","rebuildDetail":"ready private","indexEntries":0}
			""",
			"""
			{"kind":"foreground","command":"diff","reason":"slow command","workerPid":1,
			 "rebuildDetail":"ready","triggerPid":-2,"note":"private","elapsedMs":501}
			""",
			"""{"kind":"cache","rebuildId":9223372036854775808,"workerPid":0,"trigger":"private"}""",
			"""{"kind":"gap","rebuildId":"private","sampleDrops":-1}""",
			"""{"kind":"lock","queueMs":0,"olderField":"kept"}""",
			"""{"kind":"bypass","command":"watch","reason":"activity queue full","sampleDrops":4294967299}"""
		];
		string[] projected =
		[
			"""{"kind":"foreground","reason":"rebuild in progress","trackedChecked":0}""",
			"""{"kind":"rebuild","indexEntries":0}""",
			"""{"kind":"foreground","command":"diff","reason":"slow command","elapsedMs":501}""",
			"""{"kind":"cache"}""", """{"kind":"gap"}""", lines[^2], lines[^1]
		];
		Assert.Equal($"[{string.Join(',', projected)}]\n", LogCommand.Format(lines, LogFormat.Json).Utf8);
		Assert.Equal(string.Join('\n', projected) + "\n", LogCommand.Format(lines, LogFormat.JsonLines).Utf8);
		var rows = LogCommand.Format(lines, LogFormat.Text).Utf8.TrimEnd().Split('\n');
		Assert.Equal("-        - ms  foreground -  rebuild in progress  rebuildId=?  trackedChecked=0", rows[0]);
		Assert.Equal("-        - ms  rebuild -  rebuildId=?  indexEntries=0", rows[1]);
		Assert.EndsWith("501 ms  foreground diff  slow command", rows[2]);
		Assert.All(rows[3..^1], row => Assert.DoesNotContain("=", row));
		Assert.EndsWith("bypass watch  activity queue full  sampleDrops=4294967299", rows[^1]);
	}

	[Fact]
	public void HumanOutputShowsTimingsWithoutTerminalControls()
	{
		string[] lines =
		[
			"{\"timeUtc\":\"2026-12-14T00:00:00Z\"," +
				"\"elapsedMs\":42,\"kind\":\"slow\"," +
				"\"command\":\"status\",\"reason\":\"gap\"}",
			"""{"kind":"bad\u001b[31m","command":"foo\nbar"}""",
			"truncated"
		];
		var result = LogCommand.Format(lines, LogFormat.Text);
		Assert.Equal("2026-12-14T00:00:00Z       42 ms  " +
			"slow status  gap\n-        - ms  ? ?\n", result.Utf8);
		Assert.Contains("No events", LogCommand.Format([], LogFormat.Text).Utf8);
	}

	[Theory]
	[InlineData("mixed parent count")]
	[InlineData("mixed candidate")]
	[InlineData("mixed origin")]
	[InlineData("mixed capture")]
	[InlineData("mixed overlap")]
	[InlineData("mixed staged")]
	[InlineData("mixed sibling")]
	[InlineData("mixed suffix")]
	public void GapDiagnosticsPreserveKnownBranchesAndWideCursors(string detail)
	{
		var entry = new ActivityEntry("gap", "watch", 0, JournalFence.DeletedDirectory)
		{
			GapDetail = detail, GapPhase = "begin", ClientPid = 42, MixedParents = 2,
			UsnStart = 4294967296, UsnEnd = 4294967396
		};
		string[] lines =
		[
			JsonSerializer.Serialize(entry, ActivityJson.Default.ActivityEntry),
			"""{"kind":"gap","gapPhase":"private","mixedParents":-1,"usnStart":"private"}"""
		];
		var text = LogCommand.Format(lines, LogFormat.Text).Utf8;
		Assert.Contains($"({detail})", text);
		Assert.Contains("gapPhase=begin  clientPid=42  mixedParents=2", text);
		Assert.Contains("usnStart=4294967296  usnEnd=4294967396", text);
		foreach (var format in new[] { LogFormat.Json, LogFormat.JsonLines })
			Assert.DoesNotContain("private", LogCommand.Format(lines, format).Utf8);
		Assert.DoesNotContain("private", text);
		Assert.DoesNotContain("mixedParents=-", text);
		Assert.Null(ActivityEntry.SafeGapDetail(detail + ": private"));
	}

	[Fact]
	public void JournalDiagnosticsNeverSubtractAcrossObservationsOrGenerations()
	{
		var gap = new ActivityEntry("gap", "watch", 0, GapReason.JournalDiscontinuity.Text())
		{
			GapDetail = "journal overrun", UsnStart = 7, UsnFirst = 4294967304, UsnEnd = 4294967304,
			UsnCursorAgeMs = 4294967298, QueuedWorktreePaths = 0, QueuedIndexPaths = 3
		};
		string valid = JsonSerializer.Serialize(gap, ActivityJson.Default.ActivityEntry);
		string[] rows =
		[
			valid,
			valid.Replace("journal overrun", "journal changed"),
			"""{"kind":"gap","command":"watch","gapDetail":"journal overrun","usnStart":0,"usnFirst":300}""",
			"""{"kind":"gap","command":"watch","gapDetail":"journal overrun","usnFirst":300,"usnEnd":400}""",
			"""{"kind":"gap","command":"watch","gapDetail":"journal overrun","usnStart":10,"usnFirst":1,"usnEnd":10}""",
			"""{"kind":"gap","command":"watch","gapDetail":"journal overrun","usnStart":1,"usnFirst":9000000000,"usnEnd":1}""",
			"""{"kind":"gap","command":"watch","usnCursorAgeMs":-1,"queuedIndexPaths":2147483648,"queuedWorktreePaths":"invalid"}""",
			"""{"kind":"invalidate","command":"watch","usnFirst":20,"usnEnd":100,"usnCursorAgeMs":540,"queuedIndexPaths":40}"""
		];
		string text = LogCommand.Format(rows, LogFormat.Text).Utf8;
		Assert.Contains("usnCursorAgeMs=4294967298  queuedWorktreePaths=0  queuedIndexPaths=3", text);
		Assert.Contains("missingBytes=4294967297", text);
		Assert.Single(text.Split('\n'), line => line.Contains("missingBytes="));
		foreach (var format in new[] { LogFormat.Json, LogFormat.JsonLines, LogFormat.Text })
		{
			string rendered = LogCommand.Format(rows[6..], format).Utf8;
			foreach (string field in new[] { "usnFirst", "usnEnd", "usnCursorAgeMs", "queuedIndexPaths", "queuedWorktreePaths" })
				Assert.DoesNotContain(field, rendered);
		}
		using var doc = JsonDocument.Parse(ActivityReport.Format(rows, 100, true).Output);
		var groups = doc.RootElement.GetProperty("monitoring").EnumerateArray().ToArray();
		Assert.Equal(3, groups.Length);
		var loss = groups.Single(g => g.GetProperty("usnMissingBytesMax").ValueKind == JsonValueKind.Number);
		Assert.Equal(4294967297, loss.GetProperty("usnMissingBytesMax").GetInt64());
		Assert.Equal(4294967298, loss.GetProperty("usnCursorAgeMsMax").GetInt64());
		Assert.Equal(0, loss.GetProperty("queuedWorktreePathsMax").GetInt32());
		Assert.Equal(3, loss.GetProperty("queuedIndexPathsMax").GetInt32());
		Assert.Contains("missing bytes 4294967297  cursor age 4294967298 ms", ActivityReport.Format(rows, 100, false).Utf8);
	}

	[Fact]
	public void BoundaryAndFillDiagnosticsAcceptOnlyTypedCountersAndKnownValues()
	{
		string[] rows =
		[
			"""{"kind":"gap","usnReadMs":31.52,"usnResolveMs":28,"usnPages":2,"usnRecords":331,"usnParents":5,"usnLookups":3,"usnOutsideHits":2,"usnBudgetMs":12,"usnTimeoutStage":"parents"}""",
			"""{"kind":"gap","usnReadMs":53.25,"usnBudgetMs":53,"usnTimeoutStage":"boundaries"}""",
			"""{"kind":"invalidate","scopedParents":5}""",
			"""{"kind":"bypass","preloadDetail":"worktree"}""",
			"""{"kind":"cache","coldInFlight":0}""",
			"""{"kind":"gap","usnReadMs":"private","usnTimeoutStage":"private","usnLookups":-1,"usnBudgetMs":0.5}""",
			"""{"kind":"bypass","coldInFlight":"private","preloadDetail":"private","scopedParents":-1}"""
		];
		string text = LogCommand.Format(rows, LogFormat.Text).Utf8;
		foreach (string pair in new[] { "usnReadMs=31.52", "usnPages=2", "usnRecords=331",
			"usnParents=5", "usnLookups=3", "usnOutsideHits=2", "usnBudgetMs=12",
			"usnTimeoutStage=parents", "usnTimeoutStage=boundaries", "preloadDetail=worktree",
			"coldInFlight=0", "scopedParents=5" })
			Assert.Contains(pair, text);
		foreach (var format in new[] { LogFormat.JsonLines, LogFormat.Json, LogFormat.Text })
		{
			string rendered = LogCommand.Format(rows, format).Utf8;
			Assert.DoesNotContain("private", rendered);
			Assert.DoesNotContain("-1", rendered);
			Assert.DoesNotContain("0.5", rendered);
		}
	}

	[Fact]
	public void HumanLogsExposeVerifiedCountsAndOnlyKnownGapDetails()
	{
		string[] lines =
		[
			"""
			{"kind":"fallback","command":"status","context":"original",
			 "reason":"worktree changed during query","gap":"USN missing parent",
			 "gapDetail":"delete history incomplete","recoveredDeletes":4}
			""",
			"""{"kind":"gap","gapDetail":"delete history incomplete: private"}""",
			"""{"context":"shared","recoveredDeletes":-1}""",
			"""{"context":"shared","recoveredDeletes":"private"}""",
			"""{"context":"shared","recoveredDeletes":5,"recovered\u0044eletes":6}"""
		];
		var result = LogCommand.Format(lines, LogFormat.Text);
		Assert.Contains("USN missing parent (delete history incomplete)", result.Utf8);
		Assert.Contains("recoveredDeletes=4", result.Utf8);
		Assert.DoesNotContain("private", result.Utf8);
		Assert.DoesNotContain("recoveredDeletes=-", result.Utf8);
		using var doc = JsonDocument.Parse(LogCommand.Format(lines, LogFormat.Json).Output);
		Assert.Equal(4, doc.RootElement.GetArrayLength());
		Assert.Equal("delete history incomplete", doc.RootElement[0].GetProperty("gapDetail").GetString());
		Assert.False(doc.RootElement[1].TryGetProperty("gapDetail", out _));
		Assert.DoesNotContain("incomplete: private", LogCommand.Format(lines, LogFormat.JsonLines).Utf8);
	}

	[Fact]
	public void LogsOnlyPrintValidDiagnosticCountsIncludingZero()
	{
		const string valid =
			"{\"generation\":4294967296,\"changedPaths\":3,\"invalidatedEntries\":2," +
			"\"dirtyViews\":1,\"droppedViews\":0,\"queueDrops\":4}";
		string[] lines =
		[
			valid,
			"""
			{"generation":-1,"changedPaths":2147483648,"invalidatedEntries":"private",
			 "dirtyViews":1.5,"droppedViews":null,"queueDrops":9223372036854775808}
			"""
		];
		var text = LogCommand.Format(lines, LogFormat.Text).Utf8;
		Assert.Contains("generation=4294967296", text);
		Assert.Contains("changedPaths=3", text);
		Assert.Contains("invalidatedEntries=2", text);
		Assert.Contains("dirtyViews=1", text);
		Assert.Contains("droppedViews=0", text);
		Assert.Contains("queueDrops=4", text);
		Assert.DoesNotContain("=", text.Split('\n')[1]);
		Assert.Equal($"[{valid},{{}}]\n", LogCommand.Format(lines, LogFormat.Json).Utf8);
		Assert.Equal($"{valid}\n{{}}\n", LogCommand.Format(lines, LogFormat.JsonLines).Utf8);
	}

	[Fact]
	public void OnlyKnownLfsDetailsAccompanyExpiryLogs()
	{
		string[] lines =
		[
			"""
			{"kind":"baseline","command":"status","elapsedMs":250,"reason":"snapshot expired",
			 "invalidation":"snapshot expired","renewalBlocker":"lfs","renewalDetail":"temporary name"}
			""",
			"""{"reason":"snapshot expired","renewalBlocker":"lfs"}""",
			"""{"renewalBlocker":"lfs","renewalDetail":".git/lfs/tmp/private"}""",
			"""{"renewalBlocker":"index","renewalDetail":"temporary name"}""",
			"""{"renewalBlocker":"private","renewalDetail":"temporary name"}""",
			"""{"renewalDetail":"temporary name"}""",
			"""{"renewalBlocker":"lfs","renewalDetail":12345678901234}"""
		];
		var text = LogCommand.Format(lines, LogFormat.Text).Utf8;
		Assert.Contains("snapshot expired  renewalBlocker=lfs (temporary name)", text);
		Assert.DoesNotContain("private", text);
		Assert.DoesNotContain("12345678901234", text);
		var json = LogCommand.Format(lines, LogFormat.Json);
		Assert.DoesNotContain("private", json.Utf8);
		using var doc = JsonDocument.Parse(json.Output);
		Assert.Equal(lines.Length, doc.RootElement.GetArrayLength());
		var row = Assert.Single(doc.RootElement.EnumerateArray(),
			r => r.TryGetProperty("renewalDetail", out _));
		Assert.Equal("temporary name", row.GetProperty("renewalDetail").GetString());
	}

	[Fact]
	public void HumanOutputBoundsFieldsAndToleratesSchemaChanges()
	{
		string longText = new('Q', 1024);
		string[] lines =
		[
			"{\"reason\":\"" + longText + "\",\"kind\":\"ok\"," +
				"\"command\":{},\"elapsedMs\":null}",
			"""{"command":"a\u2028b","reason":"\u009b31m"}"""
		];
		Assert.Equal("-        - ms  ok -  ?\n-        - ms  - ?  ?\n",
			LogCommand.Format(lines, LogFormat.Text).Utf8);
	}
}
