using System.Text.Json;

namespace FastGit;

public sealed class ReportTests
{
	[Fact]
	public void CountsDataRequestsIndependentlyOfCommandsAndLockWaits()
	{
		string Cold(string name) => JsonSerializer.Serialize(
			new ActivityEntry("cache", name, 1.25, "cold fill") { ClientPid = 42 },
			ActivityJson.Default.ActivityEntry);
		string[] lines =
		[
			Cold("tracked"), Cold("directory"), Cold("tracked"),
			"""{"kind":"cache","command":"directory","reason":"partial fill","elapsedMs":7}""",
			"""
			{"kind":"gap","command":"watch","gap":"USN missing parent",
			 "gapDetail":"delete history incomplete","elapsedMs":20}
			""",
			"""{"kind":"lock","command":"add","reason":"index lock timeout","elapsedMs":500}"""
		];
		using var doc = JsonDocument.Parse(ActivityReport.Format(lines, 100, true).Output);
		var report = doc.RootElement;
		Assert.Equal(6, report.GetProperty("loggedEvents").GetInt32());
		Assert.Equal(4, report.GetProperty("cacheEvents").GetInt32());
		Assert.Equal(1, report.GetProperty("gapEvents").GetInt32());
		Assert.Equal(1, report.GetProperty("lockEvents").GetInt32());
		Assert.Equal(10.75m, report.GetProperty("cacheMs").GetDecimal());
		Assert.Equal(0, report.GetProperty("statusScans").GetInt32());
		var reasons = report.GetProperty("eventReasons");
		Assert.Equal(5, reasons.GetArrayLength());
		Assert.Equal("tracked", reasons[0].GetProperty("command").GetString());
		Assert.Equal(2, reasons[0].GetProperty("events").GetInt32());
		Assert.Equal("cold fill", reasons[0].GetProperty("reason").GetString());
		var summary = ActivityReport.Format(lines, 100, false).Utf8;
		Assert.Contains("USN missing parent (delete history incomplete)", summary);
		Assert.Contains("index lock timeout", summary);
		Assert.DoesNotContain("Forwarded", summary);
	}

	[Fact]
	public void UntrustedCacheDetailsAndInvalidTimesDoNotReachReports()
	{
		string[] lines =
		[
			"""{"kind":"cache","command":"tracked","reason":"private","elapsedMs":-1}""",
			"""{"kind":"cache","command":"index","reason":"slow request","elapsedMs":1e300}""",
			"""{"kind":"cache","command":"private","reason":"private","elapsedMs":1}""",
			"""{"kind":"gap","command":"watch","gap":"private","gapDetail":"delete in Git metadata: private"}""",
			"""{"kind":"lock","command":"private","reason":"private"}"""
		];
		foreach (bool json in new[] { false, true })
		{
			var result = ActivityReport.Format(lines, 100, json);
			Assert.DoesNotContain("private", result.Utf8);
			Assert.Contains("other", result.Utf8);
			if (!json) continue;
			using var doc = JsonDocument.Parse(result.Output);
			Assert.Equal(0m, doc.RootElement.GetProperty("cacheMs").GetDecimal());
		}
	}

