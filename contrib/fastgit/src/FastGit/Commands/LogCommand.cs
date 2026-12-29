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

	private static readonly string[] DeleteFields =
	[
		"deleteFiles", "deletePending", "deleteReused", "deleteAttempts",
		"deleteRetainedBytes", "deleteLookbackBytes", "deleteReadBytes"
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
		if (name is "rebuildId" or "serviceId") return count > 0 ? count : null;
		if (name == "limitedScans" && count == 0) return null;
		if (name == "trackedLateHits")
			return count <= Counter(entry, "trackedHits") && entry.TryGetProperty("preloadRoute", out var route) &&
				route.ValueKind == JsonValueKind.String && ActivityEntry.SafePreloadRoute(route.GetString()) != null ? count : null;
		if (name is "trackedSkipped" or "trackedVerifySkipped")
		{
			if (count > int.MaxValue || !entry.TryGetProperty("kind", out var kind) ||
				kind.ValueKind != JsonValueKind.String || kind.GetString() is not ("cache" or "reject") ||
				!entry.TryGetProperty("command", out var command) || command.ValueKind != JsonValueKind.String ||
				!command.ValueEquals("tracked") || Counter(entry, "workerPid") is not > 0 ||
				!entry.TryGetProperty("trackedMode", out var mode) || mode.ValueKind != JsonValueKind.String)
				return null;
			if (name == "trackedSkipped") return mode.ValueEquals("direct") ? count : null;
			return mode.ValueEquals("fscache") && count <= Counter(entry, "trackedChecked") ? count : null;
		}
		if (name == "prefetchUnused") return count <= Counter(entry, "prefetched") ? count : null;
		if (name == "untrackedCopied") return count <= Counter(entry, "untrackedEncoded") ? count : null;
		return count <= int.MaxValue || name is "generation" or "queueDrops" or "sampleDrops" or
			"usnStart" or "usnEnd" or "usnFirst" or "usnCursorAgeMs" or "systemUptimeMs" or
			"deleteRetainedBytes" or "deleteLookbackBytes" or "deleteReadBytes" ? count : null;
	}

	// Cursor positions from different journal generations cannot be subtracted.
	internal static long? MissingBytes(JsonElement entry, string? detail) =>
		detail == "journal overrun" && Counter(entry, "usnStart") is { } start &&
		Counter(entry, "usnFirst") is { } first && start < first && first <= Counter(entry, "usnEnd")
			? first - start : null;

	// Each set of counters describes a single observation. Never balance a
	// partial row against a different command, retry or rebuild in a report.
	internal readonly record struct PrefetchCounts(long Candidates, long Planned, long Attempted,
		long Prefetched, long Accepted, long Skipped, long Expired, long Covered, long Scopes, long Invalidated,
		long? Rechecked);

	internal static PrefetchCounts? ReadPrefetch(JsonElement entry) =>
		Counter(entry, "prefetchCandidates") is { } candidates &&
		Counter(entry, "prefetchPlanned") is { } planned && planned > 0 && planned <= candidates &&
		Counter(entry, "prefetchAttempted") is { } attempted &&
		Counter(entry, "prefetchSkipped") is { } skipped && attempted + skipped <= planned &&
		Counter(entry, "prefetched") is { } read && read <= attempted &&
		Counter(entry, "prefetchUnused") is { } unused &&
		Counter(entry, "prefetchAccepted") is { } accepted && accepted <= read && accepted >= read - unused &&
		Counter(entry, "prefetchCovered") is { } covered && covered <= planned &&
		Counter(entry, "prefetchScopes") is { } scopes &&
		Counter(entry, "prefetchInvalidated") is { } invalidated && invalidated <= scopes &&
		Counter(entry, "prefetchExpired") is { } expired
			? new(candidates, planned, attempted, read, accepted, skipped, expired, covered, scopes, invalidated,
				Counter(entry, "prefetchRechecked"))
			: null;

	internal static string? ReadPrefetchStage(JsonElement entry, PrefetchCounts? counts)
	{
		if (!entry.TryGetProperty("prefetchStage", out var value) || value.ValueKind != JsonValueKind.String ||
			ActivityEntry.SafePrefetchStage(value.GetString()) is not { } stage) return null;
		// Reject a contradicted label, but neither infer it nor require new
		// counters to preserve a known stage on an incomplete record.
		return counts is { } p && !ActivityEntry.MatchesPrefetchStage(stage, p.Skipped, p.Prefetched, p.Accepted, p.Expired)
			? null : stage;
	}

	internal readonly record struct ListingsCounts(long Covered, long Scopes, long Invalidated, long Expired,
		long? Rechecked);

	internal static ListingsCounts? ReadListings(JsonElement entry) =>
		Counter(entry, "listingsCovered") is { } covered &&
		Counter(entry, "listingsAvailable") is { } available && available > 0 && covered <= available &&
		Counter(entry, "listingsReused") != null &&
		Counter(entry, "listingsScopes") is { } scopes &&
		Counter(entry, "listingsInvalidated") is { } invalidated && invalidated <= scopes &&
		Counter(entry, "listingsExpired") is { } expired
			? new(covered, scopes, invalidated, expired, Counter(entry, "listingsRechecked")) : null;

	internal readonly record struct SupplementCounts(long Offers, long Batches, long Rejected,
		long ForegroundVerified, long WorkerVerified);

	internal static SupplementCounts? ReadSupplement(JsonElement entry) =>
		Counter(entry, "foregroundOffers") is { } offers &&
		Counter(entry, "foregroundBatches") is { } batches &&
		Counter(entry, "foregroundRejected") is { } rejected && batches + rejected == offers &&
		Counter(entry, "foregroundVerified") is { } foreground && (foreground == 0 || batches > 0) &&
		Counter(entry, "workerVerified") is { } worker
			? new(offers, batches, rejected, foreground, worker) : null;

	internal readonly record struct DeleteCounts(long Files, long Pending, long Reused, long Attempts,
		long RetainedBytes, long LookbackBytes, long ReadBytes);

	internal static DeleteCounts? ReadDeletes(JsonElement entry) =>
		Counter(entry, "deleteFiles") is { } files &&
		Counter(entry, "deletePending") is { } pending &&
		Counter(entry, "deleteReused") is { } reused && reused <= files &&
		Counter(entry, "deleteAttempts") is { } attempts &&
		Counter(entry, "deleteRetainedBytes") is { } retained &&
		Counter(entry, "deleteLookbackBytes") is { } lookback &&
		Counter(entry, "deleteReadBytes") is { } read
			? new(files, pending, reused, attempts, retained, lookback, read) : null;

	private readonly record struct Measurements(bool PrefetchStage, bool Prefetch, bool Listings, bool Supplement,
		long? Rejected, bool Deletes)
	{
		internal static Measurements Read(JsonElement entry, string? kind)
		{
			bool fill = kind is "cache" or "reject" or "foreground";
			var prefetch = fill ? ReadPrefetch(entry) : null;
			bool terminal = kind == "rebuild" && entry.TryGetProperty("reason", out var reason) &&
				reason.ValueKind == JsonValueKind.String && reason.GetString() is "completed" or "failed" or "cancelled";
			return new(fill && ReadPrefetchStage(entry, prefetch) != null, prefetch != null, fill && ReadListings(entry) != null,
				terminal && ReadSupplement(entry) != null, terminal ? Counter(entry, "foregroundRejected") : null,
				kind is "gap" or "invalidate" && ReadDeletes(entry) != null);
		}
	}

	internal static int? ExitCode(JsonElement entry, string name) =>
		entry.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number &&
		value.TryGetInt32(out int code) ? code : null;

	internal static decimal? Milliseconds(JsonElement entry, string name)
	{
		if (!entry.TryGetProperty(name, out var value)) return null;
		decimal? time = Milliseconds(value);
		// These measurements come from UInt64 nanoseconds rounded to three decimal places.
		if (name is "mainThreadCpuMs" or "directoryWarningMs" && time > 18446744073709.552m) return null;
		if (name == "mainThreadCpuMs" && !(Milliseconds(entry, "elapsedMs") >= ActivityEntry.SlowMs)) return null;
		if (name == "directoryWarningMs" && !(Counter(entry, "directoryOpenWarnings") > 0 &&
			time <= Milliseconds(entry, "elapsedMs"))) return null;
		if (name == "preloadMs" && !(time <= Milliseconds(entry, "elapsedMs"))) return null;
		return time;
	}

	private static decimal? Milliseconds(JsonElement value) =>
		value.ValueKind == JsonValueKind.Number &&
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
	private static bool? ValidFillField(JsonElement entry, JsonProperty field, Measurements measured)
	{
		var value = field.Value;
		string? Text() => value.ValueKind == JsonValueKind.String ? value.GetString() : null;
		return field.Name switch
		{
			"trackedMode" => Text() is "serial" or "direct" or "fscache",
			"directoryRestore" => ActivityEntry.SafeDirectoryRestore(Text()) != null,
			"directoryQuery" => ActivityEntry.SafeDirectoryQuery(Text()) != null,
			"directoryDisplay" => ActivityEntry.SafeDirectoryDisplay(Text()) != null,
			"directoryFallback" => ActivityEntry.SafeDirectoryFallback(Text()) != null,
			"prefetchDetail" => ActivityEntry.SafePrefetchDetail(Text()) != null,
			"prefetchStage" => measured.PrefetchStage,
			"prefetchCandidates" or "prefetchPlanned" or "prefetchAttempted" or "prefetchAccepted" or
				"prefetchSkipped" or "prefetchExpired" or "prefetchCovered" or "prefetchScopes" or
				"prefetchInvalidated" => measured.Prefetch,
			"listingsCovered" or "listingsScopes" or "listingsInvalidated" or "listingsExpired" => measured.Listings,
			"prefetchRechecked" => measured.Prefetch && Counter(entry, field.Name) != null,
			"listingsRechecked" => measured.Listings && Counter(entry, field.Name) != null,
			"listingsDetail" => ActivityEntry.SafeListingsDetail(Text()) != null,
			"pathspecKind" => ActivityEntry.SafePathspecKind(Text()) != null,
			"preloaded" or "directoryPrefix" or "directoryWritable" or "directoryUntracked" =>
				value.ValueKind is JsonValueKind.True or JsonValueKind.False,
			"directoryPrepareMs" or "directoryPrefetchMs" or "directoryWalkMs" or "directoryHooksMs" or
				"directoryEncodeMs" or "untrackedVerifyMs" or "untrackedEncodeMs" => Milliseconds(value) != null,
			"prefetchUnused" or "untrackedCopied" or "trackedSkipped" or "trackedVerifySkipped" =>
				Counter(entry, field.Name) != null,
			"pathspecItems" or "trackedHits" or "trackedChecked" or "directoriesVisited" or
				"directoriesReused" or "checksReused" or "listingsAvailable" or "listingsReused" or
				"prefetched" or "untrackedCandidates" or
				"untrackedHits" or "untrackedNodes" or "untrackedVerified" or "untrackedEncoded" =>
					value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int count) && count >= 0,
			_ => null
		};
	}

	private static bool ValidWatchField(JsonElement entry, JsonProperty field) => field.Name switch
	{
		"gapDetail" => field.Value.ValueKind == JsonValueKind.String &&
			ActivityEntry.SafeGapDetail(field.Value.GetString()) != null,
		"gapPhase" => field.Value.ValueKind == JsonValueKind.String &&
			field.Value.GetString() is "begin" or "lookup" or "publish" or "writer" or "prefetch" or "background",
		"usnReadMs" or "usnResolveMs" => Milliseconds(entry, field.Name) != null,
		"usnTimeoutStage" => field.Value.ValueKind == JsonValueKind.String &&
			ActivityEntry.SafeTimeoutStage(field.Value.GetString()) != null,
		"preloadDetail" => field.Value.ValueKind == JsonValueKind.String &&
			ActivityEntry.SafePreloadDetail(field.Value.GetString()) != null,
		_ => true
	};

	// Foreground, rebuild, service and USN rows have a closed schema. Validate fields
	// independently so a bad optional measurement cannot hide a good one.
	private static bool ValidField(JsonElement entry, string? kind, JsonProperty field, Measurements measured)
	{
		bool rebuild = kind == "rebuild", foreground = kind == "foreground", service = kind == "service";
		bool sample = rebuild || foreground, usn = kind == "usn";
		bool job = sample || service && entry.TryGetProperty("reason", out var reason) &&
			reason.ValueKind == JsonValueKind.String && reason.ValueEquals("started");
		string name = field.Name;
		var value = field.Value;
		string? Text() => value.ValueKind == JsonValueKind.String ? value.GetString() : null;
		if (usn && name is not ("kind" or "command" or "reason" or "timeUtc" or "version" or "pid" or "sessionId" or
			"elapsedMs" or "queueDrops")) return false;
		return name switch
		{
			"sessionId" => Counter(entry, name) != null,
			"clientSessionId" => foreground && Counter(entry, "clientPid") > 0 && Counter(entry, name) != null,
			"rebuildId" => (job || kind is "cache" or "reject" or "gap" or "bypass") && Counter(entry, name) != null,
			"workerPid" => (rebuild || kind is "cache" or "reject") && Counter(entry, name) > 0,
			"triggerPid" => job && Counter(entry, name) > 0,
			"trigger" => sample && ActivityEntry.SafeTrigger(Text()) != null,
			"triggerKind" => rebuild && ActivityEntry.SafeTriggerKind(Text()) != null,
			"triggerPlan" => rebuild && ActivityEntry.SafeTriggerPlan(Text()) != null,
			"triggerCommand" => rebuild && ActivityEntry.SafeTriggerCommand(Text()) != null,
			"serviceId" => service && Counter(entry, name) != null,
			"systemUptimeMs" => service && job && Counter(entry, name) != null,
			"jobObject" => service && job && ActivityEntry.SafeJobObject(Text()) != null,
			"serviceDetail" => service && ActivityEntry.SafeServiceDetail(Text()) is { } detail &&
				(detail != "temporary idle" || TemporaryIdle(entry)),
			"rebuildDetail" => rebuild && ActivityEntry.SafeRebuildDetail(Text()) != null,
			"foregroundRejected" => measured.Rejected != null,
			"foregroundOffers" or "foregroundBatches" or
				"foregroundVerified" or "workerVerified" => measured.Supplement,
			"foregroundRejectReason" => measured.Rejected > 0 && ActivityEntry.SafeForegroundRejectReason(Text()) != null,
			"boundaryDetail" => kind == "gap" && ActivityEntry.SafeBoundaryDetail(Text()) != null,
			"usnFirst" => kind == "gap" && Counter(entry, name) <= Counter(entry, "usnEnd"),
			"usnStart" or "usnEnd" or "usnCursorAgeMs" or "queuedWorktreePaths" or "queuedIndexPaths" =>
				kind == "gap" && Counter(entry, name) != null,
			"deleteStage" => kind is "gap" or "invalidate" && ActivityEntry.SafeDeleteStage(Text()) != null,
			_ when DeleteFields.Contains(name) => measured.Deletes,
			"workerExitCode" or "ownerExitCode" => rebuild && ExitCode(entry, name) != null,
			"startupMs" or "workerMs" or "validationMs" or "firstVerifiedMs" => rebuild && Milliseconds(value) != null,
			"cleanEntries" or "directoryViews" or "progressBatches" or "handoffEntries" =>
				rebuild && Counter(entry, name) != null,
			"cacheBeginMs" or "cachePublishMs" or "preloadMs" or "mainThreadCpuMs" or "directoryWarningMs" =>
				foreground && Milliseconds(entry, name) != null,
			"preloadRoute" => foreground && ActivityEntry.SafePreloadRoute(Text()) != null,
			"preloadLstat" or "refreshLstat" or "limitedScans" or "trackedLateHits" or "directoryOpenWarnings" =>
				foreground && Counter(entry, name) != null,
			"directoryHit" => foreground && value.ValueKind is JsonValueKind.True or JsonValueKind.False,
			_ when !sample && !service && !usn => ActivityEntry.IsSafeRenewalField(entry, field) &&
				ValidWatchField(entry, field) && ValidFillField(entry, field, measured) != false &&
				(!Counters.Contains(name) || Counter(entry, name) != null),
			"kind" => true,
			"timeUtc" => value.ValueKind == JsonValueKind.String && value.TryGetDateTime(out _),
			"version" => Text() is { } version && Version.TryParse(version, out var parsed) &&
				parsed.ToString() == version,
			"command" => rebuild || service || usn ? Text() == "watch" :
				Text() is { } command && ActivityEntry.SafeCommand(command) == command,
			"reason" when usn => entry.TryGetProperty("command", out var source) &&
				source.ValueKind == JsonValueKind.String && source.ValueEquals("watch") &&
				ActivityEntry.SafeUsnReason(Text()) != null,
			"reason" => service ? Text() is "started" or "stopped" :
				rebuild ? Text() is "queued" or "started" or "completed" or "failed" or "cancelled" :
				Text() is "rebuild trigger" or "rebuild in progress" or "rebuild during command" or
					"after rebuild" or "slow command",
			"pid" => Counter(entry, name) > 0,
			"clientPid" => foreground && Counter(entry, name) > 0,
			"elapsedMs" => Milliseconds(entry, name) != null,
			"queueMs" => rebuild && Milliseconds(entry, name) != null,
			"journal" => rebuild && value.ValueKind is JsonValueKind.True or JsonValueKind.False,
			"indexEntries" => (!service || TemporaryIdle(entry)) && Counter(entry, name) != null,
			"generation" => !service && Counter(entry, name) != null,
			"queueDrops" or "sampleDrops" => Counter(entry, name) != null,
			_ => foreground && name != "trackedMode" && ValidFillField(entry, field, measured) == true
		};
	}

	private static bool TemporaryIdle(JsonElement entry) =>
		entry.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String &&
		reason.ValueEquals("stopped") && entry.TryGetProperty("serviceDetail", out var detail) &&
		detail.ValueKind == JsonValueKind.String && detail.ValueEquals("temporary idle");

	// Encode each object separately so malformed strings cannot leave
	// partial JSON or unescaped terminal controls in the output.
	private static string Encode(JsonElement entry)
	{
		string? kind = entry.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String
			? k.GetString() : null;
		var measured = Measurements.Read(entry, kind);
		var bytes = new ArrayBufferWriter<byte>();
		using (var writer = new Utf8JsonWriter(bytes))
		{
			writer.WriteStartObject();
			foreach (var field in entry.EnumerateObject())
				if (ValidField(entry, kind, field, measured))
					field.WriteTo(writer);
			writer.WriteEndObject();
		}
		return Encoding.UTF8.GetString(bytes.WrittenSpan);
	}

	private static string SampleSummary(JsonElement entry, string kind)
	{
		string time = "-", elapsed = "-", command = "-", reason = "";
		string? rebuildId = null;
		var details = new StringBuilder();
		var measured = Measurements.Read(entry, kind);
		foreach (var field in entry.EnumerateObject())
		{
			if (!ValidField(entry, kind, field, measured)) continue;
			string text = field.Value.ValueKind == JsonValueKind.String
				? field.Value.GetString()! : field.Value.GetRawText();
			if (text.Length > 256 || !text.All(Printable)) continue;
			switch (field.Name)
			{
				case "timeUtc": time = text; break;
				case "elapsedMs": elapsed = text; break;
				case "command": command = text; break;
				case "reason": reason = text; break;
				case "rebuildId": rebuildId = text; break;
				case "kind" or "version": break;
				default:
					details.Append("  ").Append(field.Name).Append('=').Append(text);
					break;
			}
		}
		string line = $"{time}  {elapsed,7} ms  {kind} {command}" + (reason.Length == 0 ? "" : $"  {reason}");
		if (rebuildId != null) line += $"  rebuildId={rebuildId}";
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
		if (kind is "rebuild" or "foreground" or "service" or "usn") return SampleSummary(entry, kind);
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
		if (Counter(entry, "sessionId") is { } session) line += $"  sessionId={session}";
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
			{
				var measured = Measurements.Read(entry, kind);
				foreach (var field in entry.EnumerateObject())
					if (ValidFillField(entry, field, measured) == true)
						line += $"  {field.Name}={field.Value}";
			}
		}
		else if (kind == "gap")
		{
			if (ActivityEntry.SafeBoundaryDetail(Field("boundaryDetail")) is { } boundary)
				line += $"  boundaryDetail={boundary}";
			string phase = Field("gapPhase");
			if (phase is "begin" or "lookup" or "publish" or "writer" or "prefetch" or "background")
				line += $"  gapPhase={phase}";
			foreach (string name in new[] { "clientPid", "mixedParents", "usnStart", "usnEnd",
				"usnCursorAgeMs", "queuedWorktreePaths", "queuedIndexPaths" })
				if (Counter(entry, name) is { } value)
					line += $"  {name}={value}";
			if (Counter(entry, "usnFirst") is { } first && first <= Counter(entry, "usnEnd"))
			{
				line += $"  usnFirst={first}";
				if (MissingBytes(entry, detail) is { } missing)
					line += $"  missingBytes={missing}";
			}
			if (Milliseconds(entry, "usnReadMs") is { } read) line += $"  usnReadMs={read}";
			if (Milliseconds(entry, "usnResolveMs") is { } resolve) line += $"  usnResolveMs={resolve}";
			if (ActivityEntry.SafeTimeoutStage(Field("usnTimeoutStage")) is { } stage)
				line += $"  usnTimeoutStage={stage}";
		}
		else if (kind == "bypass" && ActivityEntry.SafePreloadDetail(Field("preloadDetail")) is { } preload)
			line += $"  preloadDetail={preload}";
		if (kind is "gap" or "invalidate")
		{
			if (ActivityEntry.SafeDeleteStage(Field("deleteStage")) is { } stage)
				line += $"  deleteStage={stage}";
			if (ReadDeletes(entry) != null)
				foreach (string name in DeleteFields)
					line += $"  {name}={Counter(entry, name)}";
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
