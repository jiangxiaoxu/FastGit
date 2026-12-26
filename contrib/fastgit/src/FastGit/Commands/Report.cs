using System.Text.Json;

namespace FastGit;

internal sealed record ReportReason(string Field, string Reason,
	int Scans, int Forwarded);

internal sealed record EventReason(string Kind, string Command, string Reason,
	string? GapDetail, int Events);

internal sealed record ServiceEvent(string Version, string Reason, string? ServiceDetail,
	int Events, int WithRebuildId, int Unlinked, int EarlierStartsWithoutStop, int KillOnClose,
	int IndexSamples, long? IndexEntriesMax);

internal sealed record MonitoringGroup(string Version, string Kind, string? GapDetail, string? BoundaryDetail,
	string? DeleteStage, int Events, long? InvalidatedEntries, int LargeGaps, int DeleteSamples,
	long? DeleteFiles, long? DeletePending, long? DeleteReused, long? DeleteAttempts,
	decimal? DeleteRetainedBytes, decimal? DeleteLookbackBytes, decimal? DeleteReadBytes,
	long? UsnMissingBytesMax, long? UsnCursorAgeMsMax, long? QueuedWorktreePathsMax, long? QueuedIndexPathsMax);

internal sealed partial class ActivityReport(int limit)
{
	public int Limit { get; } = limit;
	public int LoggedEvents { get; private set; }
	public bool AtLimit => LoggedEvents == Limit;
	private readonly HashSet<string> versions = [];
	public string[] Versions => versions.Order(StringComparer.Ordinal).ToArray();
	public bool MixedVersions => versions.Count > 1;
	private sealed record ServiceRow(string Version, string Reason, string? Detail, long Id,
		long? Run, bool KillOnClose, long? IndexEntries);
	private readonly List<ServiceRow> service = [];
	private readonly Dictionary<string, long> latestStart = [];
	private readonly HashSet<(string, long)> stops = [];
	public ServiceEvent[] Service => service.GroupBy(e => (e.Version, e.Reason, e.Detail))
		.Select(g => new ServiceEvent(g.Key.Version, g.Key.Reason, g.Key.Detail, g.Count(),
			g.Count(e => e.Id > 0), g.Count(e => e.Id > 0 && !jobs.ContainsKey((e.Version, e.Id))),
			g.Count(e => e.Reason == "started" && e.Run is { } run && run != latestStart[e.Version] &&
				!stops.Contains((e.Version, run))), g.Count(e => e.KillOnClose),
			g.Count(e => e.IndexEntries != null), g.Max(e => e.IndexEntries)))
		.OrderBy(e => e.Version, StringComparer.Ordinal)
		.ThenBy(e => e.Reason, StringComparer.Ordinal)
		.ThenBy(e => e.ServiceDetail, StringComparer.Ordinal).ToArray();
	public int CacheEvents { get; private set; }
	public int InvalidationEvents { get; private set; }
	public int RejectedEvents { get; private set; }
	public int BypassEvents { get; private set; }
	public int GapEvents { get; private set; }
	public int LockEvents { get; private set; }
	public decimal CacheMs { get; private set; }
	public int TimedFills { get; private set; }
	public int WorkerFills { get; private set; }
	public decimal WorkerFillMs { get; private set; }
	public long TrackedSkipped { get; private set; }
	public long TrackedVerifySkipped { get; private set; }
	public decimal GitMs { get; private set; }
	public decimal FastGitMs { get; private set; }
	public decimal FastGitClientMs { get; private set; }
	public decimal FastGitTransferMs { get; private set; }
	public decimal FastGitPublishMs { get; private set; }
	private readonly Dictionary<(string, string, string, string?), EventReason> events = [];
	public EventReason[] EventReasons => events.Values
		.OrderBy(r => r.Kind, StringComparer.Ordinal)
		.ThenByDescending(r => r.Events)
		.ThenBy(r => r.Command, StringComparer.Ordinal)
		.ThenBy(r => r.Reason, StringComparer.Ordinal)
		.ThenBy(r => r.GapDetail, StringComparer.Ordinal).ToArray();

