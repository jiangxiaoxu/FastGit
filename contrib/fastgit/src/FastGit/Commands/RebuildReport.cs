using System.Text.Json;

namespace FastGit;

internal sealed record ActivityTiming(int Timed, decimal? MedianMs, decimal? P95Ms, decimal? MaxMs);

internal sealed record ForegroundGroup(string Reason, string Command, string? Trigger,
	int Samples, int Timed, decimal? MedianMs, decimal? P95Ms, decimal? MaxMs,
	int Slow, int Over10s, int ReuseSamples, int Reused, int Unlinked,
	ActivityTiming CacheBegin, ActivityTiming CachePublish);

internal sealed record RebuildOutcome(string? Trigger, string Reason, string? RebuildDetail,
	int Tasks, int Timed, decimal? MedianMs, decimal? P95Ms, decimal? MaxMs,
	ActivityTiming Startup, ActivityTiming Queue, ActivityTiming Worker, ActivityTiming Validation);

internal sealed record RebuildReport(int Tasks, int Queued, int Started, int Completed,
	int Failed, int Cancelled, int MissingQueue, int MissingStart, int MissingEnd,
	int ConflictingEnds, int UnlinkedEvents, RebuildOutcome[] Outcomes);

internal sealed partial class ActivityReport
{
	private sealed record Sample(long Id, string Reason, string Command, string? Trigger,
		decimal? Elapsed, bool? Reused, decimal? Begin, decimal? Publish);

	// Events can arrive out of order. Count a task once even when a stage
	// repeats, and don't pick a winner between conflicting terminal records.
	private sealed class Job
	{
		public bool Queued, Started;
		public string? Trigger, End, Detail;
		public decimal? Elapsed, Startup, Queue, Worker, Validation;

		public void Observe(string reason, string? trigger, string? detail, decimal? elapsed, JsonElement entry)
		{
			// Startup and queue time can be repeated on every later stage.
			// Each task contributes at most one value to each distribution.
			Startup ??= LogCommand.Milliseconds(entry, "startupMs");
			Queue ??= LogCommand.Milliseconds(entry, "queueMs");
			Worker ??= LogCommand.Milliseconds(entry, "workerMs");
			Validation ??= LogCommand.Milliseconds(entry, "validationMs");
			if (trigger != null)
				Trigger = Trigger == null || Trigger == trigger ? trigger : "other";
			if (reason == "queued") Queued = true;
			else if (reason == "started") Started = true;
			else if (End != null && (End != reason ||
				Detail != null && detail != null && Detail != detail ||
				Elapsed != null && elapsed != null && Elapsed != elapsed))
			{
				End = "conflicting ends";
				Detail = null;
				Elapsed = null;
			}
			else
			{
				End = reason;
				Detail ??= detail;
				Elapsed ??= elapsed;
			}
		}
	}

	private readonly List<Sample> samples = [];
	private readonly Dictionary<long, Job> jobs = [];
	private int unlinkedEvents;
	public decimal SampleDrops { get; private set; }
	public int ForegroundEvents => samples.Count;
	public int RebuildEvents { get; private set; }

