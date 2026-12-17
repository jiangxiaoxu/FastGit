using System.Diagnostics;

namespace FastGit;

// Only an unadorned, whole-tree listing with standard exclusions has
// a status mode. All other forms keep Git's output for the exact argv.
internal sealed record WorktreeListing(string? Mode, bool Nul, bool PossiblePrefix,
    bool Enumerate, bool Modified, bool Deleted)
{
    public static WorktreeListing? Parse(string[] args)
    {
        bool others = false, exclude = false, cached = false, ignored = false;
        bool modified = false, deleted = false, killed = false;
        bool directory = false, hideEmpty = false, tag = false, nul = false;
        bool pathsOnly = false, hasPaths = false, possiblePrefix = true;
        foreach (string arg in args)
        {
            if (!pathsOnly && arg.StartsWith('-'))
            {
                switch (arg)
                {
                    case "--": pathsOnly = true; break;
                    case "--others": others = true; break;
                    case "--modified": modified = true; break;
                    case "--deleted": deleted = true; break;
                    case "--killed": killed = true; break;
                    case "--cached": cached = true; break;
                    case "--ignored": ignored = true; break;
                    case "--exclude-standard" when !exclude: exclude = true; break;
                    case "--directory": directory = true; break;
                    case "--no-empty-directory": hideEmpty = true; break;
                    case "--full-name" or "--deduplicate": break;
                    case "-": return null;
                    default:
                        foreach (char flag in arg.AsSpan(1))
                        {
                            switch (flag)
                            {
                                case 'o': others = true; break;
                                case 'm': modified = true; break;
                                case 'd': deleted = true; break;
                                case 'k': killed = true; break;
                                case 'c': cached = true; break;
                                case 'i': ignored = true; break;
                                case 't' or 'v': tag = true; break;
                                case 'z': nul = true; break;
                                default: return null;
                            }
                        }
                        break;
                }
                continue;
            }

            if (!GitPath.IsSimplePathspec(arg)) return null;
            // A positive pathspec without a slash forces Git's common
            // directory prefix to be empty for the entire request.
            hasPaths = true;
            possiblePrefix &= arg.Contains('/');
        }
        // -ci, -di and -mi may read ignore files for tracked entries after
        // fill_directory has already reported the traversal inputs.
        if (!(others || modified || deleted || killed) ||
            ignored && (!others || !exclude || cached || modified || deleted)) return null;
        string? mode = null;
        if (others && !modified && !deleted && !killed && !hasPaths &&
            exclude && !cached && !ignored && !tag && directory == hideEmpty)
            mode = directory ? "normal" : "all";
        return new(mode, nul, hasPaths && possiblePrefix, others || killed, modified, deleted);
    }
}

internal sealed partial class Repository
{
    // Only listings independent of file contents can defer these checks.
    // A replacement, an ignore rule or another hard link can affect names.
    private bool CanDeferContentChecks(Changes changes) =>
        !changes.Objects && index != null && MayReconcileWorktree &&
        changes.Paths.Count <= 512 && changes.Paths.TrueForAll(item =>
            item.Kind == ChangeKind.Modified && !IsRule(item.Path) &&
            Files.TryFind(item.Path, out var entry) && Files.IsRegular(entry) &&
            FileIdentity.Inspect(Path.Combine(root, item.Path)) == FileIdentity.Links.Single);

    private Result? ListWorktree(Route route,
        out (string Request, string? Names)? cacheKey)
    {
        cacheKey = null;
        // Git can preserve the spelling of the caller's directory prefix
        // or prune the index before traversal. Never filter a full view.
        var request = route.Listing!;
        if (request.Mode != null && records.TryGetValue(request.Mode, out var view))
        {
            hits++;
            return Render(view);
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
        if ((request.PossiblePrefix || request.Modified) && current.HasGitlinks)
            return null;
        if (request.Modified)
        {
            // A write through another name can change ie_modified()
            // without a notification at the tracked path.
            TrackSmallIndex();
            if (watch.Tracked == null ||
                File.Exists(Path.Combine(layout.CommonDir, "objects", "info", "alternates")))
                return null;
        }
        // Only convert an existing tracked view. Without it TryNative
        // could start tracked discovery, including content filters.
        if (request.Mode is { } mode && !current.HasGitlinks &&
            records.ContainsKey(mode == "all" ? "normal" : "all") &&
            TryNative(mode, interruptible: true, allowFullListing: false) is { } converted)
            return Render(converted);

        // Git owns stat checks, ordering and duplicates (e.g. -dm).
        // Only directory walks can report traversal inputs.
        var result = ScanWithNotifications(_ => request.Enumerate
            ? git.ListOthers(route.Args) : git.Worktree(["ls-files", .. route.Args]));
        if (result.Code != 0 || result.Error.Length != 0 ||
            result.Output.Length > 256 * 1024 * 1024) return null;
        if (request.Modified || request.Deleted) fullScans++;
        if (result.Output.Length <= 16 * 1024 * 1024)
            cacheKey = (key, null);
        return result;

        Result Render(StatusRecords listing) => Result.Ok(listing.Others(
            request.Nul, layout.QuotePath, allowDirectories: true));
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
        // Stock Git may read a missing .gitignore from the index.
        if (index == null || Array.Exists(index.Entries, static e => e.SkipWorktree &&
            Path.GetFileName(e.Path).Equals(".gitignore", StringComparison.OrdinalIgnoreCase)))
            return false;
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