	private sealed record MonitoringRow(string Version, string Kind, string? GapDetail,
		string? BoundaryDetail, string? DeleteStage, long? InvalidatedEntries, LogCommand.DeleteCounts? Deletes,
		long? MissingBytes, long? CursorAge, long? Worktree, long? Index);
	private readonly List<MonitoringRow> monitoring = [];
	public MonitoringGroup[] Monitoring => monitoring.GroupBy(e =>
		(e.Version, e.Kind, e.GapDetail, e.BoundaryDetail, e.DeleteStage))
		.Select(g =>
		{
			var k = g.Key;
			int measured = g.Count(e => e.Deletes != null);
			return new MonitoringGroup(k.Version, k.Kind, k.GapDetail, k.BoundaryDetail, k.DeleteStage,
				g.Count(), Total(g.Select(e => e.InvalidatedEntries)),
				g.Count(e => e.Kind == "gap" && e.InvalidatedEntries >= 500000), measured,
				Total(g.Select(e => e.Deletes?.Files)), Total(g.Select(e => e.Deletes?.Pending)),
				Total(g.Select(e => e.Deletes?.Reused)), Total(g.Select(e => e.Deletes?.Attempts)),
				measured == 0 ? null : g.Sum(e => (decimal?)e.Deletes?.RetainedBytes),
				measured == 0 ? null : g.Sum(e => (decimal?)e.Deletes?.LookbackBytes),
				measured == 0 ? null : g.Sum(e => (decimal?)e.Deletes?.ReadBytes),
				g.Max(e => e.MissingBytes), g.Max(e => e.CursorAge), g.Max(e => e.Worktree), g.Max(e => e.Index));
		})
		.OrderByDescending(e => e.InvalidatedEntries)
		.ThenBy(e => e.Version, StringComparer.Ordinal).ThenBy(e => e.Kind, StringComparer.Ordinal)
		.ThenBy(e => e.GapDetail, StringComparer.Ordinal).ThenBy(e => e.BoundaryDetail, StringComparer.Ordinal)
		.ThenBy(e => e.DeleteStage, StringComparer.Ordinal).ToArray();

	// Up to 1000 positive Int64 deltas can exceed Int64 in a damaged log.
	public decimal QueueDrops { get; private set; }
	public decimal LoggedRecoveredDeletes { get; private set; }
	// A single Git invocation can consult several independent caches.
	// Count older status scans separately.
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

	private static string? Text(JsonElement entry, string name) =>
		entry.TryGetProperty(name, out var value) &&
		value.ValueKind == JsonValueKind.String ? value.GetString() : null;

	private void CountEvent(string kind, string command, string reason, string? detail = null)
	{
		var key = (kind, command, reason, detail);
		events.TryGetValue(key, out var prior);
		events[key] = new(kind, command, reason, detail, (prior?.Events ?? 0) + 1);
	}

	private void Add(JsonElement entry)
	{
		string? kind = Text(entry, "kind");
		string? command = Text(entry, "command");
		string version = Text(entry, "version") is { } text && Version.TryParse(text, out var parsed) &&
			parsed.ToString() == text ? text : "unknown";
		if (kind is "foreground" or "rebuild")
			AddRebuildActivity(entry, kind, command, version);
		else if (kind == "usn")
		{
			if (command == "watch" && ActivityEntry.SafeUsnReason(Text(entry, "reason")) is { } reason)
				CountEvent(kind, command, reason);
		}
		else if (kind == "service")
		{
			string? reason = Text(entry, "reason");
			if (command == "watch" && reason is "started" or "stopped")
			{
				// The newest service may still be active. Pair earlier starts
				// with stops anywhere in the window, independent of PID reuse.
				string? detail = ActivityEntry.SafeServiceDetail(Text(entry, "serviceDetail"));
				if (detail == "temporary idle" && reason != "stopped") detail = null;
				long? run = LogCommand.Counter(entry, "serviceId");
				if (run.HasValue)
				{
					if (reason == "started") latestStart[version] = run.Value;
					else stops.Add((version, run.Value));
				}
				service.Add(new(version, reason, detail,
					reason == "started" ? LogCommand.Counter(entry, "rebuildId") ?? 0 : 0, run,
					reason == "started" && Text(entry, "jobObject") == "kill on close",
					reason == "stopped" && detail == "temporary idle" ? LogCommand.Counter(entry, "indexEntries") : null));
			}
		}
		else if (kind is "lock" or "invalidate" or "reject" or "bypass" ||
			kind is "cache" or "gap" && ActivityEntry.IsDataCommand(command))
		{
			string name = kind == "lock" ? ActivityEntry.SafeCommand(command ?? "") :
				ActivityEntry.IsDataCommand(command) ? command! : "other";
			string reason = ActivityEntry.SafeReason(
				(kind == "gap" ? Text(entry, "gap") : null) ?? Text(entry, "reason")) ?? "unknown";
			string? detail = kind == "gap" ? ActivityEntry.SafeGapDetail(Text(entry, "gapDetail")) : null;
			if (kind is "gap" or "invalidate")
			{
				string? boundary = kind == "gap" ? ActivityEntry.SafeBoundaryDetail(Text(entry, "boundaryDetail")) : null;
				string? stage = ActivityEntry.SafeDeleteStage(Text(entry, "deleteStage"));
				var deletes = LogCommand.ReadDeletes(entry);
				long? age = kind == "gap" ? LogCommand.Counter(entry, "usnCursorAgeMs") : null;
				long? worktree = kind == "gap" ? LogCommand.Counter(entry, "queuedWorktreePaths") : null;
				long? index = kind == "gap" ? LogCommand.Counter(entry, "queuedIndexPaths") : null;
				if (boundary != null || stage != null || deletes != null || age != null || worktree != null ||
					index != null || detail?.StartsWith("journal ", StringComparison.Ordinal) == true)
					monitoring.Add(new(version, kind, detail, boundary, stage,
						LogCommand.Counter(entry, "invalidatedEntries"), deletes,
						LogCommand.MissingBytes(entry, detail), age, worktree, index));
			}
			CountEvent(kind, name, reason, detail);
			if (kind == "cache")
			{
				CacheEvents++;
				decimal? elapsed = LogCommand.Milliseconds(entry, "elapsedMs");
				CacheMs += elapsed ?? 0;
				if (reason is "cold fill" or "partial fill" && LogCommand.Counter(entry, "workerPid") > 0)
				{
					WorkerFills++;
					WorkerFillMs += elapsed ?? 0;
					if (name == "tracked")
					{
						// FSCache still performed Git's lookup. Do not count a saved
						// verification as an avoided lookup, or add the two totals.
						if (Text(entry, "trackedMode") == "direct")
							TrackedSkipped += LogCommand.Counter(entry, "trackedSkipped") ?? 0;
						else if (Text(entry, "trackedMode") == "fscache")
							TrackedVerifySkipped += LogCommand.Counter(entry, "trackedVerifySkipped") ?? 0;
					}
				}
				if (name is "tracked" or "directory" && reason is "cold fill" or "partial fill" &&
					LogCommand.ReadFillTiming(entry, elapsed) is { } t)
				{
					TimedFills++;
					GitMs += t.Git;
					FastGitMs += t.FastGit;
					FastGitClientMs += t.Client;
					FastGitTransferMs += t.Transfer;
					FastGitPublishMs += t.Publish;
				}
			}
			else if (kind == "invalidate") InvalidationEvents++;
			else if (kind == "reject") RejectedEvents++;
			else if (kind == "bypass") BypassEvents++;
			else if (kind == "gap") GapEvents++;
			else LockEvents++;
		}
		else
		{
			if (command == "status") AddScan(entry, kind);
			LoggedRecoveredDeletes += LogCommand.RecoveredDeletes(entry);
		}
		QueueDrops += LogCommand.Counter(entry, "queueDrops") ?? 0;
		if (kind != "usn") SampleDrops += LogCommand.Counter(entry, "sampleDrops") ?? 0;
		versions.Add(version);
		LoggedEvents++;
	}

