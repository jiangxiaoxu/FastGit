using System.Diagnostics;

namespace FastGit;

internal sealed partial class Repository
{
    // A status may still be using its own FSCache when a second Git
    // starts. Each publication authorizes just its original reader.
    private sealed class Preload(int pid, long generation, long started)
    {
        internal readonly int Pid = pid;
        internal readonly long Generation = generation, Started = started;
        internal bool Published;
        internal string? Revoked;
    }

    private readonly Dictionary<Guid, Preload> preloads = [];

    private void StartPreload(Guid token, int pid, long started)
    {
        // Diagnostics for a revoked token must not evict a live handoff.
        if (preloads.Count == CacheFills.Capacity)
            preloads.Remove(preloads.MinBy(item =>
                (item.Value.Revoked == null, item.Value.Started)).Key);
        preloads.Add(token, new(pid, generation, started));
    }

    private void RevokePreloads(string reason)
    {
        foreach (var entry in preloads.Values) entry.Revoked ??= reason;
    }

    private string? TakePreload(Guid token, int pid)
    {
        if (!preloads.TryGetValue(token, out var entry)) return "unknown";
        if (entry.Pid != pid) return "client";
        if (entry.Revoked != null) return entry.Revoked;
        if (entry.Generation != generation) return "generation";
        if (Stopwatch.GetElapsedTime(entry.Started).TotalMilliseconds > CacheFills.LifetimeMs)
            return "expired";
        if (!entry.Published) return "pending";
        preloads.Remove(token);
        return null;
    }
}
