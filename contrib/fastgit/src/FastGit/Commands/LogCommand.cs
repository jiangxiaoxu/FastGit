using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace FastGit;

internal enum LogFormat { Text, Json, JsonLines }

internal static class LogCommand
{
	private static readonly string[] Counters =
	[
		"generation", "changedPaths", "invalidatedEntries",
		"dirtyViews", "droppedViews", "queueDrops"
	];

	public static Result Run(Route route)
	{
		string command = route.Args[0];
		bool report = command == "report";
		var args = route.Args.AsSpan(1);
		var query = Query(args, report);
		if (query == null && (report || args is not ["--clear" or "--path"]))
			return Result.Failure($"invalid {(report ? "report" : "log")} options. " +
				$"See '{Help.Command} {command} --help'.", 2);

		string root = route.Root;
		if (!Route.IsRoot(root))
			return Result.Failure($"run '{Help.Command} {command}' at " +
				"the worktree root or use -C <root>.");
		if (query is { } read)
		{
			var lines = ActivityLog.Tail(root, read.Limit);
			return report
				? ActivityReport.Format(lines, read.Limit, read.Format == LogFormat.Json)
				: Format(lines, read.Format);
		}
		if (args is ["--clear"])
		{
			ActivityLog.Clear(root);
			return Result.Text("Cleared logs for this worktree.");
		}
		return Result.Text(ActivityLog.PathFor(root));
	}

	internal static (LogFormat Format, int Limit)? Query(ReadOnlySpan<string> args,
		bool report)
	{
		var format = args switch
		{
			["--json", ..] or [.., "--json"] => LogFormat.Json,
			["--jsonl", ..] or [.., "--jsonl"] when !report => LogFormat.JsonLines,
			_ => LogFormat.Text
		};
		if (format != LogFormat.Text)
			args = args[0] is "--json" or "--jsonl" ? args[1..] : args[..^1];
		if (args.IsEmpty) return (format, report ? 1000 : 20);
		if (args is ["--limit", var n] &&
			int.TryParse(n, NumberStyles.None,
				CultureInfo.InvariantCulture, out int limit) &&
			limit is >= 1 and <= 1000)
			return (format, limit);
		return null;
	}

	internal static Result Format(IReadOnlyList<string> lines, LogFormat format)
	{
		var items = new List<string>(lines.Count);
		Read(lines, entry => items.Add(format == LogFormat.Text ? Summary(entry) : Encode(entry)));
		if (format == LogFormat.Json)
			return Result.Text("[" + string.Join(',', items) + "]");
		if (format == LogFormat.JsonLines && items.Count == 0)
			return Result.Ok([]);
		return Result.Text(items.Count == 0
			? "No events recorded for this worktree."
			: string.Join('\n', items));
	}

	internal static void Read(IReadOnlyList<string> lines, Action<JsonElement> read)
	{
		foreach (var line in lines)
		{
			try
			{
				using var doc = JsonDocument.Parse(line,
					new JsonDocumentOptions { AllowDuplicateProperties = false });
				var entry = doc.RootElement;
				if (entry.ValueKind != JsonValueKind.Object)
					continue;
				read(entry);
			}
			catch (Exception e) when (e is JsonException or
				InvalidOperationException)
			{
				// Skip bad rows and unpaired surrogates.
			}
		}
	}

	internal static long RecoveredDeletes(JsonElement entry)
	{
		if (!entry.TryGetProperty("recoveredDeletes", out var value) ||
			value.ValueKind != JsonValueKind.Number ||
			!value.TryGetInt64(out long count) || count <= 0) return 0;
		// Only a daemon query can verify delayed USN deletions.
		if (!entry.TryGetProperty("context", out var context) ||
			context.ValueKind != JsonValueKind.String ||
			context.GetString() is not ("original" or "shared")) return 0;
		if (entry.TryGetProperty("kind", out var kind) &&
			(kind.ValueKind != JsonValueKind.String ||
			 kind.GetString() is "client" or "native" or "lock")) return 0;
		return count;
	}

	internal static long? Counter(JsonElement entry, string name)
	{
		if (!entry.TryGetProperty(name, out var value) ||
			value.ValueKind != JsonValueKind.Number ||
			!value.TryGetInt64(out long count) || count < 0)
			return null;
		return count <= int.MaxValue || name is "generation" or "queueDrops" or "usnStart" or "usnEnd"
			? count : null;
	}

