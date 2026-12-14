namespace FastGit;

internal sealed record Changes(bool Metadata, bool Lost,
    List<PathChange> Paths, string? Reason, bool Index, bool Refs,
    bool Objects, Stamp PreviousIndex)
{
    public bool Any =>
        Metadata || Lost || Index || Refs || Objects || Paths.Count != 0;
    public bool RefsOrObjectsOnly => (Refs || Objects) &&
        !Index && !Metadata && !Lost && Paths.Count == 0;
}

internal sealed class Observation : IDisposable
{
    private readonly RepositoryLayout layout;
    private readonly DirectoryWatch worktree;
    private readonly DirectoryWatch? repository;
    private readonly DirectoryWatch? common;
    private readonly JournalFence? journal;
    private Stamp index, head, packed;
    private readonly string headPath, packedPath;
    private long checkedSince = Environment.TickCount64;
    private readonly Renewal renewal;
    private readonly FileIdentity? initialIndex;
    private readonly FileIdentity? infoDirectory;
    public const int WatchOnlyLifetimeMs = 30_000;
    public bool HasJournal => journal != null;
    public bool JournalBlocked => journal?.RetryLater == true;
    public Stamp IndexStamp => index;
    public FileIdentity RootIdentity => worktree.Identity;

    // Borrowed wait handles. Refresh the wait set after replacing this
    // observation or reaching the budget of any one of the watches.
    public WaitHandle[] Signals { get; }
    public bool CanCollect => worktree.CanCollect &&
        repository?.CanCollect != false && common?.CanCollect != false;

    // Unverified worktree notifications, including .git. Borrow only
    // until Collect or Drain. Never use this preview to certify a reply.
    public ReadOnlySpan<PathChange> CollectedPaths => worktree.CollectedPaths;

    public Observation(RepositoryLayout layout, bool useJournal)
    {
        this.layout = layout;
        headPath = Path.Combine(layout.GitDir, "HEAD");
        packedPath = Path.Combine(layout.CommonDir, "packed-refs");
        worktree = new DirectoryWatch(layout.Root, true);
        try
        {
            if (!layout.GitDir.Equals(Path.Combine(layout.Root, ".git"), StringComparison.OrdinalIgnoreCase))
                repository = new DirectoryWatch(layout.GitDir, true);
            if (!layout.CommonDir.Equals(layout.GitDir, StringComparison.OrdinalIgnoreCase))
                common = new DirectoryWatch(layout.CommonDir, true);
            Signals = new WaitHandle[1 + (repository == null ? 0 : 1) +
                (common == null ? 0 : 1)];
            Signals[0] = worktree.Signal;
            if (repository != null) Signals[1] = repository.Signal;
            if (common != null) Signals[^1] = common.Signal;
            if (useJournal) journal = JournalFence.TryOpen(layout.Root);
            renewal = new Renewal(HasJournal);
            index = Stamp.Read(layout.IndexPath);
            infoDirectory = FileIdentity.At(Path.Combine(layout.CommonDir,
                "info"));
            if (HasJournal) initialIndex = FileIdentity.At(layout.IndexPath);
            head = Stamp.Read(headPath);
            packed = Stamp.Read(packedPath);
        }
        catch { Dispose(); throw; }
    }

    // Notifications can precede the USN record. Retain them until the
    // next regular drain, including the final check during a query.
    public int Collect()
    {
        if (!CanCollect) return 0;
        int duplicates = worktree.CollectWorktree();
        repository?.Collect();
        common?.Collect();
        return duplicates;
    }

    public bool StillWatchingOriginalPaths() =>
        FileIdentity.At(layout.Root) == worktree.Identity &&
        (repository == null ||
            FileIdentity.At(layout.GitDir) == repository.Identity) &&
        (common == null ||
            FileIdentity.At(layout.CommonDir) == common.Identity);

    public bool AcceptPublishedIndex(byte[] published)
    {
        // 只忽略这次自写产生的 index 通知. 其余事件保持有效, 并以最终落盘字节核实所有权.
        var before = index;
        index = Stamp.Read(layout.IndexPath);
        return index.Modified >= before.Modified && !Drain(true).Any &&
            IndexWriter.Matches(layout.IndexPath, published);
    }

    // Git's own FSMonitor touches a cookie for each synchronization.
    // A linked worktree can report it through both metadata watches.
    // Call only for paths relative to a confirmed Git directory.
    internal static bool IsCookieDirectory(ReadOnlySpan<char> path)
    {
        const string linked = "worktrees/";
        if (path.StartsWith(linked, StringComparison.Ordinal))
        {
            path = path[linked.Length..];
            int slash = path.IndexOf('/');
            if (slash <= 0) return false;
            path = path[(slash + 1)..];
        }
        return path.SequenceEqual("fsmonitor--daemon/cookies");
    }

    internal enum Lifetime { Current, Verify, Expired }

