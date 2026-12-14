namespace FastGit;

// 查找从根开始的第一个纯未跟踪子树. 两个层级之间的目录折叠由 Git 决定.
internal sealed class UntrackedPaths
{
    private readonly HashSet<string> tracked = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> parents = new(StringComparer.OrdinalIgnoreCase);

    public UntrackedPaths(GitIndex index)
    {
        tracked.EnsureCapacity(index.Entries.Length);
        var directories = parents.GetAlternateLookup<ReadOnlySpan<char>>();
        foreach (ref readonly var entry in index.Entries.AsSpan())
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
    }

    public string? Boundary(string path)
    {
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

    public static bool Discover(Git git, StatusRecords snapshot, string mode,
        TreeScan tree)
    {
        if (mode == "no" || tree.OtherCount == 0) return true;
        string[] candidates = tree.Others;
        if (tree.OtherCount != candidates.Length)
            return ListOthers(git, snapshot, mode, null);

        // TreeScan already excluded tracked paths. Avoid making Git match
        // each stdin line against the entire index again.
        var input = System.Text.Encoding.UTF8.GetBytes(string.Join('\0', candidates) + "\0");
        var ignored = git.Query(input, "check-ignore", "--no-index",
            "--stdin", "-z");
        if (ignored.Code is not (0 or 1) || ignored.Error.Length != 0) return false;
        var scopes = new HashSet<string>(candidates, StringComparer.Ordinal);
        scopes.ExceptWith(ignored.Utf8.Split('\0', StringSplitOptions.RemoveEmptyEntries));
        return scopes.Count == 0 || Refresh(git, snapshot, mode, scopes);
    }

    public static bool Refresh(Git git, StatusRecords snapshot, string mode, HashSet<string> scopes)
    {
        if (mode == "no") return true;
        // A complete untracked listing still preserves the tracked view
        // and its validated refresh plan. Only the listing is replaced.
        bool all = scopes.Count > 128 ||
            scopes.Sum(s => s.Length + 3) > 16000;
        return ListOthers(git, snapshot, mode, all ? null : scopes);
    }

    private static bool ListOthers(Git git, StatusRecords snapshot,
        string mode, HashSet<string>? scopes)
    {
        string[] collapse = mode == "normal" ? ["--directory", "--no-empty-directory"] : [];
        var response = git.Worktree(["--literal-pathspecs", "ls-files", "-z", "--others", "--exclude-standard",
            .. collapse, "--", .. scopes ?? []]);
        if (response.Code != 0 || response.Error.Length != 0 || response.Output.Length > 4 * 1024 * 1024)
            return false;
        string[] found = response.Utf8.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        return snapshot.ReplaceUntracked(scopes, found);
    }
}
