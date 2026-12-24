using System.Text.Json;

namespace FastGit;

internal sealed record DirectoryGroup(string Version, string Command, string DirectoryQuery,
	string? DirectoryDisplay, string? DirectoryRestore, string? DirectoryFallback, string? PathspecKind,
	string? PrefetchDetail, string? ListingsDetail, bool? DirectoryPrefix, bool? DirectoryWritable, bool? DirectoryUntracked,
	int Samples, int Timed, decimal? MedianMs, decimal? P95Ms, decimal? MaxMs,
	ActivityTiming DirectoryWalk, ActivityTiming DirectoryPrepare, ActivityTiming DirectoryPrefetch, ActivityTiming UntrackedVerify,
	ActivityTiming DirectoryHooks, ActivityTiming DirectoryEncode, ActivityTiming UntrackedEncode,
	long? DirectoriesVisited, long? DirectoriesReused, long? UntrackedVerified, long? UntrackedEncoded,
	long? UntrackedCopied, long? PrefetchUsed, long? PrefetchUnused,
	long? ListingsAvailable, long? ListingsReused, string? PrefetchStage,
	int PrefetchSamples, long? PrefetchCandidates, long? PrefetchPlanned, long? PrefetchAttempted,
	long? Prefetched, long? PrefetchAccepted, long? PrefetchSkipped, long? PrefetchExpired,
	long? PrefetchCovered, long? PrefetchScopes, long? PrefetchInvalidated, long? PrefetchRechecked,
	int ListingsSamples, long? ListingsCovered, long? ListingsScopes, long? ListingsInvalidated,
	long? ListingsExpired, long? ListingsRechecked);

internal sealed partial class ActivityReport
{
	private sealed record DirectorySample(string Version, string Command, string Query, string? Display,
		string? Restore, string? Fallback, string? Pathspec, string? PrefetchDetail, string? ListingsDetail,
		bool? Prefix, bool? Writable, bool? Untracked,
		decimal? Elapsed, decimal? Walk, decimal? Prepare, decimal? Prefetch, decimal? Verify, decimal? Hooks,
		decimal? Encode, decimal? Write, long? Visited, long? Reused, long? Verified, long? Encoded,
		long? Copied, long? PrefetchUsed, long? PrefetchUnused,
		long? ListingsAvailable, long? ListingsReused, string? PrefetchStage,
		LogCommand.PrefetchCounts? Reads, LogCommand.ListingsCounts? Listings);

	private readonly List<DirectorySample> directories = [];

	// Only the foreground record ties the whole command to a measured query.
	// A cache fill can belong to a worker or overlap this same sample.
	private void AddDirectory(JsonElement entry, string version, string command, decimal? elapsed)
	{
		string? query = ActivityEntry.SafeDirectoryQuery(Text(entry, "directoryQuery"));
		if (query == null) return;
		bool? Flag(string name) => entry.TryGetProperty(name, out var flag) &&
			flag.ValueKind is JsonValueKind.True or JsonValueKind.False ? flag.GetBoolean() : null;
		// Counter validates the subset against its total in this row. An
		// older prefetched count alone cannot establish how many were used.
		long? unused = LogCommand.Counter(entry, "prefetchUnused");
		var reads = LogCommand.ReadPrefetch(entry);
		directories.Add(new(version, command, query,
			ActivityEntry.SafeDirectoryDisplay(Text(entry, "directoryDisplay")),
			ActivityEntry.SafeDirectoryRestore(Text(entry, "directoryRestore")),
			ActivityEntry.SafeDirectoryFallback(Text(entry, "directoryFallback")),
			ActivityEntry.SafePathspecKind(Text(entry, "pathspecKind")),
			ActivityEntry.SafePrefetchDetail(Text(entry, "prefetchDetail")),
			ActivityEntry.SafeListingsDetail(Text(entry, "listingsDetail")),
			Flag("directoryPrefix"), Flag("directoryWritable"), Flag("directoryUntracked"), elapsed,
			LogCommand.Milliseconds(entry, "directoryWalkMs"), LogCommand.Milliseconds(entry, "directoryPrepareMs"),
			LogCommand.Milliseconds(entry, "directoryPrefetchMs"),
			LogCommand.Milliseconds(entry, "untrackedVerifyMs"), LogCommand.Milliseconds(entry, "directoryHooksMs"),
			LogCommand.Milliseconds(entry, "directoryEncodeMs"), LogCommand.Milliseconds(entry, "untrackedEncodeMs"),
			LogCommand.Counter(entry, "directoriesVisited"), LogCommand.Counter(entry, "directoriesReused"),
			LogCommand.Counter(entry, "untrackedVerified"), LogCommand.Counter(entry, "untrackedEncoded"),
			LogCommand.Counter(entry, "untrackedCopied"), LogCommand.Counter(entry, "prefetched") - unused, unused,
			LogCommand.Counter(entry, "listingsAvailable"), LogCommand.Counter(entry, "listingsReused"),
			LogCommand.ReadPrefetchStage(entry, reads), reads, LogCommand.ReadListings(entry)));
	}

