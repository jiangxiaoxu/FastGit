namespace FastGit;

internal sealed record Changes(bool Metadata, bool Lost,
    List<PathChange> Paths, string? Reason, bool Index, bool Refs,
    bool Objects, Stamp PreviousIndex)
{
    public bool Any =>
        Metadata || Lost || Index || Refs || Objects || Paths.Count != 0;
    public bool RefsOrObjectsOnly => (Refs || Objects) &&
        !Index && !Metadata && !Lost && Paths.Count == 0;
    public bool UntrackedRemoval { get; init; }
    public bool JournalWrite { get; init; }
    public bool RelistImport { get; init; }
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
    public bool MayHaveLinkChanges => journal?.LinksChanged != false;
    public bool JournalBlocked => journal?.RetryLater == true;
    public Stamp IndexStamp => index;
    public FileIdentity RootIdentity => worktree.Identity;
    public int BufferBytes => worktree.BufferBytes;
    public int PeakBatchBytes => worktree.PeakBatchBytes;
    public int PeakQueueBytes => worktree.PeakQueueBytes;
    public TrackedFileIds? Tracked { get; set; }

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
        worktree = new DirectoryWatch(layout.Root, true, worktree: true);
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

    private static bool IsRule(ReadOnlySpan<char> name)
    {
        const StringComparison cmp = StringComparison.OrdinalIgnoreCase;
        return name.Equals(".git", cmp) || name.Equals(".gitignore", cmp) ||
            name.Equals(".gitattributes", cmp) ||
            name.Equals(".gitmodules", cmp);
    }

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
            foreach (var part in path.Split('/'))
            {
                if (IsRule(path[part]))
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

    // Match every removed name to its first surviving ancestor. Keep
    // original events for Git to recheck the entire affected scope.
    internal static bool CanRelist(
        IReadOnlyList<JournalFence.DeletedTree> trees,
        UntrackedPaths? knownPaths, Changes changes)
    {
        if (changes.Metadata || changes.Lost || changes.Index ||
            changes.Refs || changes.Objects || trees.Count == 0 ||
            knownPaths is not { Ready: true })
            return false;

        static bool Invalid(ReadOnlySpan<char> path)
        {
            foreach (var part in path.Split('/'))
                if (path[part] is "" or "." or ".." || IsRule(path[part]))
                    return true;
            return false;
        }

        static ReadOnlySpan<char> Parent(ReadOnlySpan<char> path) =>
            path[..Math.Max(0, path.LastIndexOf('/'))];

        var surviving = new Dictionary<string, int>(StringComparer.Ordinal);
        var seen = new (int Count, int Roots, int Created)[trees.Count];
        for (int i = 0; i < trees.Count; i++)
        {
            var tree = trees[i];
            if (tree.Roots < 1 || tree.Count <= tree.Roots ||
                tree.Parent.Length == 0 || Invalid(tree.Parent) ||
                knownPaths.Boundary(tree.Parent) == null ||
                !surviving.TryAdd(tree.Parent, i)) return false;
        }

        var removed = new HashSet<string>(StringComparer.Ordinal);
        var added = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in changes.Paths)
        {
            if (Invalid(item.Path)) return false;
            switch (item.Kind)
            {
                case ChangeKind.Modified: break;
                case ChangeKind.Added:
                    if (removed.Contains(item.Path) || !added.Add(item.Path))
                        return false;
                    break;
                case ChangeKind.Removed:
                    if (!removed.Add(item.Path)) return false;
                    break;
                default: return false;
            }
        }
        if (!added.IsSubsetOf(removed)) return false;

        var names = removed.GetAlternateLookup<ReadOnlySpan<char>>();
        var roots = surviving.GetAlternateLookup<ReadOnlySpan<char>>();
        foreach (var item in changes.Paths)
        {
            if (item.Kind == ChangeKind.Added) continue;
            var parent = Parent(item.Path);
            if (item.Kind == ChangeKind.Modified)
            {
                if (removed.Contains(item.Path) ||
                    surviving.ContainsKey(item.Path)) continue;
                // Keep ordinary edits outside the removed forests. A
                // sibling change cannot stand in for a missing child.
                if (roots.ContainsKey(parent) || names.Contains(parent) ||
                    knownPaths.Boundary(item.Path) == null &&
                    !knownPaths.IsTrackedFile(item.Path)) return false;
                continue;
            }
            bool direct = !names.Contains(parent);
            while (names.Contains(parent)) parent = Parent(parent);
            if (!roots.TryGetValue(parent, out int i)) return false;
            seen[i].Count++;
            if (direct) seen[i].Roots++;
            if (added.Contains(item.Path)) seen[i].Created++;
        }
        for (int i = 0; i < trees.Count; i++)
        {
            var tree = trees[i];
            if (seen[i] != (tree.Count, tree.Roots, tree.Created))
                return false;
        }
        return true;
    }

    public Changes Drain(bool publishing = false, bool cachedOutput = false,
        Func<UntrackedPaths?>? relist = null,
        IgnoredDirectories? ignored = null)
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
        List<JournalFence.DeletedTree>? deleted = null;
        List<JournalFence.FileWrite>? writes = null;
        var imports = ignored != null && !publishing && !changedIndex &&
            !metadata && !refs && journal != null
            ? new ImportedDirectories() : null;
        string? reason = journal?.Drain(parents, out ambiguous, out deleted,
            out writes, imports, Tracked == null ? null : Tracked.Observe);
        if (ambiguous) renewal.Block();
        bool lost = reason != null;
        List<PathChange> events = [];
        if (!worktree.Drain(events))
        {
            lost = true;
            reason ??= worktree.LastLoss ?? "watcher overflow";
        }
        List<PathChange> paths = [];
        foreach (var item in events)
        {
            if (layout.IsGitInput(item.Path))
            {
                metadata = true;
                invalidation ??= "configuration or rule changed";
            }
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
        // ID matches supplement the worktree events but cannot explain
        // a missing directory notification or a gap in monitoring.
        Tracked?.AppendTo(paths);
        metadata |= (refs || objects) && layout.RefDependentConfig;
        bool journalWrite = false;
        bool relistImport = false;
        if (parents.Any(p =>
            !p.Equals(".git", StringComparison.OrdinalIgnoreCase) &&
            !p.StartsWith(".git/", StringComparison.OrdinalIgnoreCase)))
        {
            // A late close can follow a write already seen by the watch.
            // Never infer a filename from an unrelated notification.
            // Recover one verified, single-link file by ID or rebuild.
            if (!publishing && !lost && !metadata && !refs && !objects &&
                !changedIndex && !ambiguous && deleted == null &&
                paths.Count == 0 && ignored != null &&
                parents.Count == 1 && writes is [var write] &&
                parents.Contains(write.Parent) &&
                journal!.ResolveWrite(write) is { } file &&
                ignored.Covers(file))
            {
                paths.Add(new(file, ChangeKind.Modified));
                journalWrite = true;
            }
            else if (imports != null && !lost && !metadata && !refs &&
                !objects && !changedIndex && deleted == null &&
                imports.CanRelist(journal!, ignored!, paths, parents))
            {
                // Moving a populated directory can report only its
                // new name. Keep the entire batch for a Git relist.
                relistImport = true;
            }
            else
            {
                lost = true;
                reason ??= "USN directory without matching notifications";
            }
        }
        // A verified late data write can renew like an ordinary edit.
        // All other unmatched parents except Git cookies block renewal.
        if (!journalWrite && renewal.Eligible && parents.Any(p =>
            !p.StartsWith(".git/", StringComparison.Ordinal) ||
            !IsCookieDirectory(p.AsSpan(5))))
            renewal.Block();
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
            changedIndex, refs, objects, previous)
        {
            JournalWrite = journalWrite,
            RelistImport = relistImport
        };
        if (deleted != null && !lost)
        {
            var known = publishing || metadata || changedIndex ||
                refs || objects ? null : relist?.Invoke();
            if (!CanRelist(deleted, known, changes))
            {
                renewal.Block();
                return changes with
                {
                    Lost = true, Reason = JournalFence.DeletedDirectory
                };
            }
            // A late removal with the same count may name another
            // subtree. Always relist from the actual USN ancestor.
            foreach (var tree in deleted)
                paths.Add(new(known!.Boundary(tree.Parent)!,
                    ChangeKind.Modified));
            if (paths.All(item => item.Kind != ChangeKind.Modified ||
                known!.Boundary(item.Path) != null))
                changes = changes with { UntrackedRemoval = true };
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
