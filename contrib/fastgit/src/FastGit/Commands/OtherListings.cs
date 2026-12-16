using System.Diagnostics;

namespace FastGit;

internal static class OtherListings
{
    internal enum Scope { All, Root, PossiblePrefix }

    public static Scope? Parse(string[] args)
    {
        bool others = false, exclude = false, pathsOnly = false;
        Scope scope = Scope.All;
        foreach (string arg in args)
        {
            if (!pathsOnly && arg.StartsWith('-'))
            {
                switch (arg)
                {
                    case "--": pathsOnly = true; break;
                    case "-o" or "--others": others = true; break;
                    case "--exclude-standard": exclude = true; break;
                    case "-z" or "--full-name": break;
                    default: return null;
                }
                continue;
            }

            if (!GitPath.IsSimplePathspec(arg)) return null;
            // A positive pathspec without a slash forces Git's common
            // directory prefix to be empty for the entire request.
            if (!arg.Contains('/')) scope = Scope.Root;
            else if (scope == Scope.All) scope = Scope.PossiblePrefix;
        }
        return others && exclude ? scope : null;
    }
}

internal sealed partial class Repository
{
    // Both kinds of listing are independent of a tracked file's contents.
    // A replacement, an ignore rule or another hard link can affect names.
    private bool CanDeferContentChecks(Changes changes) =>
        !changes.Objects && index != null && MayReconcileWorktree &&
        changes.Paths.Count <= 512 && changes.Paths.TrueForAll(item =>
            item.Kind == ChangeKind.Modified && !IsRule(item.Path) &&
            Files.TryFind(item.Path, out var entry) && Files.IsRegular(entry) &&
            FileIdentity.Inspect(Path.Combine(root, item.Path)) == FileIdentity.Links.Single);

    private Result? ListOthers(Route route,
        out (string Request, string? Names)? cacheKey)
    {
        cacheKey = null;
        // Git can preserve the spelling of the caller's directory prefix
        // or prune the index before traversal. Never filter a full view.
        bool full = route.OtherScope == OtherListings.Scope.All;
        if (full && records.TryGetValue("all", out var all))
        {
            hits++;
            return Render(all);
        }
        string key = ExactKey(route);
        if (exact.TryGetValue((key, null), out var cached))
        {
            hits++;
            return cached;
        }
        misses++;
        // Validate the index before starting Git. Reading a split index
        // can itself touch sharedindex.* and trigger another lookup.
        if (watch!.IndexStamp == default) return null;
        var current = Index;
        // A common prefix below a gitlink can prune the gitlink itself.
        // CanVerifyNames skips its subtree, including any local rules.
        if (route.OtherScope == OtherListings.Scope.PossiblePrefix && current.HasGitlinks)
            return null;
        // Only expand an existing tracked view. Without it TryNative
        // could start tracked discovery, including content filters.
        if (full && records.ContainsKey("normal") && !current.HasGitlinks &&
            TryNative("all", interruptible: true, allowFullListing: false)
                is { } expanded)
            return Render(expanded);

        // Publish only after the final drain. A verified content write
        // can wait. Any possible name change invalidates this reply,
        // even if the normal view still folds alike.
        var result = ScanWithNotifications(_ => git.ListOthers(route.Args));
        if (result.Code != 0 || result.Error.Length != 0 ||
            result.Output.Length > 256 * 1024 * 1024) return null;
        if (result.Output.Length <= 16 * 1024 * 1024)
            cacheKey = (key, null);
        return result;

        Result Render(StatusRecords view) => Result.Ok(view.Others(
            route.Args.Contains("-z"), layout.QuotePath, allFiles: true));
    }

    // External rules, gitdirs and an unlink on ReFS without journal
    // coverage can change the next answer without any notification.
    // This also applies to a retry in the same request.
    private void DiscardUnverifiedWorktree()
    {
        if (git.TakeUnverifiedNames() || watch is { CanRetainWorktree: false })
            DropWorktreeResults();
    }

    // A standalone backend using stock Git lacks the traversal signal.
    // Take the versions before reading any rules. Bound the extra
    // directory reads, including ignored subtrees.
    private bool CanVerifyNames()
    {
        long remaining = IgnoreInputs.ReadLimit;
        bool Remember(string path) => git.IgnoreInputs.Remember(path, ref remaining);

        long start = Stopwatch.GetTimestamp();
        int entries = 32768, directories = 1024;
        var pending = new Stack<DirectoryInfo>();
        var top = new DirectoryInfo(root);
        pending.Push(top);
        try
        {
            foreach (string path in layout.ExcludePaths)
                if (File.Exists(path) && !Remember(path)) return false;
            while (pending.TryPop(out var directory))
            {
                if (Stopwatch.GetElapsedTime(start).TotalMilliseconds > 160)
                    return false;
                foreach (var item in directory.EnumerateFileSystemInfos())
                {
                    if (--entries < 0) return false;
                    if (item.Name.Equals(".git", StringComparison.OrdinalIgnoreCase))
                    {
                        if (directory != top && (item is not DirectoryInfo ||
                            File.Exists(Path.Combine(item.FullName, "commondir")))) return false;
                    }
                    else if (item.Name.Equals(".gitignore", StringComparison.OrdinalIgnoreCase) &&
                        !Remember(item.FullName))
                        return false;
                    else if (item is DirectoryInfo child)
                    {
                        if (--directories < 0 ||
                            (child.Attributes & FileAttributes.ReparsePoint) != 0)
                            return false;
                        if (index is { HasGitlinks: true } &&
                            Files.TryFind(Path.GetRelativePath(root, child.FullName)
                                .Replace('\\', '/'), out var entry) && entry.Mode == 0xe000)
                            continue;
                        pending.Push(child);
                    }
                }
            }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