	internal static decimal? Milliseconds(JsonElement entry, string name) =>
		entry.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
		value.TryGetDecimal(out decimal ms) && ms is >= 0 and <= long.MaxValue ? ms : null;

	// New writers balance both totals in hundredths of a millisecond.
	// Never substitute zero for a missing duration in an older or damaged row.
	internal static (decimal Git, decimal FastGit, decimal Client, decimal Transfer, decimal Publish)?
		ReadFillTiming(JsonElement entry, decimal? elapsed) =>
		Milliseconds(entry, "gitMs") is { } git &&
		Milliseconds(entry, "fastGitMs") is { } fastGit && git + fastGit == elapsed &&
		Milliseconds(entry, "fastGitClientMs") is { } client &&
		Milliseconds(entry, "fastGitTransferMs") is { } transfer &&
		Milliseconds(entry, "fastGitPublishMs") is { } publish && client + transfer + publish == fastGit
			? (git, fastGit, client, transfer, publish) : null;

	// Encode each object separately so malformed strings cannot leave
	// partial JSON or unescaped terminal controls in the output.
	private static string Encode(JsonElement entry)
	{
		var bytes = new ArrayBufferWriter<byte>();
		using (var writer = new Utf8JsonWriter(bytes))
		{
			writer.WriteStartObject();
			foreach (var field in entry.EnumerateObject())
				if (ActivityEntry.IsSafeRenewalField(entry, field) &&
					(!Counters.Contains(field.Name) || Counter(entry, field.Name) != null))
					field.WriteTo(writer);
			writer.WriteEndObject();
		}
		return Encoding.UTF8.GetString(bytes.WrittenSpan);
	}

	private static string Summary(JsonElement entry)
	{
		string Field(string name, string fallback = "-")
		{
			if (!entry.TryGetProperty(name, out var value) ||
				value.ValueKind is not (JsonValueKind.String or
					JsonValueKind.Number)) return fallback;
			string text = value.ToString();
			return text.Length <= 256 && text.All(Printable)
				? text : "?";
		}

		string kind = Field("kind");
		string reason = Field("reason", "");
		string? detail = ActivityEntry.SafeGapDetail(Field("gapDetail"));
		string? renewal = ActivityEntry.SafeRenewalDetail(
			Field("renewalBlocker"), Field("renewalDetail"));
		if (detail != null && ActivityEntry.SafeReason(Field("gap")) is { } gap &&
			gap != "other" && gap != reason)
			reason += $"  {gap}";
		long recovered = RecoveredDeletes(entry);
		string line = $"{Field("timeUtc")}  {Field("elapsedMs"),7} ms  " +
			$"{kind} {Field("command")}" +
			(reason.Length == 0 ? "" : $"  {reason}") +
			(detail == null ? "" : $" ({detail})") +
			(renewal == null ? "" : $"  renewalBlocker=lfs ({renewal})") +
			(recovered == 0 ? "" : $"  recoveredDeletes={recovered}");
		if (kind is "cache" or "reject")
		{
			decimal? elapsed = Milliseconds(entry, "elapsedMs");
			if (kind == "cache" && reason == "slow request" && Milliseconds(entry, "gitMs") == 0 &&
				Milliseconds(entry, "fastGitMs") is { } ms && ms == elapsed)
				line += $"  gitMs=0  fastGitMs={ms}";
			else if ((kind == "reject" || reason is "cold fill" or "partial fill") &&
				ReadFillTiming(entry, elapsed) is { } t)
				line += $"  gitMs={t.Git}  fastGitMs={t.FastGit}  fastGitClientMs={t.Client}" +
					$"  fastGitTransferMs={t.Transfer}  fastGitPublishMs={t.Publish}";
		}
		else if (kind == "gap")
		{
			string phase = Field("gapPhase");
			if (phase is "begin" or "lookup" or "publish" or "writer" or "prefetch" or "background")
				line += $"  gapPhase={phase}";
			foreach (string name in new[] { "clientPid", "mixedParents", "usnStart", "usnEnd" })
				if (Counter(entry, name) is { } value)
					line += $"  {name}={value}";
		}
		foreach (string name in Counters)
			if (Counter(entry, name) is { } count)
				line += $"  {name}={count}";
		return line;
	}

	private static bool Printable(char c) =>
		char.GetUnicodeCategory(c) is not (UnicodeCategory.Control or
			UnicodeCategory.Format or UnicodeCategory.LineSeparator
			or UnicodeCategory.ParagraphSeparator);
}
