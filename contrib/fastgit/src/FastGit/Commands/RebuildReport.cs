using System.Text.Json;

namespace FastGit;

internal sealed record ActivityTiming(int Timed, decimal? MedianMs, decimal? P95Ms, decimal? MaxMs);

internal sealed record ForegroundGroup(string Version, string Reason, string Command, string? Trigger,
	int Samples, int Timed, decimal? MedianMs, decimal? P95Ms, decimal? MaxMs,
	int Slow, int Over10s, int ReuseSamples, int Reused, int Unlinked,
	int TrackedSamples, int TrackedReused, long? TrackedHits, long? TrackedChecked,
	int TrackedLateSamples, long? TrackedLateHits, int DirectoryWarningSamples, long? DirectoryOpenWarnings,
	long? PreloadLstat, long? RefreshLstat,
	ActivityTiming CacheBegin, ActivityTiming CachePublish, ActivityTiming Preload,
	ActivityTiming MainThreadCpu, ActivityTiming DirectoryWarning,
	int DirectRoutes, int FsCacheRoutes, int MixedRoutes, long? LimitedScans,
	int LongDirectory, int LongPreload, int LongBoth);

internal sealed record RebuildOutcome(string Version, string? Trigger, string Reason, string? RebuildDetail,
	string? TriggerKind, string? TriggerPlan, string? TriggerCommand, int? WorkerExitCode, int? OwnerExitCode,
	int Tasks, int Timed, decimal? MedianMs, decimal? P95Ms, decimal? MaxMs,
	ActivityTiming Startup, ActivityTiming Queue, ActivityTiming Worker, ActivityTiming Validation,
	long? ProgressBatches, ActivityTiming FirstVerified, long? HandoffEntries,
	int SupplementTasks, long? ForegroundOffers, long? ForegroundBatches, long? ForegroundVerified,
	long? ForegroundRejected, string? ForegroundRejectReason, long? WorkerVerified);

internal sealed record RebuildReport(int Tasks, int Queued, int Started, int Completed,
	int Failed, int Cancelled, int MissingQueue, int MissingStart, int MissingEnd,
	int QueuedOnly, int ConflictingEnds, int UnlinkedEvents, RebuildOutcome[] Outcomes);

internal sealed partial class ActivityReport
{
	private sealed record Sample(string Version, long Id, string Reason, string Command, string? Trigger,
		decimal? Elapsed, bool? Reused, decimal? Begin, decimal? Publish,
		long? Hits, long? Checked, long? Preload, long? Refresh,
		long? LateHits, long? OpenWarnings, decimal? MainThreadCpu, decimal? DirectoryWarning,
		decimal? PreloadTime, string? Route, long? LimitedScans, bool LongDirectory, bool LongPreload);

	// Events can arrive out of order. Count a task once even when a stage
	// repeats, and don't pick a winner between conflicting terminal records.
	private sealed class Job(string version)
	{
		public readonly string Version = version;
		public bool Queued, Started;
		public string? Trigger, Kind, Plan, Command, End, Detail;
		public int? WorkerExitCode, OwnerExitCode;
		public long? ProgressBatches, HandoffEntries;
		public LogCommand.SupplementCounts? Supplement;
		public string? RejectReason;
		private long? rejections;
		public decimal? Elapsed, Startup, Queue, Worker, Validation, FirstVerified;

