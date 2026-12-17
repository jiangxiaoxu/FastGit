using System.ComponentModel;
using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace FastGit;

internal static class StatsDisplay
{
    private static readonly string[] Summary =
    [
        "pid", "root", "startedAt", "priorityClass", "processorAffinity",
        "efficiencyCoresOnly", "workingSetBytes", "watching", "journal",
        "hits", "misses", "fullScans", "incrementalScans", "overflows",
        "forwarded", "lastGap", "lastFallback"
    ];

    internal static Result Stopped(bool json) => json
        ? Json(null, null, false)
        : Result.Text($"FastGit {Program.Version}   daemon stopped");

    // A passive request can still be served by the previous release.
    // For older daemons use the private image of the connected process,
    // never the installation path which may have just been replaced.
    private static string? ImageVersion(Process? server, int pid)
    {
        if (server == null || server.Id != pid) return null;
        try
        {
            var image = server.MainModule?.FileVersionInfo;
            if (image == null || !string.Equals(image.ProductName, "FastGit",
                StringComparison.OrdinalIgnoreCase)) return null;
            return Version.TryParse(image.FileVersion, out var version) &&
                version.Build >= 0 ? version.ToString(3) : null;
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException
            or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    internal static Result Format(string[] args, ReadOnlyMemory<byte> data, Process? server)
    {
        try
        {
            using var document = JsonDocument.Parse(data);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("running", out var running) ||
                running.ValueKind != JsonValueKind.True ||
                !root.TryGetProperty("pid", out var pid) ||
                pid.ValueKind != JsonValueKind.Number ||
                !pid.TryGetInt32(out int id) || id <= 0)
                throw new JsonException();
            string? daemon = root.TryGetProperty("daemonVersion", out var version) &&
                version.ValueKind == JsonValueKind.String
                ? version.GetString() : ImageVersion(server, id);
            bool full = args.Contains("--full");
            if (args.Contains("--json")) return Json(root, daemon, full);
            var stats = root.Deserialize(Reports.Default.ServiceStats) ?? throw new JsonException();
            return Text(stats with { DaemonVersion = daemon }, full, Program.Version);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return Result.Failure("invalid daemon statistics", 128);
        }
    }

    // Copy the reported JSON fields directly. Old daemons can lack
    // counters and newer ones can have fields this client doesn't know.
    private static Result Json(JsonElement? data, string? daemon, bool full)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new()
        {
            Indented = true,
            NewLine = "\n",
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        }))
        {
            writer.WriteStartObject();
            writer.WriteBoolean("running", data.HasValue);
            writer.WriteString("clientVersion", Program.Version);
            writer.WriteString("daemonVersion", daemon);
            if (data is { } root)
            {
                if (full)
                {
                    foreach (var field in root.EnumerateObject())
                        if (field.Name is not ("running" or "clientVersion" or "daemonVersion") &&
                            ActivityEntry.IsSafeRenewalField(root, field))
                            field.WriteTo(writer);
                }
                else
                {
                    foreach (string key in Summary)
                    {
                        if (!root.TryGetProperty(key, out var value) ||
                            key is "lastFallback" or "lastGap" && value.ValueKind == JsonValueKind.Null)
                            continue;
                        writer.WritePropertyName(key);
                        value.WriteTo(writer);
                    }
                }
            }
            writer.WriteEndObject();
        }
        stream.WriteByte((byte)'\n');
        return Result.Ok(stream.ToArray());
    }

    internal static Result Text(ServiceStats s, bool full, string? client = null)
    {
        string daemon = $"daemon {s.DaemonVersion ?? "unknown"} (PID {s.Pid})";
        List<string> lines = [client == null ? $"FastGit {daemon}" : $"FastGit {client}   {daemon}"];
        if (client != null && s.DaemonVersion != null && client != s.DaemonVersion)
            lines.Add("The next accelerated command will reload the daemon.");
        string affinity = s.ProcessorAffinity == null ? "" : $"   mask {s.ProcessorAffinity}";
        if (!full && s.EfficiencyCoresOnly == true) affinity += " (E-cores only)";
        string watch = !s.Watching ? "inactive" :
            s.Journal ? "notifications + USN" : "notifications only";
        Line("Worktree", s.Root);
        if (s.StartedAt != default) Line("Started", Local(s.StartedAt));
        Line("CPU", $"{s.PriorityClass}{affinity}");
        if (full)
            Line("E-cores only", s.EfficiencyCoresOnly switch
            {
                true => "yes", false => "no", null => "unknown"
            });
        Line("Working set", MiB(s.WorkingSetBytes));
        Line("Watch", $"{watch}   gaps {s.Overflows:N0}");
        Line("Cache", $"hits {s.Hits:N0}   misses {s.Misses:N0}   forwarded {s.Forwarded:N0}");
        Line("Scans", $"full {s.FullScans:N0}   incremental {s.IncrementalScans:N0}");
        Line("Last gap", s.LastGap);
        Line("Last fallback", s.LastFallback);
        if (full)
        {
            lines.Add("");
            Line("Git", s.Git);
            Line("Index", s.IndexPath);
            Line("Observed", Local(s.ObservedAt));
            Line("Verified", Local(s.VerifiedAt));
            Line("Invalidation", s.LastInvalidation);
            Line("Gap detail", s.LastGapDetail);
            Line("Renewal block", s.RenewalBlocker);
            Line("Renewal detail", ActivityEntry.SafeRenewalDetail(
                s.RenewalBlocker, s.RenewalDetail));
            Line("Last expiry", s.LastRenewalBlocker);
            Line("Expiry detail", ActivityEntry.SafeRenewalDetail(
                s.LastRenewalBlocker, s.LastRenewalDetail));
            Line("Scan fallback", s.ScanFallback);
            if (s.CandidateLimit is { } limit) Line("Candidate limit", $"{limit:N0}");
            if (s.MetadataCandidateLimit is { } total) Line("Total candidates", $"{total:N0}");
            lines.Add("");
            Line("Snapshots", $"generation {s.Generation:N0}   baselines {s.BaselineStarts:N0}" +
                $"   shared reads {s.SharedReads:N0}");
            Line("Scan detail", $"native {s.NativeScans:N0}   stat {s.StatScans:N0}" +
                $"   untracked {s.UntrackedScans:N0}" +
                (s.FailedDiscoveries is { } failures ? $"   discovery fallbacks {failures:N0}" : ""));
            Line("Tree", $"directories {s.ScannedDirectories:N0}" +
                $"   untracked candidates {s.UntrackedCandidates:N0}");
            Line("Scan batches", $"total {s.ScanBatches:N0}" +
                (s.AbortedScans is { } n ? $"   stopped early {n:N0}" : ""));
            Line("Index activity", $"transitions {s.IndexTransitions:N0}" +
                $"   writes {s.IndexWrites:N0}   prefetches {s.IndexPrefetches:N0}");
            Line("Checks", $"writer {s.WriterChecks:N0}   background {s.BackgroundStats:N0}");
            Line("Events", $"batches {s.BackgroundBatches:N0}   coalesced {s.CoalescedEvents:N0}");
            Line("USN", $"writes {s.JournalWrites:N0}   ignored {s.IgnoredWrites:N0}" +
                $"   imported trees {s.ImportedTrees:N0}");
            if (s.RecoveredDeletes is { } recovered)
                Line("USN recovery", $"late final deletes {recovered:N0}" +
                    (s.RecoveredDeletesFromMemory is { } saved
                        ? $"   from retained history {saved:N0}"
                        : " (verified against journal history)"));
            if (s.CachedOutsideParents is { } parents && s.OutsideParentHits is { } hits &&
                s.TransientDirectories is { } transient)
                Line("USN scope", $"cached outside parents {parents:N0}   cache hits {hits:N0}" +
                    $"   verified transient directories {transient:N0}");
            if (s.NtfsUnlinks is { } unlinks)
                Line("NTFS unlinks", $"verified {unlinks:N0}" +
                    (s.NtfsUnlinksFromHistory is { } history
                        ? $"   from history {history:N0}" : ""));
            if (s.JournalPagesPrefetched is { } prefetched &&
                s.JournalPagesReused is { } reused)
                Line("USN pages", $"prefetched {prefetched:N0}   reused {reused:N0}");
            Line("Watch buffer", $"{MiB(s.WatchBufferBytes)}   peak batch {s.PeakBatchBytes:N0} B" +
                $"   peak queue {s.PeakQueueBytes:N0} B");
            lines.Add("");
            Line("Memory", $"private {MiB(s.PrivateBytes)}   allocated {MiB(s.AllocatedBytes)}");
            if (s.CachedReplies is { } replies && s.CachedReplyBytes is { } bytes &&
                s.ReplyEvictions is { } evicted)
                Line("Reply cache", $"{replies:N0} entries   {MiB(bytes)}   capacity evictions {evicted:N0}");
            if (s.IdleTimeoutMs is { } ms && s.IdleEvictions is { } evictions)
                Line("Idle cache", ms == 0 ? "eviction disabled" :
                    $"timeout {TimeSpan.FromMilliseconds(ms):c}   evictions {evictions:N0}");
            Line("CPU time", $"daemon {s.DaemonCpuSeconds:N2} s   Git {s.GitCpuSeconds:N2} s");
            Line("Elapsed", $"Git {s.GitElapsedSeconds:N2} s (calls {s.GitCalls:N0})" +
                $"   ignore {s.IgnoreSeconds:N2} s   tree {s.TreeScanSeconds:N2} s");
        }
        return Result.Text(string.Join('\n', lines));

        void Line(string key, string? value)
        {
            if (!string.IsNullOrEmpty(value))
                lines.Add($"{key,-16}{value}");
        }
        static string? Local(DateTime? value) =>
            value?.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
        static string MiB(long bytes) => $"{bytes / 1048576.0:N1} MiB";
    }
}