    internal sealed class Renewal(bool hasJournal)
    {
        private readonly int lifetime = hasJournal
            ? 300_000 : WatchOnlyLifetimeMs;
        public bool Eligible { get; private set; } = hasJournal;

        public void Block() => Eligible = false;

        // A rule or nested repository can affect more than this name.
        public void ObservePath(ReadOnlySpan<char> path)
        {
            if (!Eligible) return;
            const StringComparison cmp = StringComparison.OrdinalIgnoreCase;
            foreach (var part in path.Split('/'))
            {
                var name = path[part];
                if (name.Equals(".git", cmp) ||
                    name.Equals(".gitignore", cmp) ||
                    name.Equals(".gitattributes", cmp) ||
                    name.Equals(".gitmodules", cmp))
                {
                    Block();
                    return;
                }
            }
        }

        public Lifetime Decide(long elapsed)
        {
            if (elapsed <= lifetime) return Lifetime.Current;
            return Eligible ? Lifetime.Verify : Lifetime.Expired;
        }
    }

    // USN gives us counts and the surviving parent, not deleted names.
    // Require a single connected tree of exact removals. Directory
    // timestamps may also change as their children are removed.
    internal static bool CanRelist(JournalFence.DeletedTree tree,
        UntrackedPaths? knownPaths, Changes changes)
    {
        if (changes.Metadata || changes.Lost || changes.Index ||
            changes.Refs || changes.Objects || tree.Count < 2 ||
            knownPaths is not { Ready: true } ||
            knownPaths.Boundary(tree.Parent) == null)
            return false;

        static bool Invalid(ReadOnlySpan<char> name) =>
            name is "" or "." or ".." ||
            name.Equals(".git", StringComparison.OrdinalIgnoreCase);

        var parent = tree.Parent.AsSpan();
        foreach (var part in parent.Split('/'))
            if (Invalid(parent[part])) return false;

        var removed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in changes.Paths)
        {
            if (item.Kind == ChangeKind.Modified) continue;
            if (item.Kind != ChangeKind.Removed || !removed.Add(item.Path))
                return false;
        }
        if (removed.Count != tree.Count) return false;