	public DirectoryGroup[] ForegroundDirectories => directories.GroupBy(d =>
		(d.Version, d.Command, d.Query, d.Display, d.Restore, d.Fallback, d.Pathspec, d.PrefetchDetail,
		 d.ListingsDetail, d.Prefix, d.Writable, d.Untracked, d.PrefetchStage))
		.Select(g =>
		{
			var k = g.Key;
			var t = Timing(g.Select(d => d.Elapsed));
			return new DirectoryGroup(k.Version, k.Command, k.Query, k.Display, k.Restore, k.Fallback,
				k.Pathspec, k.PrefetchDetail, k.ListingsDetail, k.Prefix, k.Writable, k.Untracked,
				g.Count(), t.Timed, t.MedianMs, t.P95Ms, t.MaxMs,
				Timing(g.Select(d => d.Walk)), Timing(g.Select(d => d.Prepare)),
				Timing(g.Select(d => d.Prefetch)), Timing(g.Select(d => d.Verify)),
				Timing(g.Select(d => d.Hooks)), Timing(g.Select(d => d.Encode)), Timing(g.Select(d => d.Write)),
				Total(g.Select(d => d.Visited)), Total(g.Select(d => d.Reused)),
				Total(g.Select(d => d.Verified)), Total(g.Select(d => d.Encoded)),
				Total(g.Select(d => d.Copied)), Total(g.Select(d => d.PrefetchUsed)), Total(g.Select(d => d.PrefetchUnused)),
				Total(g.Select(d => d.ListingsAvailable)), Total(g.Select(d => d.ListingsReused)),
				k.PrefetchStage, g.Count(d => d.Reads != null),
				Total(g.Select(d => d.Reads?.Candidates)), Total(g.Select(d => d.Reads?.Planned)),
				Total(g.Select(d => d.Reads?.Attempted)), Total(g.Select(d => d.Reads?.Prefetched)),
				Total(g.Select(d => d.Reads?.Accepted)), Total(g.Select(d => d.Reads?.Skipped)),
				Total(g.Select(d => d.Reads?.Expired)), Total(g.Select(d => d.Reads?.Covered)),
				Total(g.Select(d => d.Reads?.Scopes)), Total(g.Select(d => d.Reads?.Invalidated)),
				Total(g.Select(d => d.Reads?.Rechecked)),
				g.Count(d => d.Listings != null), Total(g.Select(d => d.Listings?.Covered)),
				Total(g.Select(d => d.Listings?.Scopes)), Total(g.Select(d => d.Listings?.Invalidated)),
				Total(g.Select(d => d.Listings?.Expired)), Total(g.Select(d => d.Listings?.Rechecked)));
		})
		.OrderByDescending(g => g.P95Ms).ThenByDescending(g => g.Samples)
		.ThenBy(g => g.Command, StringComparer.Ordinal).ThenBy(g => g.Version, StringComparer.Ordinal)
		.ThenBy(g => g.DirectoryFallback, StringComparer.Ordinal)
		.ThenBy(g => g.PathspecKind, StringComparer.Ordinal)
		.ThenBy(g => g.DirectoryQuery, StringComparer.Ordinal)
		.ThenBy(g => g.DirectoryDisplay, StringComparer.Ordinal)
		.ThenBy(g => g.DirectoryRestore, StringComparer.Ordinal)
		.ThenBy(g => g.PrefetchDetail, StringComparer.Ordinal)
		.ThenBy(g => g.PrefetchStage, StringComparer.Ordinal)
		.ThenBy(g => g.ListingsDetail, StringComparer.Ordinal)
		.ThenBy(g => g.DirectoryPrefix).ThenBy(g => g.DirectoryWritable).ThenBy(g => g.DirectoryUntracked).ToArray();

