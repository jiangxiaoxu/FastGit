namespace FastGit;

internal sealed record ListingWrite(string Path, JournalFence.FileWrite File);

internal sealed record Changes(bool Metadata, bool Lost,
    List<PathChange> Paths, string? Reason, bool Index, bool Refs,
    bool Objects, Stamp PreviousIndex)
{
    public bool Any =>
        Metadata || Lost || RebuildWorktree || Index || Refs || Objects || Paths.Count != 0;
    public bool RefsOrObjectsOnly => (Refs || Objects) &&
        !Index && !Metadata && !Lost && !RebuildWorktree && Paths.Count == 0;
    public bool RebuildWorktree { get; init; }
    public HashSet<UInt128>? Written { get; init; }
    public bool UntrackedRemoval { get; init; }
    public bool JournalWrite { get; init; }
    public ListingWrite? ListingWrite { get; init; }
    public string[]? LinkedWrite { get; init; }
    public bool RelistImport { get; init; }
    public string? GapDetail { get; init; }
}

internal sealed class Observation : IDisposable
{
    private readonly RepositoryLayout layout;
    private readonly IgnoreInputs ignoreInputs;
    private readonly DirectoryWatch worktree;
    private readonly DirectoryWatch? repository;
    private readonly DirectoryWatch? common;
    private readonly JournalFence? journal;
    private Stamp index, head, packed;
    private readonly string headPath, packedPath;
    private readonly string? linkedPath;
    private long checkedSince = Environment.TickCount64;
    private readonly Renewal renewal;
    private FileIdentity? expectedIndex;
    private readonly FileIdentity? gitDirectory;
    private IndexPublication? publication;
    private LfsSnapshots? snapshots;
    private readonly FileIdentity? infoDirectory;
    public const int WatchOnlyLifetimeMs = 30_000;
    public bool HasJournal => journal != null;
    internal string? VolumeFormat { get; }
    public bool CanRetainWorktree { get; }
    internal long RecoveredDeletes => journal?.RecoveredDeletes ?? 0;
    internal long RecoveredDeletesFromMemory => journal?.RecoveredDeletesFromMemory ?? 0;
    internal int CachedOutsideParents => journal?.CachedOutsideParents ?? 0;
    internal long OutsideParentHits => journal?.OutsideParentHits ?? 0;
    internal long TransientDirectories => journal?.TransientDirectories ?? 0;
    internal long NtfsUnlinks => journal?.NtfsUnlinks ?? 0;
    internal long NtfsUnlinksFromHistory => journal?.NtfsUnlinksFromHistory ?? 0;
    internal long JournalPagesPrefetched => journal?.JournalPagesPrefetched ?? 0;
    internal long JournalPagesReused => journal?.JournalPagesReused ?? 0;
    public bool MayHaveLinkChanges => journal?.LinksChanged != false;
    public bool JournalBlocked => journal?.RetryLater == true;
    public string? RenewalBlocker => renewal.Blocker;
    public string? RenewalDetail => renewal.Detail;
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