		public void Observe(string reason, string? trigger, string? kind, string? plan, string? command,
			string? detail, decimal? elapsed, JsonElement entry, LogCommand.SupplementCounts? supplement,
			long? rejected, string? rejectReason)
		{
			static string? Merge(string? old, string? value) =>
				old == null || old == value ? value : value == null ? old : "other";

			// Startup and queue time can be repeated on every later stage.
			// Each task contributes at most one value to each distribution.
			Startup ??= LogCommand.Milliseconds(entry, "startupMs");
			Queue ??= LogCommand.Milliseconds(entry, "queueMs");
			Worker ??= LogCommand.Milliseconds(entry, "workerMs");
			Validation ??= LogCommand.Milliseconds(entry, "validationMs");
			FirstVerified ??= LogCommand.Milliseconds(entry, "firstVerifiedMs");
			if (LogCommand.Counter(entry, "progressBatches") is { } batches)
				ProgressBatches = Math.Max(ProgressBatches ?? 0, batches);
			if (LogCommand.Counter(entry, "handoffEntries") is { } entries)
				HandoffEntries = Math.Max(HandoffEntries ?? 0, entries);
			Trigger = Merge(Trigger, trigger);
			Kind = Merge(Kind, kind);
			Plan = Merge(Plan, plan);
			Command = Merge(Command, command);
			int? worker = LogCommand.ExitCode(entry, "workerExitCode");
			int? owner = LogCommand.ExitCode(entry, "ownerExitCode");
			if (reason == "queued") Queued = true;
			else if (reason == "started") Started = true;
			else if (End != null && (End != reason ||
				Detail != null && detail != null && Detail != detail ||
				WorkerExitCode != null && worker != null && WorkerExitCode != worker ||
				OwnerExitCode != null && owner != null && OwnerExitCode != owner ||
				Supplement != null && supplement != null && Supplement != supplement ||
				rejections != null && rejected != null && rejections != rejected ||
				RejectReason != null && rejectReason != null && RejectReason != rejectReason ||
				Elapsed != null && elapsed != null && Elapsed != elapsed))
			{
				End = "conflicting ends";
				Detail = null;
				Elapsed = null;
				Supplement = null;
				rejections = null;
				RejectReason = null;
			}
			else
			{
				End = reason;
				Detail ??= detail;
				Elapsed ??= elapsed;
				Supplement ??= supplement;
				rejections ??= rejected;
				RejectReason ??= rejectReason;
			}
			if (End == "conflicting ends") WorkerExitCode = OwnerExitCode = null;
			else
			{
				WorkerExitCode ??= worker;
				OwnerExitCode ??= owner;
			}
		}
	}

	private readonly List<Sample> samples = [];
	private readonly Dictionary<(string Version, long Id), Job> jobs = [];
	private int unlinkedEvents;
	public decimal SampleDrops { get; private set; }
	public int ForegroundEvents => samples.Count;
	public int RebuildEvents { get; private set; }

	private void AddRebuildActivity(JsonElement entry, string kind, string? command, string version)
	{
		long id = LogCommand.Counter(entry, "rebuildId") ?? 0;
		string? reason = Text(entry, "reason");
		string? trigger = ActivityEntry.SafeTrigger(Text(entry, "trigger"));
		decimal? elapsed = LogCommand.Milliseconds(entry, "elapsedMs");
		if (kind == "foreground")
		{
			if (reason is not ("rebuild trigger" or "rebuild in progress" or "rebuild during command" or
				"after rebuild" or "slow command")) reason = "other";
			long? hits = LogCommand.Counter(entry, "trackedHits");
			bool? directory = entry.TryGetProperty("directoryHit", out var hit) &&
				hit.ValueKind is JsonValueKind.True or JsonValueKind.False ? hit.GetBoolean() : null;
			bool? reused = hits == null && directory == null ? null : hits > 0 || directory == true;
			string name = ActivityEntry.SafeCommand(command ?? "");
			AddDirectory(entry, version, name, elapsed);
			long? preload = LogCommand.Counter(entry, "preloadLstat");
			bool longDirectory = false, longPreload = false;
			if (elapsed is >= 10000)
			{
				// Screen individual samples before aggregating. Prefetch is
				// inside prepare. The two rounded phases can be 1 us over.
				decimal work = (LogCommand.Milliseconds(entry, "directoryWalkMs") ?? 0) +
					(LogCommand.Milliseconds(entry, "directoryPrefetchMs") ?? 0);
				long? entries = LogCommand.Counter(entry, "indexEntries");
				longDirectory = work * 2 >= elapsed && work <= elapsed + 0.001m;
				// lstat calls can repeat. This is a work count, not a timer.
				longPreload = entries > 0 && preload * 2 >= entries;
			}
			samples.Add(new(version, id, reason, name, trigger, elapsed, reused,
				LogCommand.Milliseconds(entry, "cacheBeginMs"), LogCommand.Milliseconds(entry, "cachePublishMs"),
				hits, LogCommand.Counter(entry, "trackedChecked"), preload, LogCommand.Counter(entry, "refreshLstat"),
				LogCommand.Counter(entry, "trackedLateHits"), LogCommand.Counter(entry, "directoryOpenWarnings"),
				LogCommand.Milliseconds(entry, "mainThreadCpuMs"), LogCommand.Milliseconds(entry, "directoryWarningMs"),
				LogCommand.Milliseconds(entry, "preloadMs"), ActivityEntry.SafePreloadRoute(Text(entry, "preloadRoute")),
				LogCommand.Counter(entry, "limitedScans"), longDirectory, longPreload));
			return;
		}

		string? detail = ActivityEntry.SafeRebuildDetail(Text(entry, "rebuildDetail"));
		string? triggerKind = ActivityEntry.SafeTriggerKind(Text(entry, "triggerKind"));
		string? plan = ActivityEntry.SafeTriggerPlan(Text(entry, "triggerPlan"));
		string? source = ActivityEntry.SafeTriggerCommand(Text(entry, "triggerCommand"));
		// These are cumulative contributions reported once at the end of a
		// task. They can include progress invalidated before publication.
		bool terminal = reason is "completed" or "failed" or "cancelled";
		var supplement = terminal ? LogCommand.ReadSupplement(entry) : null;
		// A partial end can still identify the last rejection. Keep the count
		// with the label so a duplicate end reporting zero cannot inherit it.
		long? rejected = terminal ? LogCommand.Counter(entry, "foregroundRejected") : null;
		string? rejectReason = rejected > 0
			? ActivityEntry.SafeForegroundRejectReason(Text(entry, "foregroundRejectReason")) : null;
		RebuildEvents++;
		if (id <= 0 || command != "watch" ||
			reason is not ("queued" or "started" or "completed" or "failed" or "cancelled"))
		{
			unlinkedEvents++;
			return;
		}
		var key = (version, id);
		if (!jobs.TryGetValue(key, out var job)) jobs.Add(key, job = new(version));
		job.Observe(reason, trigger, triggerKind, plan, source, detail, elapsed, entry, supplement, rejected, rejectReason);
	}