	private void AddDirectorySummary(List<string> lines)
	{
		if (directories.Count == 0) return;
		static string Flag(bool? flag, string yes, string no) => flag == true ? yes : flag == false ? no : "?";
		lines.Add($"Foreground directory queries: {directories.Count} (command ms, stage P95 ms, recorded counts)");
		lines.Add("Timed/Total    Median       P95  Command / Query / Display / Pathspec / Restore / Fallback");
		foreach (var g in ForegroundDirectories)
		{
			string measured = $"{g.Timed}/{g.Samples}";
			lines.Add($"{measured,11}  {Ms(g.MedianMs),8}  {Ms(g.P95Ms),8}  {g.Command} / {g.DirectoryQuery}" +
				$" / {g.DirectoryDisplay ?? "-"} / {g.PathspecKind ?? "-"} / {g.DirectoryRestore ?? "-"}" +
				$" / {g.DirectoryFallback ?? "-"}  {Flag(g.DirectoryPrefix, "prefix", "root")}" +
				$" {Flag(g.DirectoryWritable, "rw", "ro")} {Flag(g.DirectoryUntracked, "UNTR", "no UNTR")}" +
				VersionLabel(g.Version));
			List<string> details = [];
			void Stage(string name, ActivityTiming t)
			{
				if (t.Timed > 0)
					details.Add($"{name} {Ms(t.P95Ms)}" + (t.Timed < g.Samples ? $" (n={t.Timed})" : ""));
			}
			void WriteDetails()
			{
				if (details.Count > 0) lines.Add("             " + string.Join("  ", details));
				details.Clear();
			}
			Stage("walk", g.DirectoryWalk);
			Stage("prepare", g.DirectoryPrepare);
			Stage("hooks", g.DirectoryHooks);
			Stage("encode", g.DirectoryEncode);
			WriteDetails();
			Stage("prefetch (within prepare)", g.DirectoryPrefetch);
			Stage("UNTR verify (within prepare)", g.UntrackedVerify);
			Stage("UNTR encode (within encode)", g.UntrackedEncode);
			WriteDetails();
			if (g.DirectoriesVisited != null) details.Add($"visited {g.DirectoriesVisited}");
			if (g.DirectoriesReused != null) details.Add($"reused {g.DirectoriesReused}");
			if (g.ListingsAvailable != null) details.Add($"listings available {g.ListingsAvailable}");
			if (g.ListingsReused != null) details.Add($"listing opens served {g.ListingsReused}");
			if (g.ListingsDetail != null) details.Add($"listings {g.ListingsDetail}");
			if (g.UntrackedVerified != null) details.Add($"verified {g.UntrackedVerified}");
			if (g.UntrackedEncoded != null) details.Add($"encoded {g.UntrackedEncoded}");
			if (g.UntrackedCopied != null) details.Add($"copied {g.UntrackedCopied}");
			if (g.PrefetchUsed is { } used) details.Add($"prefetch used {used}/{used + g.PrefetchUnused}");
			if (g.PrefetchDetail is { } detail) details.Add($"prefetch {detail}");
			if (g.PrefetchStage is { } stage) details.Add($"first invalidation at {stage}");
			WriteDetails();
			if (g.PrefetchSamples > 0)
			{
				lines.Add($"             Prefetch (n={g.PrefetchSamples})  candidates {g.PrefetchCandidates}" +
					$"  planned {g.PrefetchPlanned}  attempted {g.PrefetchAttempted}  skipped {g.PrefetchSkipped}" +
					$"  read {g.Prefetched}  accepted {g.PrefetchAccepted}");
				lines.Add($"             Prefetch protection  covered {g.PrefetchCovered}" +
					$"  scopes invalidated {g.PrefetchInvalidated}/{g.PrefetchScopes}  expired opens {g.PrefetchExpired}" +
					(g.PrefetchRechecked == null ? "" : $"  policy rechecks {g.PrefetchRechecked}"));
			}
			if (g.ListingsSamples > 0)
				lines.Add($"             Shared listings (n={g.ListingsSamples})  covered {g.ListingsCovered}" +
					$"  scopes invalidated {g.ListingsInvalidated}/{g.ListingsScopes}  expired opens {g.ListingsExpired}" +
					(g.ListingsRechecked == null ? "" : $"  policy rechecks {g.ListingsRechecked}"));
		}
	}
}
