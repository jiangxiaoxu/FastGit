using System.Text.Json;

namespace FastGit;

public sealed class ReportTests
{
	[Fact]
	public void CountsRequestsAcrossVersionsAndSeparatesOverlappingReasons()
	{
		var current = new ActivityEntry("fallback", "status", 1500,
			"worktree changed during query")
		{
			Context = "shared", TreeMs = 20.75, FullScans = 2,
			Forwarded = 1, Gaps = 2, Gap = JournalFence.DeletedDirectory,
			GapDetail = "mixed deletion", Invalidation = "snapshot expired",
			RenewalBlocker = "index", ScanFallback = "special index entries"
		};
		string[] lines =
		[
			JsonSerializer.Serialize(current, ActivityJson.Default.ActivityEntry),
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
		var hit = new ActivityEntry("recovery", "ls-files", 1, "USN delete history verified")
		{
			Context = "shared", RecoveredDeletes = 4
		};
		string[] lines =
		[
			JsonSerializer.Serialize(hit, ActivityJson.Default.ActivityEntry),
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
		Assert.Equal(0, report.GetProperty("loggedRecoveredDeletes").GetInt64());
		Assert.False(report.GetProperty("atLimit").GetBoolean());
		Assert.Equal(0, report.GetProperty("statusScans").GetInt32());
		Assert.Empty(report.GetProperty("reasons").EnumerateArray());
	}
}