        int direct = 0;
        var names = removed.GetAlternateLookup<ReadOnlySpan<char>>();
        foreach (var item in changes.Paths)
        {
            if (item.Kind == ChangeKind.Modified)
            {
                if (!removed.Contains(item.Path)) return false;
                continue;
            }
            var path = item.Path.AsSpan();
            int slash = path.LastIndexOf('/');
            if (slash <= 0 || Invalid(path[(slash + 1)..])) return false;
            if (path[..slash].SequenceEqual(parent)) direct++;
            else if (!names.Contains(path[..slash])) return false;
        }
        return direct == 1;
    }

    public Changes Drain(bool publishing = false, bool cachedOutput = false,
        UntrackedPaths? knownPaths = null)
    {
        string? invalidation = !StillWatchingOriginalPaths()
            ? "directory identity changed"
            : layout.HasChanged ? "configuration or rule changed" : null;
        bool metadata = invalidation != null;
        var previous = index;
        bool changedIndex = Changed(ref index, layout.IndexPath);
        bool objects = false;
        bool refs = Changed(ref head, headPath);
        refs |= Changed(ref packed, packedPath);
        if (refs) renewal.Block();
        PrefetchBatch? prefetch = null;
        var parents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void ObserveGitPath(string path, ChangeKind kind, string gitDir,
            string? worktreePath = null)
        {
            const StringComparison cmp = StringComparison.OrdinalIgnoreCase;
            // ReFS can deliver a late timestamp change for the info
            // directory after init. Keep checking the rule files above,
            // all child events and any replacement of the directory.
            if (kind == ChangeKind.Modified && path.Equals("info", cmp) &&
                infoDirectory != null &&
                FileIdentity.At(Path.Combine(gitDir, path)) == infoDirectory)
                return;
            if (renewal.Eligible)
            {
                int end = path.LastIndexOf('/');
                if (end < 0 || !IsCookieDirectory(path.AsSpan(0, end)))
                {
                    if (!(prefetch ??= new()).Accept(path, kind))
                        renewal.Block();
                    else if (worktreePath != null && parents.Count != 0)
                        parents.Remove(worktreePath[
                            ..worktreePath.LastIndexOf('/')]);
                }
            }
            if (path.EndsWith(".lock", cmp)) return;
            int slash = path.IndexOf('/');
            string top = slash < 0 ? path : path[..slash];
            switch (top.ToLowerInvariant())
            {
                case "index":
                    changedIndex |= !publishing;
                    break;
                // A pack or loose object can change abbreviated OIDs
                // in diff --raw without any ref or index update.
                case "objects" when cachedOutput:
                    objects = true;
                    break;
                // Force a new HEAD comparison and fresh operation
                // headers, retaining the continuous worktree watch.
                case "head" or "packed-refs" or "refs" or "merge_head" or
                    "merge_msg" or "merge_mode" or "squash_msg" or
                    "cherry_pick_head" or "revert_head" or "rebase_head" or
                    "rebase-merge" or "rebase-apply" or "sequencer":
                    refs = true;
                    break;
                case "commondir" or "gitdir" or "config" or
                    "config.worktree" or "hooks" or "info" or "reftable" or
                    "shallow" or "modules" or "bisect_log":
                    metadata = true;
                    invalidation ??= "Git metadata: " + top;
                    break;
                case "logs" when path.Equals("logs/refs/stash", cmp):
                    refs = true;
                    break;
            }
        }

        bool ambiguous = false;
        JournalFence.DeletedTree? deleted = null;
        string? reason = journal?.Drain(parents, out ambiguous, out deleted);
        if (ambiguous) renewal.Block();
        bool lost = reason != null;
        List<PathChange> events = [];
        lost |= !worktree.Drain(events);
        List<PathChange> paths = [];
        foreach (var item in events)
        {
            if (item.Path.StartsWith(".git/", StringComparison.OrdinalIgnoreCase))
                ObserveGitPath(item.Path[5..], item.Kind, layout.GitDir,
                    item.Path);
            else if (item.Path.Equals(".git",
                StringComparison.OrdinalIgnoreCase))
            {
                renewal.Block();
                metadata |= repository != null;
            }
            else
            {
                paths.Add(item);
                renewal.ObservePath(item.Path);
                int slash = item.Path.LastIndexOf('/');
                parents.Remove(slash < 0 ? "" : item.Path[..slash]);
            }
        }
        // USN records have no names. Only discount a metadata parent
        // matched by a specific maintenance notification, or a cookie.
        if (renewal.Eligible && parents.Any(p =>
            !p.StartsWith(".git/", StringComparison.Ordinal) ||
            !IsCookieDirectory(p.AsSpan(5))))
            renewal.Block();
        // 卷日志有变化而工作树通知没有覆盖对应目录时, 禁止复用原结果.
        if (parents.Any(p => !p.Equals(".git", StringComparison.OrdinalIgnoreCase) &&
            !p.StartsWith(".git/", StringComparison.OrdinalIgnoreCase)))
        {
            lost = true;
            reason = "USN directory without matching notifications";
        }
        if (repository != null)
        {
            events.Clear();
            lost |= !repository.Drain(events);
            foreach (var item in events)
                ObserveGitPath(item.Path, item.Kind, layout.GitDir);
        }
        if (common != null)
        {
            events.Clear();
            lost |= !common.Drain(events);
            foreach (var item in events)
                ObserveGitPath(item.Path, item.Kind, layout.CommonDir);
        }
        metadata |= (refs || objects) && layout.RefDependentConfig;
        // Keep every ordinary path in Changes. Writer probes queue it and
        // EnsureFresh reconciles it or drops the affected views before a
        // reply. Any path arriving during the query still forces a retry.
        if (changedIndex || metadata || lost ||
            prefetch is { Confirmed: false })
            renewal.Block();
        if (renewal.Decide(Environment.TickCount64 - checkedSince) ==
            Lifetime.Expired)
        {
            metadata = true;
            invalidation ??= "snapshot expired";
        }
        reason ??= lost ? "watcher overflow" : metadata
            ? invalidation ?? "Git metadata event" :
            paths.Count > 0 ? $"{paths.Count} worktree events " +
                $"({paths[0].Kind} {paths[0].Path})" :
            changedIndex ? "index update" :
            refs ? "reference or operation update" :
            objects ? "object database update" : null;
        var changes = new Changes(metadata, lost, paths, reason,
            changedIndex, refs, objects, previous);
        // Incremental will use the original removals to relist the
        // entire untracked boundary with Git. All other callers fail
        // closed, including writer probes and publication checks.
        if (deleted is { } tree && !lost &&
            (publishing || !CanRelist(tree, knownPaths, changes)))
        {
            renewal.Block();
            return changes with
            {
                Lost = true, Reason = JournalFence.DeletedDirectory
            };
        }
        return changes;
    }

    // Only a foreground query can perform the periodic Git check.
    // A writer probe may already have consumed events in this period.
    public bool WithinLifetime(Git git)
    {
        long now = Environment.TickCount64;
        Lifetime state = renewal.Decide(now - checkedSince);
        if (state == Lifetime.Current) return true;
        if (state == Lifetime.Expired || initialIndex == null ||
            FileIdentity.At(layout.IndexPath) != initialIndex ||
            !layout.ConfirmQuietBaseline(git)) return false;
        checkedSince = now;
        return true;
    }

    private static bool Changed(ref Stamp before, string path)
    {
        Stamp current = Stamp.Read(path);
        if (current == before) return false;
        before = current;
        return true;
    }

    public void Dispose()
    {
        journal?.Dispose();
        common?.Dispose();
        repository?.Dispose();
        worktree.Dispose();
    }
}