	private void AddScan(JsonElement entry, string? kind)
	{
		bool Positive(string name, bool missing = false) =>
			!entry.TryGetProperty(name, out var value) ? missing :
			value.ValueKind == JsonValueKind.Number &&
			value.TryGetInt64(out long n) && n > 0;

		// A full scan may use Git or only stat tracked files. Count
		// requests with measured directory work, including retries,
		// without adding overlapping client and native durations.
		if (kind is "client" or "native" || string.IsNullOrEmpty(Text(entry, "context")) ||
			!entry.TryGetProperty("treeMs", out var tree) ||
			tree.ValueKind != JsonValueKind.Number ||
			!tree.TryGetDecimal(out var ms) || ms is <= 0 or > long.MaxValue)
			return;

		// Read every field before updating totals. A malformed string
		// can still throw when decoded from a valid JSON object.
		string? gap = Text(entry, "gap");
		bool lost = Positive("gaps", gap != null || kind == "gap");
		bool forwarded = Positive("forwarded", kind == "fallback");
		bool aborted = Positive("abortedScans");
		string? fallback = forwarded ? Text(entry, "reason") : null;
		string? invalidation = Text(entry, "invalidation");
		string? scan = Text(entry, "scanFallback");
		string? detail = ActivityEntry.SafeGapDetail(Text(entry, "gapDetail"));
		string? blocker = Text(entry, "renewalBlocker");
		string? renewal = ActivityEntry.SafeRenewalDetail(blocker, Text(entry, "renewalDetail"));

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
		Count("renewalBlocker", ActivityEntry.SafeRenewalBlocker(blocker));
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
			$"Recent worktree events: {LoggedEvents}{capped}. Normal fast hits are omitted."
		];
		if (MixedVersions)
			lines.Add($"Mixed versions: {string.Join(", ", Versions)}. Cache and legacy totals span versions.");
		if (QueueDrops > 0) lines.Add($"Reported queue drops: {QueueDrops}");
		if (SampleDrops > 0) lines.Add($"Reported sample drops: {SampleDrops}");
		if (service.Count > 0)
		{
			lines.Add("Service events in window (a service may still be running or its stop may be missing)");
			foreach (var e in Service)
				lines.Add($"  {e.Events,4}  {e.Reason}" +
					(e.ServiceDetail == null ? "" : $" ({e.ServiceDetail})") + VersionLabel(e.Version) +
					(e.WithRebuildId == 0 ? "" : $"   no matching rebuild {e.Unlinked}/{e.WithRebuildId}") +
					(e.EarlierStartsWithoutStop == 0 ? "" : $"   earlier starts without stop {e.EarlierStartsWithoutStop}") +
					(e.KillOnClose == 0 ? "" : $"   kill-on-close job {e.KillOnClose}") +
					(e.IndexSamples == 0 ? "" : $"   max index entries {e.IndexEntriesMax} (n={e.IndexSamples})"));
		}
		AddRebuildSummary(lines);
		if (events.Count > 0)
		{
			lines.Add($"Cache events {CacheEvents} ({CacheMs:F2} ms)   monitoring gaps {GapEvents}" +
				$"   lock events {LockEvents}");
			if (WorkerFills > 0)
				lines.Add($"  Background fills in this total {WorkerFills} ({WorkerFillMs:F2} ms), separate from foreground Git time.");
			if (TrackedSkipped > 0 || TrackedVerifySkipped > 0)
				lines.Add($"  Skipped by workers   direct checks {TrackedSkipped}   extra FSCache verifications {TrackedVerifySkipped}");
			if (TimedFills > 0)
				lines.Add($"Timed fills {TimedFills}   Git {GitMs:F2} ms   FastGit {FastGitMs:F2} ms" +
					$" (client {FastGitClientMs:F2} ms, transfer {FastGitTransferMs:F2} ms," +
					$" publish {FastGitPublishMs:F2} ms)");
			if (InvalidationEvents + RejectedEvents + BypassEvents > 0)
				lines.Add($"Invalidations {InvalidationEvents}   rejected fills {RejectedEvents}" +
					$"   bypasses {BypassEvents}");
			lines.Add("\nEvents  Kind        Source           Reason");
			foreach (var r in EventReasons)
				lines.Add($"{r.Events,6}  {r.Kind,-10}  {r.Command,-15}  {r.Reason}" +
					(r.GapDetail == null ? "" : $" ({r.GapDetail})"));
			AddMonitoringSummary(lines);
		}
		if (StatusScans > 0)
		{
			lines.Add($"Legacy status requests with directory scans: {StatusScans}");
			lines.Add($"Forwarded to Git after scanning: {ForwardedScans}");
			lines.Add($"Scans with monitoring gaps: {ScansWithGap} ({ForwardedScansWithGap} forwarded)");
			lines.Add($"Directory scan time: {TreeMs:F2} ms ({ForwardedTreeMs:F2} ms before forwarding)");
		}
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

