using System.Text.Json;

namespace FastGit;

internal sealed record ReportReason(string Field, string Reason,
	int Scans, int Forwarded);

internal sealed class ActivityReport(int limit)
{
	public int Limit { get; } = limit;
	public int LoggedEvents { get; private set; }
	public bool AtLimit => LoggedEvents == Limit;
	// Up to 1000 positive Int64 deltas can exceed Int64 in a damaged log.
	public decimal LoggedRecoveredDeletes { get; private set; }
	public int StatusScans { get; private set; }
	public int AbortedScans { get; private set; }
	public int ForwardedScans { get; private set; }
	public int ScansWithGap { get; private set; }
	public int ForwardedScansWithGap { get; private set; }
	public decimal TreeMs { get; private set; }
	public decimal ForwardedTreeMs { get; private set; }

	private readonly Dictionary<(string, string), ReportReason> counts = [];
	public ReportReason[] Reasons => counts.Values
		.OrderBy(r => r.Field, StringComparer.Ordinal)
		.ThenByDescending(r => r.Scans)
		.ThenBy(r => r.Reason, StringComparer.Ordinal).ToArray();

	internal static Result Format(IReadOnlyList<string> lines, int limit, bool json)
	{
		var report = new ActivityReport(limit);
		LogCommand.Read(lines, report.Add);
		return Result.Text(json
			? JsonSerializer.Serialize(report, Reports.Default.ActivityReport)
			: report.Summary());
	}

	private void Add(JsonElement entry)
	{
		LoggedEvents++;
		AddScan(entry);
		// Any daemon query can drain the journal, even on a fast hit.
		LoggedRecoveredDeletes += LogCommand.RecoveredDeletes(entry);
	}

	private void AddScan(JsonElement entry)
	{
		string? Text(string name) =>
			entry.TryGetProperty(name, out var value) &&
			value.ValueKind == JsonValueKind.String ? value.GetString() : null;

		bool Positive(string name, bool missing = false) =>
			!entry.TryGetProperty(name, out var value) ? missing :
			value.ValueKind == JsonValueKind.Number &&
			value.TryGetInt64(out long n) && n > 0;

		// A full scan may use Git or only stat tracked files. Count
		// requests with measured directory work, including retries,
		// without adding overlapping client and native durations.
		if (Text("command") != "status" || string.IsNullOrEmpty(Text("context")) ||
			!entry.TryGetProperty("treeMs", out var tree) ||
			tree.ValueKind != JsonValueKind.Number ||
			!tree.TryGetDecimal(out var ms) || ms is <= 0 or > long.MaxValue)
			return;

		// Read every field before updating totals. A malformed string
		// can still throw when decoded from a valid JSON object.
		string? kind = Text("kind");
		if (kind is "client" or "native") return;
		string? gap = Text("gap");
		bool lost = Positive("gaps", gap != null || kind == "gap");
		bool forwarded = Positive("forwarded", kind == "fallback");
		bool aborted = Positive("abortedScans");
		string? fallback = forwarded ? Text("reason") : null;
		string? invalidation = Text("invalidation");
		string? scan = Text("scanFallback");
		string? detail = ActivityEntry.SafeGapDetail(Text("gapDetail"));
		string? blocker = Text("renewalBlocker");
		string? renewal = ActivityEntry.SafeRenewalDetail(blocker, Text("renewalDetail"));

		StatusScans++;
		if (aborted) AbortedScans++;
		TreeMs += ms;
		if (lost)
		{
			ScansWithGap++;
			Count("gap", ActivityEntry.SafeReason(gap) ?? "unknown");
			Count("gapDetail", detail);
		}
		if (forwarded)
		{
			ForwardedScans++;
			ForwardedTreeMs += ms;
			if (lost) ForwardedScansWithGap++;
			Count("reason", ActivityEntry.SafeReason(fallback) ?? "unknown");
		}
		Count("invalidation", ActivityEntry.SafeReason(invalidation));
		Count("scanFallback", ActivityEntry.SafeReason(scan));
		if (Observation.IsRenewalBlocker(blocker))
			Count("renewalBlocker", blocker);
		Count("renewalDetail", renewal);

		void Count(string field, string? reason)
		{
			if (reason == null) return;
			var key = (field, reason);
			counts.TryGetValue(key, out var prior);
			counts[key] = new(field, reason, (prior?.Scans ?? 0) + 1,
				(prior?.Forwarded ?? 0) + (forwarded ? 1 : 0));
		}
	}

	private string Summary()
	{
		if (LoggedEvents == 0) return "No events recorded for this worktree.";
		string capped = AtLimit ? " (limit reached)" : "";
		List<string> lines =
		[
			$"Recent worktree events: {LoggedEvents}{capped}. Normal fast hits are omitted.",
			$"Status requests with directory scans: {StatusScans}",
			$"Forwarded to Git after scanning: {ForwardedScans}",
			$"Scans with monitoring gaps: {ScansWithGap} ({ForwardedScansWithGap} forwarded)",
			$"Directory scan time: {TreeMs:F2} ms ({ForwardedTreeMs:F2} ms before forwarding)"
		];
		if (AbortedScans > 0) lines.Add($"Scans stopped early: {AbortedScans}");
		if (LoggedRecoveredDeletes > 0)
			lines.Add($"Recovered USN deletes in logged requests: {LoggedRecoveredDeletes}");
		if (counts.Count > 0)
		{
			lines.Add("\nReasons can overlap across fields.");
			lines.Add("Scans  Forwarded  Field           Reason");
			foreach (var r in Reasons)
				lines.Add($"{r.Scans,5}  {r.Forwarded,9}  {r.Field,-14}  {r.Reason}");
		}
		return string.Join('\n', lines);
	}
}