	private static long? Total(IEnumerable<long?> values)
	{
		long? total = null;
		foreach (long? value in values)
			if (value.HasValue) total = (total ?? 0) + value.Value;
		return total;
	}

	// Only measured durations contribute. The median averages the middle
	// pair for an even count. P95 uses the nearest rank, ceil(0.95 * n).
	private static ActivityTiming Timing(IEnumerable<decimal?> values)
	{
		var sorted = values.Where(v => v.HasValue).Select(v => v.GetValueOrDefault()).Order().ToArray();
		int n = sorted.Length;
		if (n == 0) return new(0, null, null, null);
		return new(n, (sorted[(n - 1) / 2] + sorted[n / 2]) / 2, sorted[n - 1 - n / 20], sorted[^1]);
	}

	// Join only within a version in this worktree's selected window, never by PID,
	// row order, or the time at which a foreground command exited.
	public ForegroundGroup[] Foreground => samples.GroupBy(s =>
		(s.Version, s.Reason, s.Command, Trigger: s.Trigger ?? jobs.GetValueOrDefault((s.Version, s.Id))?.Trigger))
		.Select(g =>
		{
			var t = Timing(g.Select(s => s.Elapsed));
			int unlinked = g.Key.Reason is "slow command" or "other"
				? 0 : g.Count(s => !jobs.ContainsKey((s.Version, s.Id)));
			return new ForegroundGroup(g.Key.Version, g.Key.Reason, g.Key.Command, g.Key.Trigger,
				g.Count(), t.Timed, t.MedianMs, t.P95Ms, t.MaxMs,
				g.Count(s => s.Elapsed >= ActivityEntry.SlowMs), g.Count(s => s.Elapsed >= 10000),
				g.Count(s => s.Reused.HasValue), g.Count(s => s.Reused == true), unlinked,
				g.Count(s => s.Hits.HasValue), g.Count(s => s.Hits > 0),
				Total(g.Select(s => s.Hits)), Total(g.Select(s => s.Checked)),
				g.Count(s => s.LateHits.HasValue), Total(g.Select(s => s.LateHits)),
				g.Count(s => s.OpenWarnings > 0), Total(g.Select(s => s.OpenWarnings)),
				Total(g.Select(s => s.Preload)), Total(g.Select(s => s.Refresh)),
				Timing(g.Select(s => s.Begin)), Timing(g.Select(s => s.Publish)), Timing(g.Select(s => s.PreloadTime)),
				Timing(g.Select(s => s.MainThreadCpu)), Timing(g.Select(s => s.DirectoryWarning)),
				g.Count(s => s.Route == "direct"), g.Count(s => s.Route == "fscache"), g.Count(s => s.Route == "mixed"),
				Total(g.Select(s => s.LimitedScans)), g.Count(s => s.LongDirectory), g.Count(s => s.LongPreload),
				g.Count(s => s.LongDirectory && s.LongPreload));
		})
		.OrderBy(g => g.Reason switch
		{
			"rebuild trigger" => 0, "rebuild in progress" => 1, "rebuild during command" => 2,
			"after rebuild" => 3, "slow command" => 4, _ => 5
		})
		.ThenBy(g => g.Command, StringComparer.Ordinal)
		.ThenBy(g => g.Trigger, StringComparer.Ordinal)
		.ThenBy(g => g.Version, StringComparer.Ordinal).ToArray();

