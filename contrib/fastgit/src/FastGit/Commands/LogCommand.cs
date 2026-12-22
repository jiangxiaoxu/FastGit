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
		"dirtyViews", "droppedViews", "queueDrops", "sampleDrops", "coldInFlight", "scopedParents",
		"usnPages", "usnRecords", "usnParents", "usnLookups", "usnOutsideHits", "usnBudgetMs"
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
		if (name == "rebuildId") return count > 0 ? count : null;
		return count <= int.MaxValue || name is "generation" or "queueDrops" or "sampleDrops" or
			"usnStart" or "usnEnd" ? count : null;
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

	// Older events pass unknown fields through JSON unchanged. Only recognized, valid
	// diagnostics belong in the human-readable fill summary.
	private static bool? ValidFillField(JsonProperty field) => field.Name switch
	{
		"trackedMode" => field.Value.ValueKind == JsonValueKind.String &&
			field.Value.GetString() is "serial" or "direct" or "fscache",
		"directoryRestore" => field.Value.ValueKind == JsonValueKind.String &&
			field.Value.GetString() is "cold" or "restored" or "partial" or "scope" or
				"untracked" or "nested" or "invalid",
		"preloaded" => field.Value.ValueKind is JsonValueKind.True or JsonValueKind.False,
		"pathspecItems" or "trackedHits" or "trackedChecked" or "directoriesVisited" or
			"directoriesReused" or "checksReused" or "prefetched" or "untrackedCandidates" or
			"untrackedHits" or "untrackedNodes" => field.Value.ValueKind == JsonValueKind.Number &&
				field.Value.TryGetInt32(out int value) && value >= 0,
		_ => null
	};

	private static bool ValidWatchField(JsonElement entry, JsonProperty field) => field.Name switch
	{
		"usnReadMs" or "usnResolveMs" => Milliseconds(entry, field.Name) != null,
		"usnTimeoutStage" => field.Value.ValueKind == JsonValueKind.String &&
			ActivityEntry.SafeTimeoutStage(field.Value.GetString()) != null,
		"preloadDetail" => field.Value.ValueKind == JsonValueKind.String &&
			ActivityEntry.SafePreloadDetail(field.Value.GetString()) != null,
		_ => true
	};

	// Foreground and rebuild rows have a closed schema. Validate fields
	// independently so a bad optional measurement cannot hide a good one.
	private static bool ValidField(JsonElement entry, string? kind, JsonProperty field)
	{
		bool rebuild = kind == "rebuild", foreground = kind == "foreground";
		bool sample = rebuild || foreground;
		string name = field.Name;
		var value = field.Value;
		string? Text() => value.ValueKind == JsonValueKind.String ? value.GetString() : null;
		return name switch
		{
			"rebuildId" => (sample || kind is "cache" or "reject" or "gap" or "bypass") && Counter(entry, name) != null,
			"workerPid" => (rebuild || kind is "cache" or "reject") && Counter(entry, name) > 0,
			"triggerPid" => sample && Counter(entry, name) > 0,
			"trigger" => sample && ActivityEntry.SafeTrigger(Text()) != null,
			"rebuildDetail" => rebuild && ActivityEntry.SafeRebuildDetail(Text()) != null,
			"startupMs" or "workerMs" or "validationMs" => rebuild && Milliseconds(entry, name) != null,
			"cleanEntries" or "directoryViews" => rebuild && Counter(entry, name) != null,
			"cacheBeginMs" or "cachePublishMs" => foreground && Milliseconds(entry, name) != null,
			"preloadLstat" or "refreshLstat" => foreground && Counter(entry, name) != null,
			"directoryHit" => foreground && value.ValueKind is JsonValueKind.True or JsonValueKind.False,
			_ when !sample => ActivityEntry.IsSafeRenewalField(entry, field) &&
				ValidWatchField(entry, field) && ValidFillField(field) != false &&
				(!Counters.Contains(name) || Counter(entry, name) != null),
			"kind" => true,
			"timeUtc" => value.ValueKind == JsonValueKind.String && value.TryGetDateTime(out _),
			"version" => Text() is { } version && Version.TryParse(version, out var parsed) &&
				parsed.ToString() == version,
			"command" => rebuild ? Text() == "watch" :
				Text() is { } command && ActivityEntry.SafeCommand(command) == command,
			"reason" => rebuild ? Text() is "queued" or "started" or "completed" or "failed" or "cancelled" :
				Text() is "rebuild trigger" or "rebuild in progress" or "rebuild during command" or
					"after rebuild" or "slow command",
			"pid" => Counter(entry, name) > 0,
			"clientPid" => foreground && Counter(entry, name) > 0,
			"elapsedMs" => Milliseconds(entry, name) != null,
			"queueMs" => rebuild && Milliseconds(entry, name) != null,
			"journal" => rebuild && value.ValueKind is JsonValueKind.True or JsonValueKind.False,
			"indexEntries" or "generation" or "queueDrops" or "sampleDrops" => Counter(entry, name) != null,
			"trackedHits" or "trackedChecked" or "directoriesVisited" => foreground && Counter(entry, name) != null,
			_ => false
		};
	}

	// Encode each object separately so malformed strings cannot leave
	// partial JSON or unescaped terminal controls in the output.
	private static string Encode(JsonElement entry)
	{
		string? kind = entry.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String
			? k.GetString() : null;
		var bytes = new ArrayBufferWriter<byte>();
		using (var writer = new Utf8JsonWriter(bytes))
		{
			writer.WriteStartObject();
			foreach (var field in entry.EnumerateObject())
				if (ValidField(entry, kind, field))
					field.WriteTo(writer);
			writer.WriteEndObject();
		}
		return Encoding.UTF8.GetString(bytes.WrittenSpan);
	}

	private static string SampleSummary(JsonElement entry, string kind)
	{
		string time = "-", elapsed = "-", command = "-", reason = "";
		var details = new StringBuilder();
		foreach (var field in entry.EnumerateObject())
		{
			if (!ValidField(entry, kind, field)) continue;
			string text = field.Value.ValueKind == JsonValueKind.String
				? field.Value.GetString()! : field.Value.GetRawText();
			if (text.Length > 256 || !text.All(Printable)) continue;
			switch (field.Name)
			{
				case "timeUtc": time = text; break;
				case "elapsedMs": elapsed = text; break;
				case "command": command = text; break;
				case "reason": reason = text; break;
				case "kind" or "version" or "rebuildId": break;
				default:
					details.Append("  ").Append(field.Name).Append('=').Append(text);
					break;
			}
		}
		string line = $"{time}  {elapsed,7} ms  {kind} {command}" + (reason.Length == 0 ? "" : $"  {reason}");
		if (Counter(entry, "rebuildId") is { } id) line += $"  rebuildId={id}";
		else if (kind == "rebuild" || reason is "rebuild trigger" or "rebuild in progress" or
			"rebuild during command" or "after rebuild")
			line += "  rebuildId=?";
		return line + details;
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
		if (kind is "rebuild" or "foreground") return SampleSummary(entry, kind);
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
		if (kind is "cache" or "reject" or "gap" or "bypass" && Counter(entry, "rebuildId") is { } id)
		{
			line += $"  rebuildId={id}";
			if (Counter(entry, "pid") is { } pid && pid > 0) line += $"  pid={pid}";
		}
		if (kind is "cache" or "reject")
		{
			if (Counter(entry, "workerPid") is { } worker && worker > 0) line += $"  workerPid={worker}";
			decimal? elapsed = Milliseconds(entry, "elapsedMs");
			if (kind == "cache" && reason == "slow request" && Milliseconds(entry, "gitMs") == 0 &&
				Milliseconds(entry, "fastGitMs") is { } ms && ms == elapsed)
				line += $"  gitMs=0  fastGitMs={ms}";
			else if ((kind == "reject" || reason is "cold fill" or "partial fill") &&
				ReadFillTiming(entry, elapsed) is { } t)
				line += $"  gitMs={t.Git}  fastGitMs={t.FastGit}  fastGitClientMs={t.Client}" +
					$"  fastGitTransferMs={t.Transfer}  fastGitPublishMs={t.Publish}";
			if (kind == "reject" || reason is "cold fill" or "partial fill")
				foreach (var field in entry.EnumerateObject())
					if (ValidFillField(field) == true)
						line += $"  {field.Name}={field.Value}";
		}
		else if (kind == "gap")
		{
			string phase = Field("gapPhase");
			if (phase is "begin" or "lookup" or "publish" or "writer" or "prefetch" or "background")
				line += $"  gapPhase={phase}";
			foreach (string name in new[] { "clientPid", "mixedParents", "usnStart", "usnEnd" })
				if (Counter(entry, name) is { } value)
					line += $"  {name}={value}";
			if (Milliseconds(entry, "usnReadMs") is { } read) line += $"  usnReadMs={read}";
			if (Milliseconds(entry, "usnResolveMs") is { } resolve) line += $"  usnResolveMs={resolve}";
			if (ActivityEntry.SafeTimeoutStage(Field("usnTimeoutStage")) is { } stage)
				line += $"  usnTimeoutStage={stage}";
		}
		else if (kind == "bypass" && ActivityEntry.SafePreloadDetail(Field("preloadDetail")) is { } preload)
			line += $"  preloadDetail={preload}";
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