	private void AddRebuildActivity(JsonElement entry, string kind, string? command)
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
			samples.Add(new(id, reason, ActivityEntry.SafeCommand(command ?? ""), trigger, elapsed, reused,
				LogCommand.Milliseconds(entry, "cacheBeginMs"), LogCommand.Milliseconds(entry, "cachePublishMs")));
			return;
		}

		string? detail = ActivityEntry.SafeRebuildDetail(Text(entry, "rebuildDetail"));
		RebuildEvents++;
		if (id <= 0 || command != "watch" ||
			reason is not ("queued" or "started" or "completed" or "failed" or "cancelled"))
		{
			unlinkedEvents++;
			return;
		}
		if (!jobs.TryGetValue(id, out var job)) jobs.Add(id, job = new());
		job.Observe(reason, trigger, detail, elapsed, entry);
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

	// Join only within this worktree's selected log window, never by PID,
	// row order, or the time at which a foreground command exited.
	public ForegroundGroup[] Foreground => samples.GroupBy(s =>
		(s.Reason, s.Command, Trigger: s.Trigger ?? jobs.GetValueOrDefault(s.Id)?.Trigger))
		.Select(g =>
		{
			var t = Timing(g.Select(s => s.Elapsed));
			int unlinked = g.Key.Reason is "slow command" or "other"
				? 0 : g.Count(s => !jobs.ContainsKey(s.Id));
			return new ForegroundGroup(g.Key.Reason, g.Key.Command, g.Key.Trigger,
				g.Count(), t.Timed, t.MedianMs, t.P95Ms, t.MaxMs,
				g.Count(s => s.Elapsed >= ActivityEntry.SlowMs), g.Count(s => s.Elapsed >= 10000),
				g.Count(s => s.Reused.HasValue), g.Count(s => s.Reused == true), unlinked,
				Timing(g.Select(s => s.Begin)), Timing(g.Select(s => s.Publish)));
		})
		.OrderBy(g => g.Reason switch
		{
			"rebuild trigger" => 0, "rebuild in progress" => 1, "rebuild during command" => 2,
			"after rebuild" => 3, "slow command" => 4, _ => 5
		})
		.ThenBy(g => g.Command, StringComparer.Ordinal)
		.ThenBy(g => g.Trigger, StringComparer.Ordinal).ToArray();

	public RebuildReport Rebuilds
	{
		get
		{
			var tasks = jobs.Values;
			var outcomes = tasks.GroupBy(j => (j.Trigger, Reason: j.End ?? "missing end", j.Detail))
				.Select(g =>
				{
					var t = Timing(g.Select(j => j.Elapsed));
					return new RebuildOutcome(g.Key.Trigger, g.Key.Reason, g.Key.Detail,
						g.Count(), t.Timed, t.MedianMs, t.P95Ms, t.MaxMs,
						Timing(g.Select(j => j.Startup)), Timing(g.Select(j => j.Queue)),
						Timing(g.Select(j => j.Worker)), Timing(g.Select(j => j.Validation)));
				})
				.OrderBy(g => g.Trigger, StringComparer.Ordinal)
				.ThenBy(g => g.Reason, StringComparer.Ordinal)
				.ThenBy(g => g.RebuildDetail, StringComparer.Ordinal).ToArray();
			int queued = tasks.Count(j => j.Queued), started = tasks.Count(j => j.Started);
			return new(tasks.Count, queued, started, tasks.Count(j => j.End == "completed"),
				tasks.Count(j => j.End == "failed"), tasks.Count(j => j.End == "cancelled"),
				tasks.Count - queued, tasks.Count - started, tasks.Count(j => j.End == null),
				tasks.Count(j => j.End == "conflicting ends"), unlinkedEvents, outcomes);
		}
	}

	private void AddRebuildSummary(List<string> lines)
	{
		static string Ms(decimal? ms) => ms?.ToString("F2") ?? "-";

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
					(g.Trigger == null ? "" : $" / {g.Trigger}"));
				if (g.Slow > 0 || g.Unlinked > 0)
					lines.Add($"             Slow {g.Slow}   >=10s {g.Over10s}   unlinked {g.Unlinked}");
			}
		}
		if (RebuildEvents == 0) return;
		var r = Rebuilds;
		lines.Add($"Background rebuilds in window: {r.Tasks}   events {RebuildEvents}" +
			$"   queued {r.Queued}   started {r.Started}   completed {r.Completed}" +
			$"   failed {r.Failed}   cancelled {r.Cancelled}");
		if (r.MissingQueue + r.MissingStart + r.MissingEnd + r.ConflictingEnds + r.UnlinkedEvents > 0)
			lines.Add($"Missing in window: queued {r.MissingQueue}   started {r.MissingStart}   end {r.MissingEnd}" +
				$"   conflicting ends {r.ConflictingEnds}   unlinked events {r.UnlinkedEvents}");
		if (r.Tasks == 0) return;
		lines.Add("Tasks  Timed    Median       P95       Max  Outcome / Trigger (queue to end, ms)");
		foreach (var g in r.Outcomes)
			lines.Add($"{g.Tasks,5}  {g.Timed,5}  {Ms(g.MedianMs),8}  {Ms(g.P95Ms),8}  {Ms(g.MaxMs),8}" +
				$"  {g.Reason}" + (g.RebuildDetail == null ? "" : $" ({g.RebuildDetail})") +
				(g.Trigger == null ? "" : $" / {g.Trigger}"));
	}
}