	public RebuildReport Rebuilds
	{
		get
		{
			var tasks = jobs.Values;
			var outcomes = tasks.GroupBy(j => (j.Version, j.Trigger, Reason: j.End ?? "missing end", j.Detail,
				j.Kind, j.Plan, j.Command, j.WorkerExitCode, j.OwnerExitCode, j.RejectReason))
				.Select(g =>
				{
					var t = Timing(g.Select(j => j.Elapsed));
					var k = g.Key;
					return new RebuildOutcome(k.Version, k.Trigger, k.Reason, k.Detail,
						k.Kind, k.Plan, k.Command, k.WorkerExitCode, k.OwnerExitCode,
						g.Count(), t.Timed, t.MedianMs, t.P95Ms, t.MaxMs,
						Timing(g.Select(j => j.Startup)), Timing(g.Select(j => j.Queue)),
						Timing(g.Select(j => j.Worker)), Timing(g.Select(j => j.Validation)),
						Total(g.Select(j => j.ProgressBatches)), Timing(g.Select(j => j.FirstVerified)),
						Total(g.Select(j => j.HandoffEntries)), g.Count(j => j.Supplement != null),
						Total(g.Select(j => j.Supplement?.Offers)), Total(g.Select(j => j.Supplement?.Batches)),
						Total(g.Select(j => j.Supplement?.ForegroundVerified)),
						Total(g.Select(j => j.Supplement?.Rejected)), k.RejectReason,
						Total(g.Select(j => j.Supplement?.WorkerVerified)));
				})
				.OrderBy(g => g.Trigger, StringComparer.Ordinal)
				.ThenBy(g => g.Reason, StringComparer.Ordinal)
				.ThenBy(g => g.RebuildDetail, StringComparer.Ordinal)
				.ThenBy(g => g.Version, StringComparer.Ordinal)
				.ThenBy(g => g.TriggerKind, StringComparer.Ordinal)
				.ThenBy(g => g.TriggerPlan, StringComparer.Ordinal)
				.ThenBy(g => g.TriggerCommand, StringComparer.Ordinal)
				.ThenBy(g => g.WorkerExitCode).ThenBy(g => g.OwnerExitCode)
				.ThenBy(g => g.ForegroundRejectReason, StringComparer.Ordinal).ToArray();
			int queued = tasks.Count(j => j.Queued), started = tasks.Count(j => j.Started);
			return new(tasks.Count, queued, started, tasks.Count(j => j.End == "completed"),
				tasks.Count(j => j.End == "failed"), tasks.Count(j => j.End == "cancelled"),
				tasks.Count - queued, tasks.Count - started, tasks.Count(j => j.End == null),
				tasks.Count(j => j.Queued && !j.Started && j.End == null),
				tasks.Count(j => j.End == "conflicting ends"), unlinkedEvents, outcomes);
		}
	}

	private static string Ms(decimal? ms) => ms?.ToString("F2") ?? "-";

