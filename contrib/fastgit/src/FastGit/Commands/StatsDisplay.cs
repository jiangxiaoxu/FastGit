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
        "hits", "misses", "overflows", "lastGap"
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
            return Text(stats with { DaemonVersion = daemon }, full, Program.Version,
                root.TryGetProperty("directoryHits", out _));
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
                    if (Service.SessionId is { } clientSession)
                        writer.WriteNumber("clientSessionId", clientSession);
                    foreach (var field in root.EnumerateObject())
                        if (field.Name is not ("running" or "clientVersion" or "daemonVersion" or "clientSessionId") &&
                            (field.Name != "sessionId" || field.Value.ValueKind == JsonValueKind.Number &&
                                field.Value.TryGetInt32(out int session) && session >= 0) &&
                            (field.Name != "lastGapDetail" || field.Value.ValueKind == JsonValueKind.Null ||
                                field.Value.ValueKind == JsonValueKind.String &&
                                ActivityEntry.SafeGapDetail(field.Value.GetString()) != null) &&
                            (field.Name != "lastBoundaryDetail" || field.Value.ValueKind == JsonValueKind.Null ||
                                field.Value.ValueKind == JsonValueKind.String &&
                                ActivityEntry.SafeBoundaryDetail(field.Value.GetString()) != null) &&
                            ActivityEntry.IsSafeRenewalField(root, field))
                            field.WriteTo(writer);
                }
                else
                {
                    foreach (string key in Summary)
                    {
                        if (!root.TryGetProperty(key, out var value) ||
                            key == "lastGap" && value.ValueKind == JsonValueKind.Null)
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

    internal static Result Text(ServiceStats s, bool full, string? client = null,
        bool hasCacheDetails = true)
    {
        string daemon = $"daemon {s.DaemonVersion ?? "unknown"} (PID {s.Pid})";
        if (s.SessionId is >= 0)
        {
            daemon += $"   session {s.SessionId}";
            if (client != null && Service.SessionId is { } session && session != s.SessionId)
                daemon += $"   client session {session}";
        }
        List<string> lines = [client == null ? $"FastGit {daemon}" : $"FastGit {client}   {daemon}"];
        if (client != null && s.DaemonVersion != null && client != s.DaemonVersion)
            lines.Add("The next cache request will reload the daemon.");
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
        Line("Cache requests", $"hits {s.Hits:N0}   misses {s.Misses:N0}");
        Line("Last gap", s.LastGap);
        if (full)
        {
            lines.Add("");
            Line("Git", s.Git);
            Line("Index", s.IndexPath);
            Line("Observed", Local(s.ObservedAt));
            Line("Invalidation", s.LastInvalidation);
            Line("Gap phase", s.LastGapPhase);
            Line("Gap detail", ActivityEntry.SafeGapDetail(s.LastGapDetail));
            Line("Boundary detail", ActivityEntry.SafeBoundaryDetail(s.LastBoundaryDetail));
            if (hasCacheDetails)
            {
                lines.Add("");
                Line("Tracked", $"hits {s.TrackedHits:N0}   misses {s.TrackedMisses:N0}" +
                    $"   publishes {s.TrackedPublishes:N0}   clean entries {s.CleanEntries:N0}");
                Line("Directory", $"hits {s.DirectoryHits:N0} ({s.DirectoryRefreshes:N0} partial)" +
                    $"   misses {s.DirectoryMisses:N0}   publishes {s.DirectoryPublishes:N0}");
                Line("Directory data", $"{s.DirectoryViews:N0} views   " +
                    (s.DirectoryBytes < 1048576 ? $"{s.DirectoryBytes:N0} B" : MiB(s.DirectoryBytes)));
                Line("Index cache", $"hits {s.IndexHits:N0}   misses {s.IndexMisses:N0}" +
                    $"   entries {s.IndexEntries:N0}");
                Line("Publishes", $"rejected {s.RejectedPublishes:N0}");
            }
            if (s.Rebuilding is { } rebuilding)
                Line("Rebuild", (rebuilding ? "in progress" : "idle") +
                    (s.RebuildPid is > 0 ? $"   PID {s.RebuildPid}" : "") +
                    (s.LastRebuildMs is { } elapsed ? $"   last {elapsed:F2} ms" : ""));
            if (s.RebuildsStarted is { } started && s.RebuildsCompleted is { } completed &&
                s.RebuildsFailed is { } failed && s.RebuildBypasses is { } bypasses)
                Line("Rebuilds", $"started {started:N0}   completed {completed:N0}" +
                    $"   failed {failed:N0}   bypasses {bypasses:N0}");
            lines.Add("");
            Line("Watch history", $"generation {s.Generation:N0}   starts {s.BaselineStarts:N0}");
            if (s.DeferredProbes is { } deferred)
                Line("Deferred probes", $"{deferred:N0}");
            Line("Index activity", $"transitions {s.IndexTransitions:N0}" +
                $"   prefetches {s.IndexPrefetches:N0}   writer checks {s.WriterChecks:N0}");
            Line("Events", $"batches {s.BackgroundBatches:N0}   coalesced {s.CoalescedEvents:N0}");
            if (s.RecoveredDeletes is { } recovered)
                Line("USN recovery", $"late final deletes {recovered:N0}" +
                    (s.RecoveredDeletesFromMemory is { } saved
                        ? $"   from retained history {saved:N0}"
                        : " (verified against journal history)"));
            if (s.CachedOutsideParents is { } parents && s.OutsideParentHits is { } hits &&
                s.TransientDirectories is { } transient)
                Line("USN scope", $"cached outside parents {parents:N0}   cache hits {hits:N0}" +
                    $"   verified transient directories {transient:N0}");
            if (s.MatchedWriteParents is { } matched)
                Line("USN writes", $"parents matched by file ID and notification {matched:N0}");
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
            if (s.IdleTimeoutMs is { } ms && s.IdleEvictions is { } evictions)
                Line("Idle cache", ms == 0 ? "eviction disabled" :
                    $"timeout {TimeSpan.FromMilliseconds(ms):c}   evictions {evictions:N0}");
            Line("CPU time", $"daemon {s.DaemonCpuSeconds:N2} s");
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