	[Fact]
	public void CountsRequestsAcrossVersionsAndSeparatesOverlappingReasons()
	{
		string[] lines =
		[
			"""
			{"kind":"fallback","command":"status","elapsedMs":1500,"reason":"worktree changed during query",
			 "context":"shared","treeMs":20.75,"fullScans":2,"forwarded":1,"gaps":2,
			 "gap":"USN ambiguous or deleted worktree directory","gapDetail":"mixed deletion",
			 "invalidation":"snapshot expired","renewalBlocker":"index","scanFallback":"special index entries"}
			""",
			"""
			{"version":"0.5.6","command":"status","context":"original",
			 "treeMs":0.25,"gaps":1,"gap":"USN ambiguous or deleted worktree directory",
			 "invalidation":"USN ambiguous or deleted worktree directory"}
			""",
			"""
			{"command":"status","context":"shared","kind":"fallback",
			 "treeMs":1,"abortedScans":2,"reason":"baseline changed during scan"}
			""",
			"""
			{"command":"status","context":"shared","treeMs":2.1,
			 "invalidation":"snapshot expired","renewalBlocker":"lfs","renewalDetail":"temporary name"}
			""",
			"""{"command":"status","context":"shared","treeMs":0,"fullScans":1,"forwarded":1}""",
			"""{"command":"ls-files","context":"original","treeMs":300}""",
			"""{"command":"status","kind":"client","elapsedMs":2000}""",
			"""{"command":"status","kind":"native","nativeMs":400,"elapsedMs":1900}"""
		];
		var result = ActivityReport.Format(lines, lines.Length, true);
		Assert.Equal(0, result.Code);
		Assert.Empty(result.Error);
		using var doc = JsonDocument.Parse(result.Output);
		var report = doc.RootElement;
		Assert.Equal(lines.Length, report.GetProperty("loggedEvents").GetInt32());
		Assert.True(report.GetProperty("atLimit").GetBoolean());
		Assert.Equal(4, report.GetProperty("statusScans").GetInt32());
		Assert.Equal(1, report.GetProperty("abortedScans").GetInt32());
		Assert.Equal(2, report.GetProperty("forwardedScans").GetInt32());
		Assert.Equal(2, report.GetProperty("scansWithGap").GetInt32());
		Assert.Equal(1, report.GetProperty("forwardedScansWithGap").GetInt32());
		Assert.Equal(24.1m, report.GetProperty("treeMs").GetDecimal());
		Assert.Equal(21.75m, report.GetProperty("forwardedTreeMs").GetDecimal());
		Assert.Contains("Scans stopped early: 1",
			ActivityReport.Format(lines, lines.Length, false).Utf8);

		Check("gap", JournalFence.DeletedDirectory, 2, 1);
		Check("gapDetail", "mixed deletion", 1, 1);
		Check("invalidation", JournalFence.DeletedDirectory, 1, 0);
		Check("invalidation", "snapshot expired", 2, 1);
		Check("renewalBlocker", "index", 1, 1);
		Check("renewalBlocker", "lfs", 1, 0);
		Check("renewalDetail", "temporary name", 1, 0);
		Check("scanFallback", "special index entries", 1, 1);
		Check("reason", "worktree changed during query", 1, 1);

		void Check(string field, string reason, int scans, int forwarded)
		{
			var row = Assert.Single(report.GetProperty("reasons").EnumerateArray(),
				r => r.GetProperty("field").GetString() == field &&
				r.GetProperty("reason").GetString() == reason);
			Assert.Equal(scans, row.GetProperty("scans").GetInt32());
			Assert.Equal(forwarded, row.GetProperty("forwarded").GetInt32());
		}
	}

	[Fact]
	public void CorruptAndUnknownFieldsCannotLeakIntoReports()
	{
		string[] lines =
		[
			"null", "[]", "{bad", "{}",
			"""{"command":"status","context":true,"treeMs":1}""",
			"""{"command":"status","context":"shared","treeMs":"5"}""",
			"""{"command":"status","context":"shared","treeMs":1e300}""",
			"""{"command":"status","context":"shared","treeMs":-5}""",
			"""{"command":"status","context":"shared","treeMs":5,"gap":"\ud800"}""",
			"""
			{"command":"status","context":"shared","treeMs":1.23,
			 "forwarded":1,"reason":"private-path","gap":"\u001b[31mprivate",
			 "invalidation":"Git metadata: private","gapDetail":"private",
			 "renewalBlocker":"private","renewalDetail":"temporary name","scanFallback":{}}
			""",
			"""
			{"command":"status","context":"shared","treeMs":1,
			 "renewalBlocker":"lfs","renewalDetail":"temporary name: private"}
			"""
		];
		foreach (bool json in new[] { false, true })
		{
			var text = ActivityReport.Format(lines, 1000, json).Utf8;
			Assert.DoesNotContain("private", text);
			Assert.DoesNotContain("temporary name", text);
			Assert.DoesNotContain('\u001b', text);
			Assert.Contains("Git metadata changed", text);
			Assert.Contains("other", text);
			if (!json)
			{
				Assert.DoesNotContain("Scans stopped early", text);
				Assert.Contains($"{1.23m:F2} ms before forwarding", text);
				Assert.Contains("1 (1 forwarded)", text);
			}
		}
	}

