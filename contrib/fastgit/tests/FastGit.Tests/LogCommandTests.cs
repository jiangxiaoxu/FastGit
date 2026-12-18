using System.Text;
using System.Text.Json;

namespace FastGit;

public sealed class LogCommandTests
{
	[Fact]
	public void ReadsUseBoundedLimitsInEitherOptionOrder()
	{
		Assert.Equal((false, 20), LogCommand.Query([], report: false));
		Assert.Equal((true, 20), LogCommand.Query(["--json"], report: false));
		Assert.Equal((false, 1000), LogCommand.Query([], report: true));
		Assert.Equal((true, 1000), LogCommand.Query(["--json"], report: true));
		Assert.Equal((false, 37),
			LogCommand.Query(["--limit", "37"], report: false));
		Assert.Equal((true, 1),
			LogCommand.Query(["--json", "--limit", "1"], report: true));
		Assert.Equal((true, 1000),
			LogCommand.Query(["--limit", "1000", "--json"], report: false));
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
		Assert.Equal(help.Utf8, Local("help", "report").Utf8);
		Assert.Contains("report", Local("capabilities").Utf8);
		Assert.Equal(2, Local("report", "--clear").Code);
		Assert.Equal(2, Local("report", "--path").Code);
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
		Assert.Equal(help.Utf8, Local("help", "logs").Utf8);
		Assert.Contains("logs", Local("capabilities").Utf8);
		foreach (var option in new[] { "--json", "--path", "--clear" })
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
	public void JsonPreservesOrderAndSkipsBrokenRows()
	{
		string[] lines =
		[
			"""{"pid":3,"note":"\u001b[31m"}""", "null", "1", "[]",
			"""{"bad":"\ud800"}""", "{}{}", "{\"partial\":",
			"{\"pid\":7,\"note\":\"\u009b31m\"}"
		];
		var result = LogCommand.Format(lines, true);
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
		Assert.Equal("[]\n", LogCommand.Format([], true).Utf8);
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
		var result = LogCommand.Format(lines, false);
		Assert.Equal("2026-12-14T00:00:00Z       42 ms  " +
			"slow status  gap\n-        - ms  ? ?\n", result.Utf8);
		Assert.Contains("No events", LogCommand.Format([], false).Utf8);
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
		var result = LogCommand.Format(lines, false);
		Assert.Contains("USN missing parent (delete history incomplete)", result.Utf8);
		Assert.Contains("recoveredDeletes=4", result.Utf8);
		Assert.DoesNotContain("private", result.Utf8);
		Assert.DoesNotContain("recoveredDeletes=-", result.Utf8);
		using var doc = JsonDocument.Parse(LogCommand.Format(lines, true).Output);
		Assert.Equal(4, doc.RootElement.GetArrayLength());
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
		var text = LogCommand.Format(lines, false).Utf8;
		Assert.Contains("snapshot expired  renewalBlocker=lfs (temporary name)", text);
		Assert.DoesNotContain("private", text);
		Assert.DoesNotContain("12345678901234", text);
		var json = LogCommand.Format(lines, true);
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
			LogCommand.Format(lines, false).Utf8);
	}
}
