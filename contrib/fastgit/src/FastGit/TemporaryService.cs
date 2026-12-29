using static System.Buffers.Binary.BinaryPrimitives;

namespace FastGit;

// A short-lived tool can leave its whole repository in the temporary
// directory. The usual root identity check cannot retire that service.
internal sealed class TemporaryService : IDisposable
{
    internal const int IdleMs = 5 * 60_000, MaxEntries = 64;
    private long retireAt = long.MaxValue;
    private EventWaitHandle? retiring;
    internal bool Enabled { get; private set; } = true;

    private TemporaryService() { }

    internal static TemporaryService? Create(string root) => Create(root,
        Environment.GetEnvironmentVariable("FASTGIT_IDLE_TIMEOUT_MS"),
        Environment.GetEnvironmentVariable("USERPROFILE"),
        Environment.GetEnvironmentVariable("TMP"),
        Environment.GetEnvironmentVariable("TEMP"),
        Environment.GetEnvironmentVariable("TMPDIR"));

    internal static TemporaryService? Create(string root, string? timeout, string? profile,
        params string?[] folders)
    {
        // Even an explicit zero opts into the normal residency policy.
        // Do not use a fallback temp path such as the user's home directory.
        if (timeout != null || FullPath(root) is not { } path) return null;
        string? home = FullPath(profile);
        foreach (var folder in folders)
        {
            if (FullPath(folder) is not { } temp || Path.GetDirectoryName(temp) == null) continue;
            string prefix = temp + Path.DirectorySeparatorChar;
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) &&
                !temp.Equals(home, StringComparison.OrdinalIgnoreCase) &&
                home?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) != true)
                return new();
        }
        return null;

        static string? FullPath(string? value)
        {
            if (value == null || !Path.IsPathFullyQualified(value)) return null;
            try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(value)); }
            catch (Exception e) when (e is ArgumentException or IOException or NotSupportedException)
            { return null; }
        }
    }

    internal void Request(ServiceCommand command, long now)
    {
        if (command is ServiceCommand.Start or ServiceCommand.Rebuild) Enabled = false;
        if (Enabled && command != ServiceCommand.Stats) retireAt = now + IdleMs;
    }

    internal bool CheckIdle(long now, int entries, bool rebuilding, Task incoming, List<Task> transfers)
    {
        // Keep a larger worktree resident even across a cache reset or
        // a checkout of a small branch. Never shorten a fill's lifetime.
        if (entries > MaxEntries) Enabled = false;
        if (!Enabled || now < retireAt || incoming.IsCompleted) return false;
        // Retry an inconclusive index check at most once per idle period.
        retireAt = now + IdleMs;
        return !rebuilding && transfers.TrueForAll(t => t.IsCompleted);
    }

    private static string RetiringName(string name) => name + ".retiring";

    internal static bool Retiring(string name)
    {
        if (!EventWaitHandle.TryOpenExisting(RetiringName(name), Service.UserScope, out var signal)) return false;
        signal.Dispose();
        return true;
    }

    // The connection can complete while we recheck the index. A winning
    // client is served. Only a cancelled accept keeps the marker until the
    // last log record and the service mutex have both been released.
    internal bool CancelAccept(string name, Task connected, CancellationTokenSource listening)
    {
        if (connected.IsCompleted)
        {
            retireAt = 0;
            return false;
        }
        EventWaitHandle signal;
        try { signal = new(false, EventResetMode.ManualReset, RetiringName(name), Service.UserScope); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
        { return false; }
        try
        {
            listening.Cancel();
            try { connected.GetAwaiter().GetResult(); }
            catch (OperationCanceledException) when (connected.IsCanceled)
            {
                connected.Dispose();
                retiring = signal;
                return true;
            }
            // A real request will renew the deadline. A stats poll that
            // won this race must not buy a fresh five minutes by itself.
            retireAt = 0;
            return false;
        }
        finally
        {
            if (retiring != signal) signal.Dispose();
        }
    }

    public void Dispose() => retiring?.Dispose();
}

internal sealed partial class Repository
{
    // A last Git write can replace the index after the final client has
    // gone. A prior verified version supplies the format even after Reset.
    // Neither the read nor a failure publishes data or changes any ticket.
    internal int? IdleIndexEntries()
    {
        if (version.HashLength is not (20 or 32) || version.Entries > TemporaryService.MaxEntries)
            return null;
        string git = Path.Combine(root, ".git"), path = Path.Combine(git, "index");
        var target = layout ?? new RepositoryLayout(root, git, git, path, version.HashLength);
        using var file = OpenIndex(target, out var actual);
        if (file == null) return null;
        if (index != null && !checkIndex && actual == version.Metadata)
            return FileIdentity.At(target.IndexPath) == actual.Id ? index.Entries.Length : null;

        // Only reconsider a small, self-contained index inside the root.
        // A header alone can be misleading, e.g. with a split index.
        if (target.IndexPath != path || actual.Length < 12 || actual.Length > 64 * 1024)
            return null;
        try
        {
            byte[] bytes = new byte[(int)actual.Length];
            file.ReadExactly(bytes);
            if (ReadUInt32BigEndian(bytes.AsSpan(8)) > TemporaryService.MaxEntries) return null;
            var current = GitIndex.Parse(bytes, version.HashLength);
            return FileIdentity.IndexVersionOf(file, version.HashLength) == actual &&
                FileIdentity.At(path) == actual.Id ? current.Entries.Length : null;
        }
        catch (Exception e) when (Unavailable(e)) { return null; }
    }
}