	private void AddRebuildSummary(List<string> lines)
	{
		if (ForegroundEvents > 0)
		{
			lines.Add($"Foreground Git samples: {ForegroundEvents} (ms, slow >= {ActivityEntry.SlowMs} ms)");
			lines.Add("Timed/Total    Median       P95       Max  BeginP95  PublishP95  Reused/known  Command / Phase / Trigger");
			foreach (var g in Foreground)
			{
				string measured = $"{g.Timed}/{g.Samples}";
				string reuse = g.ReuseSamples > 0 ? $"{g.Reused}/{g.ReuseSamples}" : "-";
				lines.Add($"{measured,11}  {Ms(g.MedianMs),8}  {Ms(g.P95Ms),8}  {Ms(g.MaxMs),8}" +
					$"  {Ms(g.CacheBegin.P95Ms),8}  {Ms(g.CachePublish.P95Ms),10}" +
					$"  {reuse,12}  {g.Command} / {g.Reason}" +
					(g.Trigger == null ? "" : $" / {g.Trigger}") + VersionLabel(g.Version));
				if (g.Slow > 0 || g.Unlinked > 0)
					lines.Add($"             Slow {g.Slow}   >=10s {g.Over10s}   unlinked {g.Unlinked}");
				if (g.LongDirectory + g.LongPreload > 0)
					lines.Add($"             >=10s with directory time >=50% {g.LongDirectory}" +
						$"   preload calls >=50% of index {g.LongPreload}   both {g.LongBoth}");
				if (g.Preload.Timed > 0)
					lines.Add($"             Preload P95 {Ms(g.Preload.P95Ms)} ms (n={g.Preload.Timed})");
				if (g.DirectRoutes + g.FsCacheRoutes + g.MixedRoutes > 0)
					lines.Add($"             Preload routes   direct {g.DirectRoutes}   FSCache {g.FsCacheRoutes}   mixed {g.MixedRoutes}");
				if (g.LimitedScans != null)
					lines.Add($"             Scans with reduced parallelism {g.LimitedScans}");
				if (g.TrackedSamples > 0 || g.TrackedChecked != null)
					lines.Add($"             Tracked reuse {g.TrackedReused}/{g.TrackedSamples} samples" +
						$"   hits {g.TrackedHits?.ToString() ?? "-"}   checked {g.TrackedChecked?.ToString() ?? "-"}");
				if (g.TrackedLateSamples > 0)
					lines.Add($"             Late tracked hits {g.TrackedLateHits} (n={g.TrackedLateSamples})");
				if (g.MainThreadCpu.Timed > 0)
					lines.Add($"             Main thread CPU P95 {Ms(g.MainThreadCpu.P95Ms)} ms (n={g.MainThreadCpu.Timed})");
				if (g.DirectoryOpenWarnings != null)
					lines.Add($"             Directory open warnings {g.DirectoryOpenWarnings} in {g.DirectoryWarningSamples} samples" +
						(g.DirectoryWarning.Timed == 0 ? "" :
							$"   warning P95 {Ms(g.DirectoryWarning.P95Ms)} ms (n={g.DirectoryWarning.Timed})"));
			}
			AddDirectorySummary(lines);
		}
		if (RebuildEvents == 0) return;
		var r = Rebuilds;
		lines.Add($"Background rebuilds in window: {r.Tasks}   events {RebuildEvents}" +
			$"   queued {r.Queued}   started {r.Started}   completed {r.Completed}" +
			$"   failed {r.Failed}   cancelled {r.Cancelled}");
		if (r.MissingQueue + r.MissingStart + r.MissingEnd + r.ConflictingEnds + r.UnlinkedEvents > 0)
			lines.Add($"Missing in window: queued {r.MissingQueue}   started {r.MissingStart}   end {r.MissingEnd}" +
				$"   conflicting ends {r.ConflictingEnds}   unlinked events {r.UnlinkedEvents}" +
				(r.QueuedOnly == 0 ? "" : $"   queued only {r.QueuedOnly}"));
		if (r.Tasks == 0) return;
		lines.Add("Tasks  Timed    Median       P95       Max  Outcome / Trigger (queue to end, ms)");
		foreach (var g in r.Outcomes)
		{
			lines.Add($"{g.Tasks,5}  {g.Timed,5}  {Ms(g.MedianMs),8}  {Ms(g.P95Ms),8}  {Ms(g.MaxMs),8}" +
				$"  {g.Reason}" + (g.RebuildDetail == null ? "" : $" ({g.RebuildDetail})") +
				(g.Trigger == null ? "" : $" / {g.Trigger}") + VersionLabel(g.Version) +
				(g.TriggerKind == null ? "" : $"  {g.TriggerKind}") +
				(g.TriggerCommand == null ? "" : $"  {g.TriggerCommand}") +
				(g.TriggerPlan == null ? "" : $"  plan={g.TriggerPlan}") +
				(g.ProgressBatches == null ? "" : $"  batches={g.ProgressBatches}") +
				(g.HandoffEntries == null ? "" : $"  handoff={g.HandoffEntries}") +
				(g.FirstVerified.Timed == 0 ? "" : $"  first verified P95={Ms(g.FirstVerified.P95Ms)} ms") +
				(g.WorkerExitCode == null ? "" : $"  worker exit={g.WorkerExitCode}") +
				(g.OwnerExitCode == null ? "" : $"  owner exit={g.OwnerExitCode}"));
			if (g.SupplementTasks > 0)
			{
				lines.Add($"             Cumulative verified (n={g.SupplementTasks})  worker {g.WorkerVerified}" +
					$"  foreground {g.ForegroundVerified}");
				lines.Add($"             Foreground offers {g.ForegroundOffers}  merged {g.ForegroundBatches}" +
					$"  rejected {g.ForegroundRejected}");
			}
			if (g.ForegroundRejectReason != null)
				lines.Add($"             Last foreground rejection: {g.ForegroundRejectReason}");
		}
	}
}