	private string VersionLabel(string version) => MixedVersions ? $"  [{version}]" : "";

	private void AddMonitoringSummary(List<string> lines)
	{
		if (monitoring.Count == 0) return;
		lines.Add("Monitoring details (totals and independent maxima by stage)");
		foreach (var g in Monitoring)
		{
			lines.Add($"{g.Events,6}  {g.Kind}" + (g.GapDetail == null ? "" : $" ({g.GapDetail})") +
				(g.BoundaryDetail == null ? "" : $"  boundary {g.BoundaryDetail}") +
				(g.DeleteStage == null ? "" : $"  delete {g.DeleteStage}") + VersionLabel(g.Version) +
				(g.InvalidatedEntries == null ? "" : $"  invalidated {g.InvalidatedEntries}") +
				(g.LargeGaps == 0 ? "" : $"  gaps >=500000 entries {g.LargeGaps}"));
			if (g.UsnMissingBytesMax != null || g.UsnCursorAgeMsMax != null ||
				g.QueuedWorktreePathsMax != null || g.QueuedIndexPathsMax != null)
				lines.Add("        Max" +
					(g.UsnMissingBytesMax == null ? "" : $"  missing bytes {g.UsnMissingBytesMax}") +
					(g.UsnCursorAgeMsMax == null ? "" : $"  cursor age {g.UsnCursorAgeMsMax} ms") +
					(g.QueuedWorktreePathsMax == null ? "" : $"  queued worktree {g.QueuedWorktreePathsMax}") +
					(g.QueuedIndexPathsMax == null ? "" : $"  queued index {g.QueuedIndexPathsMax}"));
			if (g.DeleteSamples == 0) continue;
			lines.Add($"        Delete history (n={g.DeleteSamples})  files {g.DeleteFiles}  pending {g.DeletePending}" +
				$"  reused {g.DeleteReused}  attempts {g.DeleteAttempts}");
			lines.Add($"        Bytes  retained {g.DeleteRetainedBytes}  lookback {g.DeleteLookbackBytes}  read {g.DeleteReadBytes}");
		}
	}
}