	[Fact]
	public void CountsLoggedRecoveriesEvenWithoutStatusScans()
	{
		string[] lines =
		[
			"""{"kind":"recovery","command":"ls-files","context":"shared","recoveredDeletes":4}""",
			"""{"command":"status","context":"original","kind":"slow","treeMs":0,"recoveredDeletes":2}""",
			"""
			{"command":"status","context":"original","kind":"gap","treeMs":10,
			 "gaps":1,"gap":"USN missing parent","gapDetail":"delete parent in scope",
			 "recoveredDeletes":3}
			""",
			"""{"command":"status","kind":"native","recoveredDeletes":9}""",
			"""{"command":"status","context":"shared","kind":"client","recoveredDeletes":9}"""
		];
		using var doc = JsonDocument.Parse(ActivityReport.Format(lines, 20, true).Output);
		var report = doc.RootElement;
		Assert.Equal(9, report.GetProperty("loggedRecoveredDeletes").GetInt64());
		Assert.Equal(1, report.GetProperty("statusScans").GetInt32());
		Assert.Equal(1, report.GetProperty("scansWithGap").GetInt32());
		Assert.Equal(10m, report.GetProperty("treeMs").GetDecimal());
		var summary = ActivityReport.Format(lines, 20, false).Utf8;
		Assert.Contains("Recovered USN deletes in logged requests: 9", summary);
		Assert.Contains("delete parent in scope", summary);
	}

	[Fact]
	public void IgnoresInvalidRecoveryCountsAndSumsWithoutWrapping()
	{
		string[] lines =
		[
			"""{"context":"shared","recoveredDeletes":1,"recoveredDeletes":2}""",
			"""{"context":"shared","recoveredDeletes":"3"}""",
			"""{"context":"shared","recoveredDeletes":-4}""",
			"""{"context":"shared","recoveredDeletes":5.5}""",
			"""{"context":"shared","recoveredDeletes":9223372036854775808}""",
			"""{"context":"shared","recoveredDeletes":9223372036854775807}""",
			"""{"context":"shared","recoveredDeletes":1}"""
		];
		using var doc = JsonDocument.Parse(ActivityReport.Format(lines, 20, true).Output);
		Assert.Equal(9223372036854775808m,
			doc.RootElement.GetProperty("loggedRecoveredDeletes").GetDecimal());
	}

	[Fact]
	public void EmptyReportsHaveAStableShape()
	{
		Assert.Contains("No events", ActivityReport.Format([], 1000, false).Utf8);
		using var doc = JsonDocument.Parse(ActivityReport.Format([], 1000, true).Output);
		var report = doc.RootElement;
		Assert.Equal(0, report.GetProperty("loggedEvents").GetInt32());
		Assert.Equal(0, report.GetProperty("cacheEvents").GetInt32());
		Assert.Empty(report.GetProperty("eventReasons").EnumerateArray());
		Assert.Equal(0, report.GetProperty("loggedRecoveredDeletes").GetInt64());
		Assert.False(report.GetProperty("atLimit").GetBoolean());
		Assert.Equal(0, report.GetProperty("statusScans").GetInt32());
		Assert.Empty(report.GetProperty("reasons").EnumerateArray());
	}
}
