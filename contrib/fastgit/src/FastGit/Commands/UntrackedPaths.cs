namespace FastGit;

// 查找从根开始的第一个纯未跟踪子树. 两个层级之间的目录折叠由 Git 决定.
internal sealed class UntrackedPaths
{
    private readonly HashSet<string> tracked = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> parents = new(StringComparer.OrdinalIgnoreCase);

    private int loaded;
    public bool Ready { get; private set; }
    public bool HasDuplicateNames => tracked.Count != loaded;

    public UntrackedPaths(GitIndex index, bool defer = false)
    {
        tracked.EnsureCapacity(index.Entries.Length);
        if (!defer) Prepare(index);
    }

    // The service builds this lookup in small pieces between requests.
    // Never retain entries: the index buffers are reused across writes.
    public UntrackedPaths Prepare(GitIndex index, int limit = int.MaxValue)
    {
        if (Ready) return this;
        int count = Math.Min(limit, index.Entries.Length - loaded);
        var directories = parents.GetAlternateLookup<ReadOnlySpan<char>>();
        foreach (ref readonly var entry in index.Entries.AsSpan(loaded, count))
        {
            tracked.Add(entry.Path);
            var path = entry.Path.AsSpan();
            int slash;
            while ((slash = path.LastIndexOf('/')) > 0)
            {
                path = path[..slash];
                if (!directories.Add(path)) break;
            }
        }
        loaded += count;
        Ready = loaded == index.Entries.Length;
        return this;
    }

    public bool IsTrackedDirectory(string path) =>
        parents.TryGetValue(path, out var actual) && path == actual;

    public bool IsTrackedFile(string path) =>
        tracked.TryGetValue(path, out var actual) && path == actual;

    public string? Boundary(string path)
    {
        if (!Ready)
            throw new InvalidOperationException("Incomplete path lookup.");
        var names = tracked.GetAlternateLookup<ReadOnlySpan<char>>();
        var directories = parents.GetAlternateLookup<ReadOnlySpan<char>>();
        foreach (var part in path.AsSpan().Split('/'))
        {
            var component = path.AsSpan()[part];
            if (component.IsEmpty || component is "." or ".." || component.Equals(".git", StringComparison.OrdinalIgnoreCase))
                return null;
            var prefix = path.AsSpan(0, part.End.Value);
            if (names.Contains(prefix)) return null;
            if (!directories.TryGetValue(prefix, out var actual)) return prefix.ToString();
            if (!prefix.SequenceEqual(actual)) return null;
        }
        return null; // 已跟踪文件的父目录发生变更, 不能只重列未跟踪项.
    }

    // A complete -uall result has already passed Git's ignore rules.
    // Normal mode collapses each wholly untracked subtree once. Keep
    // Git in charge if a path crosses any ambiguous index boundary.
    public bool Fold(StatusRecords all, StatusRecords normal)
    {
        var folded = new HashSet<string>(StringComparer.Ordinal);
        foreach (string name in all.Untracked)
        {
            string? prefix = Boundary(name);
            if (prefix == null) return false;
            folded.Add(prefix.Length == name.Length ? name : prefix + "/");
        }
        return normal.ReplaceUntracked(null, [.. folded]);
    }

    // Ordinary file names are complete in both modes. Only the
    // directories need expansion, including nested repositories.
    public bool Expand(Git git, StatusRecords normal, StatusRecords all)
    {
        var scopes = new HashSet<string>(StringComparer.Ordinal);
        foreach (string name in normal.Untracked)
        {
            if (!name.EndsWith('/')) continue;
            string dir = name[..^1];
            if (Boundary(dir) != dir) return false;
            scopes.Add(dir);
        }
        all.ReplaceUntracked(null, [.. normal.Untracked]);
        return scopes.Count == 0 || Refresh(git, all, "all", scopes);
    }

    public static bool Discover(Git git, StatusRecords snapshot, string mode,
        TreeScan tree, CancellationToken stop, out string[] ignored)
    {
        ignored = [];
        stop.ThrowIfCancellationRequested();
        if (mode == "no" || tree.OtherCount == 0) return true;
        string[] candidates = tree.Others;
        if (tree.OtherCount != candidates.Length)
            return ListOthers(git, snapshot, mode, null);

        var scopes = git.Visible(candidates);
        if (scopes == null) return false;
        ignored = tree.IgnoredRoots(scopes);
        if (!StatusRecords.Fits(scopes))
            tree.PruneIgnoredDirectories(scopes, git.Visible, stop);
        stop.ThrowIfCancellationRequested();
        return scopes.Count == 0 || Refresh(git, snapshot, mode, scopes);
    }

    public static bool Refresh(Git git, StatusRecords snapshot, string mode, HashSet<string> scopes)
    {
        if (mode == "no") return true;
        StatusRecords.RemoveDescendants(scopes);
        // Replace precisely the scope Git enumerated, including any
        // unchanged siblings brought into a compacted pathspec.
        if (StatusRecords.Fits(scopes))
            return ListOthers(git, snapshot, mode, scopes);
        var paths = StatusRecords.Compact(scopes);
        if (paths != null)
            return ListOthers(git, snapshot, mode,
                paths.ToHashSet(StringComparer.Ordinal));

        // Disjoint roots can arrive together, including delayed ReFS
        // directory notifications. Bound both the number of processes
        // and the UTF-16 command line. Apply all replies atomically.
        if (scopes.Count <= 512)
        {
            var groups = scopes.Chunk(128).ToArray();
            if (groups.All(group => group.Sum(x => x.Length + 3) <= 16000))
            {
                var found = new HashSet<string>(StringComparer.Ordinal);
                foreach (var group in groups)
                {
                    var batch = ReadOthers(git, mode,
                        group.ToHashSet(StringComparer.Ordinal));
                    if (batch == null) return false;
                    found.UnionWith(batch);
                }
                return snapshot.ReplaceUntracked(scopes, [.. found]);
            }
        }
        return ListOthers(git, snapshot, mode, null);
    }

    internal static bool ListOthers(Git git, StatusRecords snapshot,
        string mode, HashSet<string>? scopes)
    {
        var found = ReadOthers(git, mode, scopes);
        return found != null && snapshot.ReplaceUntracked(scopes, found);
    }

    private static string[]? ReadOthers(Git git, string mode,
        HashSet<string>? scopes)
    {
        var response = git.ListOthers(mode == "normal", scopes);
        if (response.Code != 0 || response.Error.Length != 0 ||
            response.Output.Length > 4 * 1024 * 1024) return null;
        return response.Utf8.Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }
}
