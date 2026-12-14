using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FastGit;

// Local diagnostics must never copy argv, paths, environment values,
// command output or exception messages into a persistent log.
internal sealed record ActivityEntry(string Kind, string Command,
    double ElapsedMs, string Reason)
{
    internal const int SlowMs = 500;
    public DateTime TimeUtc { get; } = DateTime.UtcNow;
    public int Pid { get; } = Environment.ProcessId;
    public string Version =>
        typeof(Program).Assembly.GetName().Version!.ToString(3);

    // The daemon records the caller's PID for correlation with a later
    // native status. One git.exe handles a single top-level invocation.
    public int? ClientPid { get; init; }
    public string? Context { get; init; }
    public string? Gap { get; init; }
    public string? Invalidation { get; init; }
    public string? ScanFallback { get; init; }
    public double? CpuMs { get; init; }
    public double? GitMs { get; init; }
    public double? TreeMs { get; init; }
    public double? NativeMs { get; init; }
    public double? QueueMs { get; init; }
    public int? IndexEntries { get; init; }
    public int? Directories { get; init; }
    public long? GitCalls { get; init; }
    public long? FullScans { get; init; }
    public long? NativeScans { get; init; }
    public long? IncrementalScans { get; init; }
    public long? IgnoredWrites { get; init; }
    public long? JournalWrites { get; init; }
    public long? ImportedTrees { get; init; }
    public long? ScanBatches { get; init; }
    public int? WatchBufferBytes { get; init; }
    public int? PeakBatchBytes { get; init; }
    public int? PeakQueueBytes { get; init; }
    public long? BaselineStarts { get; init; }
    public long? Gaps { get; init; }
    public long? Forwarded { get; init; }
    public long? IndexWrites { get; init; }
    public bool? Journal { get; init; }
    public bool? Terminal { get; init; }

    internal static double Since(long start) =>
        Math.Round(Stopwatch.GetElapsedTime(start).TotalMilliseconds, 2);

    // Exact only returns diff exit 1 for --quiet or --exit-code.
    // Refresh reports a dirty tracked path with the same status.
    internal static bool IsError(Operation operation, int code) =>
        code > 0 && !(code == 1 &&
            operation is Operation.Diff or Operation.Refresh);

    internal static ActivityEntry StatusFailure(long start, Exception error) =>
        new("error", "status", Since(start), error switch
        {
            EndOfStreamException => "incomplete response",
            InvalidDataException => "invalid response",
            IOException => "client I/O failure",
            UnauthorizedAccessException => "client access denied",
            TimeoutException => "client timeout",
            _ => "client failure"
        });

    internal static void Lock(string root, string command, long ms,
        long queueMs, bool timedOut, bool recovered)
    {
        if (!timedOut && !recovered && ms < SlowMs) return;
        string reason = timedOut ? "index lock timeout" :
            recovered ? "stale lock preserved" : "index lock wait";
        new ActivityEntry("lock", SafeCommand(command), ms, reason)
        {
            QueueMs = queueMs
        }.Save(root);
    }

    internal void Save(string root)
    {
        try
        {
            byte[] line = JsonSerializer.SerializeToUtf8Bytes(this,
                ActivityJson.Default.ActivityEntry);
            ActivityLog.Append(root, line);
        }
        catch (Exception) { } // Do not disturb the original request.
    }

    internal static string SafeCommand(string command) => command switch
    {
        "status" or "ls-files" or "diff" or "diff-index" or
        "diff-files" or "update-index" or "add" or "stage" or "rm" or
        "mv" or "commit" or "checkout" or "switch" or "merge" or
        "reset" or "read-tree" or "restore" or "cherry-pick" or
        "rebase" or "pull" or "am" or "revert" or "stash" or "apply" or
        "lock"
            => command,
        _ => "other"
    };

    internal static string? SafeReason(string? reason)
    {
        if (reason == null) return null;
        if (reason.StartsWith("working tree changed during query",
            StringComparison.Ordinal)) return "worktree changed during query";
        if (reason.StartsWith("Git metadata:", StringComparison.Ordinal))
            return "Git metadata changed";
        if (reason.StartsWith("Git environment changed.",
            StringComparison.Ordinal)) return "Git environment changed";
        if (reason.StartsWith("status requires the original environment.",
            StringComparison.Ordinal)) return "status environment changed";
        if (reason.StartsWith("USN parent open failed:",
            StringComparison.Ordinal) && int.TryParse(
                reason.AsSpan(reason.IndexOf(':') + 1), out int code))
            return $"USN parent open failed: {code}";
        return reason switch
        {
            "USN read failed" or "USN journal discontinuity" or
            "USN parent limit" or "USN invalid page" or
            "USN missing parent" or "USN time limit" or
            "USN parent path unavailable" or JournalFence.DeletedDirectory or
            "USN directory without matching notifications" or
            "external filter environment changed" or
            "watcher overflow" or "watcher byte limit" or
            "watcher batch limit" or "invalid notification" or
            "snapshot expired" or
            "snapshot renewal unavailable" or "cache cleared" or
            "background notification read failed" or "pending path budget" or
            "multiple worktree links" or "modified path budget" or
            "baseline changed during scan" or
            "directory identity changed" or "configuration or rule changed" or
            "Git metadata event" or "tracked path was a directory" or
            "index or reference needs full validation" or
            "unsupported output or arguments" or "refresh baseline changed" or
            "untracked status changed" or
            "configured pager" or "terminal column layout" or
            "special index entries" or
            "Too many tracked changes for tree scan." or
            "index differs from HEAD or HEAD unavailable" or
            "untracked scope requires full Git traversal" => reason,
            _ => "other"
        };
    }
}

[JsonSourceGenerationOptions(
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(ActivityEntry))]
internal sealed partial class ActivityJson : JsonSerializerContext;