    public Observation(RepositoryLayout layout, bool useJournal, IgnoreInputs ignoreInputs,
        InitialUnlinks? initial)
    {
        this.layout = layout;
        this.ignoreInputs = ignoreInputs;
        headPath = Path.Combine(layout.GitDir, "HEAD");
        packedPath = Path.Combine(layout.CommonDir, "packed-refs");
        worktree = new DirectoryWatch(layout.Root, true, worktree: true);
        try
        {
            if (!layout.GitDir.Equals(Path.Combine(layout.Root, ".git"), StringComparison.OrdinalIgnoreCase))
                repository = new DirectoryWatch(layout.GitDir, true);
            if (!layout.CommonDir.Equals(layout.GitDir, StringComparison.OrdinalIgnoreCase))
            {
                common = new DirectoryWatch(layout.CommonDir, true);
                linkedPath = Path.GetRelativePath(layout.CommonDir, layout.GitDir)
                    .Replace('\\', '/');
            }
            Signals = new WaitHandle[1 + (repository == null ? 0 : 1) +
                (common == null ? 0 : 1)];
            Signals[0] = worktree.Signal;
            if (repository != null) Signals[1] = repository.Signal;
            if (common != null) Signals[^1] = common.Signal;
            if (useJournal)
                journal = JournalFence.TryOpen(layout.Root, layout,
                    initial?.Volume == RootIdentity.Volume ? initial : null);
            // On ReFS an open reader can hide a removal from both a
            // directory watch and the parent directory timestamps.
            VolumeFormat = JournalFence.GetVolumeFormat(layout.Root);
            CanRetainWorktree = HasJournal || VolumeFormat is not ("ReFS" or null);
            renewal = new Renewal(HasJournal);
            index = Stamp.Read(layout.IndexPath);
            infoDirectory = FileIdentity.At(Path.Combine(layout.CommonDir,
                "info"));
            gitDirectory = repository?.Identity ?? FileIdentity.At(layout.GitDir);
            if (HasJournal)
            {
                expectedIndex = FileIdentity.At(layout.IndexPath);
                snapshots = BeginLfsChecks();
                if (snapshots != null) journal!.CheckInitialLfsUnlink(snapshots);
            }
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

    // Only the idle service loop schedules this, never a scan worker.
    internal bool WarmJournal() => CanCollect && !CollectedPaths.IsEmpty &&
        journal?.WarmJournal() == true;

    public bool StillWatchingOriginalPaths() =>
        FileIdentity.At(layout.Root) == worktree.Identity &&
        (repository == null ||
            FileIdentity.At(layout.GitDir) == repository.Identity) &&
        (common == null ||
            FileIdentity.At(layout.CommonDir) == common.Identity);

    // A full queue can still be intact. Only a recorded loss or a
    // verified change of baseline can veto the in-progress tree walk.
    internal ScanInterruption? CheckScan(ref JournalFence.ScanProgress progress)
    {
        if ((worktree.LastLoss ?? repository?.LastLoss ?? common?.LastLoss) is { } loss)
            return new(loss, true);
        if (!StillWatchingOriginalPaths()) return new("directory identity changed");
        if (layout.HasChanged) return new("configuration or rule changed");
        if (index != Stamp.Read(layout.IndexPath)) return new("index changed during scan");
        return journal?.ScanGap(layout.Root, ref progress, snapshots) is { } gap
            ? new(gap, true, journal.GapDetail) : null;
    }

    public bool AcceptPublishedIndex(PublishedIndex published, out Changes changes)
    {
        var before = index;
        index = Stamp.Read(layout.IndexPath);
        var proof = publication;
        try
        {
            changes = Drain(publishing: true);
            if (index.Modified < before.Modified || changes.Any ||
                !IndexWriter.Matches(layout.IndexPath, published.Data,
                    out var actual))
            {
                renewal.Block("index");
                return false;
            }
            // A byte-identical replacement is still another writer.
            // Keep the original deadline and every previous blocker.
            if (actual != null && published.Identity != null &&
                actual != published.Identity)
            {
                renewal.Block("index-identity");
                return false;
            }
            if (!renewal.Eligible) return true;
            if (actual == null || published.Identity == null ||
                expectedIndex == null || expectedIndex != published.Previous ||
                gitDirectory != FileIdentity.At(layout.GitDir))
                renewal.Block("index-identity");
            else if (proof?.Confirmed(published) != true)
                renewal.Block("index");
            else
                expectedIndex = actual;
            return true;
        }
        finally { publication = null; }
    }

    private IndexPublication? BeginPublication()
    {
        if (gitDirectory is not { } directory ||
            directory.Volume != RootIdentity.Volume ||
            expectedIndex is not { } previous ||
            layout.IndexPath != Path.Combine(layout.GitDir, "index"))
            return null;
        return new(directory, previous, linkedPath);
    }

    // Stock Git and other worktrees can share this store. Capture its
    // physical identity before the first temporary file appears.
    private LfsSnapshots? BeginLfsChecks()
    {
        if (!layout.StandardLfs || Git.InstallRoot == null) return null;
        string store = Path.Combine(layout.CommonDir, "lfs");
        string path = Path.Combine(store, "tmp");
        if (layout.ContainsGitInput(path) ||
            FileIdentity.At(path) is not { } id || id.Volume != RootIdentity.Volume ||
            FileIdentity.At(store) is not { } storage || storage.Volume != id.Volume ||
            !Git.HasBundledTools || layout.HasInputIn(path, id))
            return null;
        return new(path, id, storage);
    }

    internal LfsSnapshots? LfsChecks() => renewal.Eligible ? snapshots : null;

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

    internal static bool IsRenewalBlocker(string? value) => value is
        "watch-only" or "rule" or "refs" or "index" or "index-lock" or
        "metadata" or "prefetch" or "ambiguous-usn" or "unmatched-usn" or
        "gap" or "index-identity" or "baseline" or "lfs";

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
        public string? Blocker { get; private set; } =
            hasJournal ? null : "watch-only";
        public bool Eligible => Blocker == null;

        public string? Detail { get; private set; }

        public void Block(string reason = "metadata", string? detail = null)
        {
            if (!Eligible) return;
            Blocker = reason;
            Detail = detail;
        }

        // A rule or nested repository can affect more than this name.
        public void ObservePath(ReadOnlySpan<char> path)
        {
            if (!Eligible) return;
            foreach (var part in path.Split('/'))
            {
                if (IsRule(path[part]))
                {
                    Block("rule");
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
        if (changes.Metadata || changes.Lost || changes.RebuildWorktree || changes.Index ||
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
                tree.Scope.Length == 0 || Invalid(tree.Scope) ||
                knownPaths.Boundary(tree.Scope) == null ||
                !surviving.TryAdd(tree.Parent, i)) return false;
            if (tree.RemovedRoot != null && (trees.Count != 1 ||
                tree.Parent.Length != 0 || tree.Roots != 1 || tree.Created != 0 ||
                tree.Scope.Contains('/') || tree.Rewritten)) return false;
            if (tree.Rewritten && (trees.Count != 1 || tree.Count != 2 ||
                tree.Created != 0 || tree.Parent.Contains('/') ||
                !MatchesRewrite(tree.Parent, changes.Paths))) return false;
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
            if (direct && trees[i].RemovedRoot is { } root && item.Path != root)
                return false;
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

    // A closed data write followed by two final deletes must match one
    // file and its immediate directory, in order. Keep unrelated tracked
    // edits for the normal stat and content checks.
    private static bool MatchesRewrite(string parent, List<PathChange> paths)
    {
        int first = paths.FindIndex(p => p.Kind == ChangeKind.Removed);
        if (first < 1) return false;
        int second = paths.FindIndex(first + 1, p => p.Kind == ChangeKind.Removed);
        if (second < 0) return false;
        string file = paths[first].Path, folder = paths[second].Path;
        if (folder.LastIndexOf('/') != parent.Length ||
            !folder.StartsWith(parent, StringComparison.Ordinal) ||
            file.LastIndexOf('/') != folder.Length ||
            !file.StartsWith(folder, StringComparison.Ordinal) ||
            !IgnoredDirectories.ValidPath(file)) return false;
        return paths.FindIndex(0, first,
            p => p.Kind == ChangeKind.Modified && p.Path == file) >= 0;
    }

    public Changes Drain(bool publishing = false, bool cachedOutput = false,
        Func<UntrackedPaths?>? relist = null,
        IgnoredDirectories? ignored = null, bool ownIndexLock = false,
        WorktreeFiles? trackedFiles = null, bool largeRead = false, bool gitlinks = false,
        bool listing = false, ListingWrite? previousWrite = null)
    {
        string? invalidation = !StillWatchingOriginalPaths()
            ? "directory identity changed"
            : layout.HasChanged ? "configuration or rule changed" : null;
        bool metadata = invalidation != null;
        var previous = index;
        bool changedIndex = Changed(ref index, layout.IndexPath);
        bool objects = false;
        ObjectBatch? objectBatch = null;
        bool refs = Changed(ref head, headPath);
        refs |= Changed(ref packed, packedPath);
        if (metadata) renewal.Block();
        if (changedIndex) renewal.Block("index");
        if (refs) renewal.Block("refs");
        if (ownIndexLock && renewal.Eligible)
        {
            publication ??= BeginPublication();
            if (publication == null) renewal.Block("index-identity");
        }
        else if (!publishing && publication != null)
        {
            // Never reuse a rolled-back or disqualified sequence.
            publication = null;
            renewal.Block("index-lock");
        }
        PrefetchBatch? prefetch = null;
        // Read the completed checks only after any scan worker has joined.
        var lfs = snapshots;
        snapshots = null;
        var parents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var gitChanges = publication == null && repository == null &&
            renewal.Eligible && gitDirectory is { } directory
            ? new GitMetadataBatch(directory) : null;

        void ObserveFile(UInt128 id)
        {
            Tracked?.Observe(id);
            ignoreInputs.Observe(id);
            // An alias write can leave even ChangeTime unchanged.
            if (!metadata && layout.IsInput(new(RootIdentity.Volume, id)))
            {
                metadata = true;
                invalidation = "configuration or rule changed";
                renewal.Block("rule");
            }
            // The write can name another link to our index, even under
            // an unrelated journal parent. Publication writes a new ID.
            if (expectedIndex is { } expected && expected.Id == id &&
                expected.Volume == RootIdentity.Volume)
            {
                changedIndex = true;
                renewal.Block("index");
            }
        }

        void ObserveGitPath(string path, ChangeKind kind, string gitDir,
            string? worktreePath = null)
        {
            const StringComparison cmp = StringComparison.OrdinalIgnoreCase;
            if (layout.IsMetadataInput(gitDir, path, kind))
            {
                metadata = true;
                invalidation ??= "configuration or rule changed";
                renewal.Block("rule");
                return;
            }
            // ReFS can deliver a late timestamp change for the info
            // directory after init. Keep checking each child independently.
            if (kind == ChangeKind.Modified && path.Equals("info", cmp) &&
                infoDirectory != null &&
                FileIdentity.At(Path.Combine(gitDir, path)) == infoDirectory)
                return;
            int end = path.LastIndexOf('/');
            if (end >= 0 && IsCookieDirectory(path.AsSpan(0, end))) return;

            bool shared = common != null && gitDir == layout.CommonDir;
            bool duplicate = shared && linkedPath != null &&
                path.StartsWith(linkedPath + "/", cmp);
            string local = duplicate ? path[(linkedPath!.Length + 1)..] : path;
            var change = GitMetadata.Classify(local, kind,
                shared && !duplicate, layout.HasAttributeTree, gitlinks);
            bool own = publication != null &&
                (worktreePath == null || repository == null &&
                    worktreePath.StartsWith(".git/", StringComparison.Ordinal)) &&
                publication.Accept(path, kind, publishing, shared);
            if (change is GitChange.None or GitChange.Header && !own)
            {
                // An editor's file might be a second name for a tracked
                // file, the index or a rule. Only inspect actual writes.
                string full = Path.Combine(gitDir, path);
                if (kind == ChangeKind.Modified &&
                    FileIdentity.Inspect(full) != FileIdentity.Links.Single &&
                    !Directory.Exists(full) && (MayHaveLinkChanges || File.Exists(full)))
                {
                    metadata = true;
                    invalidation ??= "unverified metadata link";
                    renewal.Block();
                    return;
                }
                if (change == GitChange.Header && cachedOutput) objects = true;
                if (layout.CustomMetadata)
                    renewal.Block();
                else if (renewal.Eligible && worktreePath != null && parents.Count != 0)
                {
                    string parent = worktreePath[..worktreePath.LastIndexOf('/')];
                    if (parents.Contains(parent) &&
                        gitChanges?.Reconcile(parent, full, layout) is { } impact)
                    {
                        if (impact == GitChange.Header && cachedOutput) objects = true;
                        parents.Remove(parent);
                    }
                }
                return;
            }

            if (renewal.Eligible && change == GitChange.Lfs)
            {
                if (gitDir != layout.CommonDir || duplicate ||
                    worktreePath != null && (repository != null ||
                        !worktreePath.StartsWith(".git/", StringComparison.Ordinal)))
                    renewal.Block("lfs", "storage location");
                else if (lfs == null)
                    renewal.Block("lfs", "unverified storage");
                else if (lfs.ObservePath(path, kind) is { } issue)
                    renewal.Block("lfs", issue);
            }
            else if (renewal.Eligible)
            {
                if (!own && !(prefetch ??= new()).Accept(path, kind))
                    renewal.Block(change switch
                    {
                        GitChange.Lock when local.Equals("index.lock", cmp) => "index-lock",
                        GitChange.Index => "index",
                        GitChange.Refs => "refs",
                        _ => "metadata"
                    });
                else if (worktreePath != null && parents.Count != 0)
                    parents.Remove(worktreePath[..worktreePath.LastIndexOf('/')]);
            }
            if (path.EndsWith(".lock", cmp)) return;
            switch (change)
            {
                case GitChange.Index:
                    changedIndex |= !publishing;
                    break;
                case GitChange.Objects:
                    objects |= cachedOutput || layout.HasAttributeTree;
                    (objectBatch ??= new()).Observe(local, kind);
                    break;
                case GitChange.Refs:
                    refs = true;
                    break;
                case GitChange.Layout:
                    metadata = true;
                    int slash = local.IndexOf('/');
                    invalidation ??= "Git metadata: " + (slash < 0 ? local : local[..slash]);
                    break;
            }
        }

        bool ambiguous = false;
        List<JournalFence.DeletedTree>? deleted = null;
        JournalFence.FileEdits edits = default;
        var imports = ignored != null && !publishing && !changedIndex &&
            !metadata && !refs && journal != null
            ? new ImportedDirectories() : null;
        string? reason = journal?.Drain(parents, out ambiguous, out deleted,
            out edits, imports, ObserveFile,
            publication != null ? publication.Observe :
                gitChanges != null ? gitChanges.Observe : null,
            imports == null ? null : ignored, lfs, largeRead, gitChanges);
        bool quietJournal = parents.Count == 0 && journal?.LinksChanged == false;
        if (reason != null) renewal.Block("gap");
        if (ambiguous) renewal.Block("ambiguous-usn");
        bool lost = reason != null;
        List<PathChange> events = [];
        if (!worktree.Drain(events))
        {
            lost = true;
            renewal.Block("gap");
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
                if (repository != null || item.Path != ".git" ||
                    item.Kind != ChangeKind.Modified || gitDirectory == null ||
                    FileIdentity.At(layout.GitDir) != gitDirectory)
                {
                    metadata = true;
                    invalidation ??= "directory identity changed";
                    renewal.Block();
                }
                else if (publication?.Accept("", item.Kind, publishing, false) == false)
                    renewal.Block("index-lock");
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
        if (lfs != null && renewal.Eligible)
        {
            if (lfs.Active && (lost ? "lost notifications" : lfs.Check()) is { } issue)
                renewal.Block("lfs", issue);
            else
            {
                if (lfs.Active && repository == null) parents.Remove(".git/lfs/tmp");
                snapshots = lfs.NextBatch();
            }
        }
        // Reuse the global staged comparison for a possible overwrite.
        // A headers-only refresh cannot validate the referenced tree.
        if (objectBatch?.RecheckTracked == true) refs = objects = true;
        bool ignoreRules = ignoreInputs.Changed(layout.Root,
            HasJournal ? RootIdentity.Volume : null, paths);
        if (ignoreRules) renewal.Block("rule");
        // An external link can send all notifications outside the tree
        // while USN attributes the writes to the original .gitignore.
        // We already discard every view that depends on that rule.
        if (ignoreRules && !publishing && !lost && !metadata && !changedIndex &&
            !refs && !objects && deleted == null && parents.Count == 1 &&
            edits.RuleWrite is { } rule && parents.Contains(rule.Parent) &&
            ignoreInputs.Matches(layout.Root, RootIdentity.Volume, rule))
            parents.Remove(rule.Parent);
        // An ID match alone cannot explain a missing notification.
        int notified = paths.Count;
        Tracked?.AppendTo(paths);
        metadata |= refs && layout.RefDependentConfig ||
            objects && layout.HasAttributeTree;
        bool journalWrite = false;
        string[]? linkedWrite = null;
        bool relistImport = false;
        // A data write can reach the journal before the corresponding
        // Modified notification. With no intervening worktree record,
        // recheck the pending file by ID under the same name.
        var writeToCheck = edits.DataWrite;
        if (listing && quietJournal && previousWrite != null && paths.Count != 0 &&
            paths[0].Path == previousWrite.Path)
            writeToCheck = previousWrite.File;
        // A notification alone cannot exclude an alias, a replacement
        // or a change to a sibling. Require one ordinary, non-rule file.
        ListingWrite? listingWrite = null;
        if (listing && !lost && !metadata && !changedIndex && !refs &&
            !objects && !ignoreRules && !ambiguous && deleted == null &&
            !edits.WorktreeLinksChanged && !edits.Incomplete &&
            writeToCheck is { } dataOnly && paths.Count <= 512 &&
            journal!.ResolveWrite(dataOnly) is { } name &&
            IgnoredDirectories.ValidPath(name) && !layout.IsGitInput(name) &&
            paths.TrueForAll(item => item.Kind == ChangeKind.Modified && item.Path == name))
        {
            if (paths.Count == 0) paths.Add(new(name, ChangeKind.Modified));
            parents.Remove(dataOnly.Parent);
            listingWrite = new(name, dataOnly);
        }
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
                parents.Count == 1 && edits.DataWrite is { } write &&
                parents.Contains(write.Parent) &&
                journal!.ResolveWrite(write) is { } file &&
                ignored.Covers(file))
            {
                paths.Add(new(file, ChangeKind.Modified));
                journalWrite = true;
            }
            else if (trackedFiles != null && !publishing && !lost && !metadata &&
                !refs && !objects && !changedIndex && !ambiguous && deleted == null &&
                !journal!.LinksChanged && parents.Count == 1 &&
                edits.DataWrite is { } data && parents.Contains(data.Parent) &&
                MatchTrackedWrite(data, trackedFiles, paths, notified, out linkedWrite))
            {
                // Keep the path for the ordinary link and content checks.
                parents.Remove(data.Parent);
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
            renewal.Block("unmatched-usn");
        // Keep the original path even when a listing can defer the edit.
        // A content reader or writer must still reconcile its snapshot.
        if (lost) renewal.Block("gap");
        if (changedIndex) renewal.Block("index");
        if (metadata) renewal.Block();
        if (prefetch is { Confirmed: false }) renewal.Block("prefetch");
        if (renewal.Decide(Environment.TickCount64 - checkedSince) ==
            Lifetime.Expired)
        {
            metadata = true;
            invalidation ??= "snapshot expired";
        }
        // ReFS can omit a removal while the file is open. A link can
        // also be replaced after writing through it, leaving a tracked
        // name in a different directory. No sibling event rules this out.
        reason ??= lost ? "watcher overflow" : metadata
            ? invalidation ?? "Git metadata event" :
            objectBatch?.RebuildWorktree == true ? "object store changed" :
            ignoreRules ? "configuration or rule changed" :
            edits.WorktreeLinksChanged ? "worktree links changed" :
            edits.Incomplete ? "worktree write limit" :
            paths.Count > 0 ? $"{paths.Count} worktree events " +
                $"({paths[0].Kind} {paths[0].Path})" :
            changedIndex ? "index update" :
            refs ? "reference or operation update" :
            objects ? "object database update" : null;
        var changes = new Changes(metadata, lost, paths, reason,
            changedIndex, refs, objects, previous)
        {
            RebuildWorktree = objectBatch?.RebuildWorktree == true ||
                ignoreRules || edits.WorktreeLinksChanged || edits.Incomplete,
            // These paths already passed a complete file ID check.
            Written = journalWrite || linkedWrite != null || relistImport
                ? null : edits.Written,
            JournalWrite = journalWrite,
            ListingWrite = listingWrite,
            LinkedWrite = linkedWrite,
            RelistImport = relistImport,
            GapDetail = journal?.GapDetail
        };
        if (deleted != null && !lost)
        {
            var known = publishing || metadata || changedIndex ||
                refs || objects ? null : relist?.Invoke();
            if (!CanRelist(deleted, known, changes))
            {
                renewal.Block("gap");
                return changes with
                {
                    Lost = true, Reason = JournalFence.DeletedDirectory,
                    GapDetail = known == null ? "relist unavailable" : "unmatched deletion"
                };
            }
            // A late removal with the same count may name another
            // subtree. Always relist from the actual USN ancestor.
            foreach (var tree in deleted)
                paths.Add(new(known!.Boundary(tree.Scope)!,
                    ChangeKind.Modified));
            if (paths.All(item => item.Kind != ChangeKind.Modified ||
                known!.Boundary(item.Path) != null))
                changes = changes with { UntrackedRemoval = true };
        }
        return changes;
    }

    private bool MatchTrackedWrite(JournalFence.FileWrite write, WorktreeFiles files,
        List<PathChange> paths, int notified, out string[]? linkedWrite)
    {
        linkedWrite = null;
        if (notified != 0)
        {
            // The journal and the watch can name different hard links.
            if (paths.Count > 64 || paths.Exists(p => p.Kind != ChangeKind.Modified) ||
                WorktreeLinks.Resolve(layout.Root, paths[0].Path, write) is not { } names ||
                !paths.TrueForAll(p => names.Contains(p.Path))) return false;
            linkedWrite = names;
            return true;
        }

        // The preceding watch drain can consume a notification just
        // after the journal read. Accept only a single data write whose
        // current name, original file ID and tracked entry all agree.
        return paths is [{ Kind: ChangeKind.Modified } item] &&
            Tracked?.MatchesWrite(write.Child, item.Path) == true &&
            files.TryFind(item.Path, out var entry) && files.IsRegular(entry) &&
            !layout.IsGitInput(item.Path) &&
            !layout.HasInputIn(Path.Combine(layout.Root, write.Parent.Replace('/', '\\')),
                new FileIdentity(RootIdentity.Volume, write.ParentId)) &&
            journal!.ResolveWrite(write) == item.Path;
    }

    // A cache-only lookup must not run Git to renew an expired snapshot.
    internal bool HasCurrentBaseline =>
        renewal.Decide(Environment.TickCount64 - checkedSince) == Lifetime.Current;

    // Only a foreground query can perform the periodic Git check.
    // A writer probe may already have consumed events in this period.
    public bool WithinLifetime(Git git)
    {
        long now = Environment.TickCount64;
        Lifetime state = renewal.Decide(now - checkedSince);
        if (state == Lifetime.Current) return true;
        if (state == Lifetime.Expired) return false;
        if (expectedIndex == null ||
            FileIdentity.At(layout.IndexPath) != expectedIndex)
            renewal.Block("index-identity");
        else if (!layout.ConfirmQuietBaseline(git))
            renewal.Block("baseline");
        if (!renewal.Eligible) return false;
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
