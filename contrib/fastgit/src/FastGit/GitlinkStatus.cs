using System.Runtime.CompilerServices;

namespace FastGit;

internal sealed partial class Repository
{
    // Bind the proof to the actual records or exact reply, not just to
    // the worktree. Eviction or a reset must release both together.
    private readonly ConditionalWeakTable<object, EmptyGitlinks> emptyGitlinks = new();

    private bool HasCurrentGitlinks => index is { HasGitlinks: true } &&
        pending?.Index != true && watch!.IndexStamp == Stamp.Read(layout.IndexPath);

    private object? CachedStatus(Route route, out StatusRequest request)
    {
        request = route.Status!;
        if (route.GlobalOptions.Length == 0 && request.Format != null && layout.CanRender)
            return records.GetValueOrDefault(request.Mode ?? layout.Untracked);
        // Gitlinks never use a narrowed pathspec or a names-only key.
        var key = ExactKey(route);
        return exact.TryGetValue((key, null), out var reply) ? reply : null;
    }

    // Even --ignore-submodules=all can consult a gitlink's HEAD during
    // refresh. A gitfile can point to a separate, unwatched repository.
    // Check the marker on both sides of a read, even for the original caller.
    private bool HasSubmoduleRepository()
    {
        foreach (ref readonly var link in Index.Gitlinks.AsSpan())
        {
            var marker = PathProbe.Read(Path.Combine(root, link.Path, ".git"));
            if (marker.Opened || marker.Listed) return true;
        }
        return false;
    }

    private EmptyGitlinks? ObserveGitlinks(Route route) =>
        !layout.HasPromisor && !layout.NeedsExactEnvironment &&
        !layout.HasSubmoduleSummary && CachedStatus(route, out _) == null
            ? EmptyGitlinks.Capture(root, Index, watch!.RootIdentity.Volume)
            : null;

    // An initialization can race a Git child after any directory probe.
    // A different caller may only consume a previously verified result.
    // Never run Query, incremental reconciliation or a refresh here.
    private Result? ReuseGitlinkStatus(Route route)
    {
        if (route.Operation != Operation.Status || route.OptionalLocks ||
            !watch!.HasCurrentBaseline || route.Status is not { Ordinary: true } ||
            route.Terminal && (layout.HasPager ||
                layout.HasColumns && StatusRequest.MayUseColumns(route.Args)) ||
            CachedStatus(route, out var request) is not { } snapshot ||
            !emptyGitlinks.TryGetValue(snapshot, out var links) ||
            !links.StillEmpty())
            return null;

        var result = snapshot is StatusRecords view
            ? Result.Ok(view.Render(request.Format!.Value, request.Nul, layout.QuotePath))
            : (Result)snapshot;
        var changes = DrainChanges(foregroundRead: true);
        if (changes.Any)
        {
            if (CanReconcile(changes)) pending = changes;
            else Reset(changes.Reason);
            return null;
        }
        if (!links.StillEmpty() || !watch.HasCurrentBaseline) return null;
        hits++;
        sharedReads++;
        return result;
    }
}

// A recursive worktree watch covers ordinary descendants only. Require an
// existing, empty directory for every gitlink, including hidden entries
// such as a .git file that points outside the monitored directories.
internal sealed class EmptyGitlinks
{
    private readonly List<(string Path, FileIdentity Id, bool Leaf)> directories = [];

    internal static EmptyGitlinks? Capture(string root, GitIndex index, ulong volume)
    {
        var proof = new EmptyGitlinks();
        foreach (ref readonly var entry in index.Gitlinks.AsSpan())
        {
            if (entry.Stage != 0 || entry.SkipWorktree || entry.AssumeValid ||
                entry.IntentToAdd) return null;
            string path = root;
            foreach (var part in entry.Path.AsSpan().Split('/'))
            {
                if (proof.directories.Count == 32) return null;
                path = Path.Combine(path, entry.Path[part]);
                bool leaf = part.End.Value == entry.Path.Length;
                if (Inspect(path, leaf) is not { } id || id.Volume != volume)
                    return null;
                proof.directories.Add((path, id, leaf));
            }
        }
        return proof.directories.Count == 0 ? null : proof;
    }

    internal bool StillEmpty() => directories.TrueForAll(
        dir => Inspect(dir.Path, dir.Leaf) == dir.Id);

    private static FileIdentity? Inspect(string path, bool leaf)
    {
        try
        {
            const FileAttributes mask = FileAttributes.Directory | FileAttributes.ReparsePoint;
            if ((File.GetAttributes(path) & mask) != FileAttributes.Directory ||
                leaf && Directory.EnumerateFileSystemEntries(path).Any())
                return null;
            return FileIdentity.At(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }
}
