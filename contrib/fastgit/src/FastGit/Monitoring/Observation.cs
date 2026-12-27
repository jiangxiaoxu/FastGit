namespace FastGit;

internal sealed record ListingWrite(string Path, JournalFence.FileWrite File);

internal sealed record GapContext(long? UsnStart = null, long? UsnEnd = null,
    int? MixedParents = null, int? ClientPid = null, JournalFence.ReadMetrics? Read = null,
    GapDetailCode? BoundaryFailure = null, JournalFence.DeleteMetrics? Deletes = null,
    long? UsnFirst = null, long? UsnCursorAgeMs = null, int? QueuedWorktreePaths = null,
    int? QueuedIndexPaths = null);

internal sealed record Changes(bool Index, bool Rules, List<PathChange> Paths,
    DrainResult Result = default)
{
    public DrainOutcome Outcome => Result.Outcome;
    public bool Lost => Outcome == DrainOutcome.Lost;
    public bool Deferred => Outcome == DrainOutcome.Deferred;
    public string? Reason => Result.Gap?.Text(Result.Error);
    public string? GapDetail => Result.Detail?.Text();
    public GapContext? GapContext { get; init; }
    internal JournalFence.DeleteMetrics? Deletes { get; init; }
    public bool Any => Lost || Index || Rules || Paths.Count != 0;
    public ListingWrite? ListingWrite { get; init; }
    public int ScopedParents { get; init; }
}

internal sealed class Observation : IDisposable
{
    private readonly RepositoryLayout layout;
    private readonly IgnoreInputs ignoreInputs;
    private readonly DirectoryWatch worktree;
    private readonly DirectoryWatch? externalIndex;
    private readonly JournalFence? journal;
    private readonly FileIdentity? sampleDirectory;
    private DirectoryWatch? commonHints;
    private bool sampleIndex, sampleCommon;
    private long verifiedAt;
    private readonly FileIdentity? gitDirectory;
    private FileIdentity? expectedIndex;
    private LfsSnapshots? snapshots;
    public const int WatchOnlyLifetimeMs = 30_000;
    public bool HasJournal => journal != null;
    internal string? VolumeFormat { get; }
    public bool CanRetainWorktree { get; }
    internal long RecoveredDeletes => journal?.RecoveredDeletes ?? 0;
    internal long RecoveredDeletesFromMemory => journal?.RecoveredDeletesFromMemory ?? 0;
    internal int CachedOutsideParents => journal?.CachedOutsideParents ?? 0;
    internal long OutsideParentHits => journal?.OutsideParentHits ?? 0;
    internal long MatchedWriteParents => journal?.MatchedWriteParents ?? 0;
    internal long TransientDirectories => journal?.TransientDirectories ?? 0;
    internal long NtfsUnlinks => journal?.NtfsUnlinks ?? 0;
    internal long NtfsUnlinksFromHistory => journal?.NtfsUnlinksFromHistory ?? 0;
    internal long JournalPagesPrefetched => journal?.JournalPagesPrefetched ?? 0;
    internal long JournalPagesReused => journal?.JournalPagesReused ?? 0;
    public FileIdentity RootIdentity => worktree.Identity;
    public int BufferBytes => worktree.BufferBytes;
    public int PeakBatchBytes => worktree.PeakBatchBytes;
    public int PeakQueueBytes => worktree.PeakQueueBytes;

    // The common-directory hint never participates in coverage.
    public WaitHandle[] Signals { get; private set; }
    public bool CanCollect => worktree.CanCollect && externalIndex?.CanCollect != false;
    public int QueuedPaths => worktree.CollectedPaths.Length;

    public Observation(RepositoryLayout layout, bool useJournal, IgnoreInputs ignoreInputs,
        InitialUnlinks? initial)
    {
        this.layout = layout;
        this.ignoreInputs = ignoreInputs;
        worktree = new DirectoryWatch(layout.Root, true, worktree: true);
        try
        {
            if (layout.RelativeIndex == null)
                externalIndex = new DirectoryWatch(Path.GetDirectoryName(layout.IndexPath)!, false);
            Signals = externalIndex == null ? [worktree.Signal] :
                [worktree.Signal, externalIndex.Signal];
            if (useJournal)
            {
                journal = JournalFence.TryOpen(layout.Root, layout,
                    initial?.Volume == RootIdentity.Volume ? initial : null);
                verifiedAt = Environment.TickCount64;
            }
            // ReFS can hide a removal while another reader holds the file.
            VolumeFormat = JournalFence.GetVolumeFormat(layout.Root);
            CanRetainWorktree = HasJournal || VolumeFormat is not ("ReFS" or null);
            expectedIndex = FileIdentity.At(layout.IndexPath);
            if (layout.GitDir.Equals(Path.Combine(layout.Root, ".git"),
                StringComparison.OrdinalIgnoreCase))
                gitDirectory = FileIdentity.At(layout.GitDir);
            if (journal != null && VolumeFormat == "ReFS" &&
                expectedIndex?.Volume == RootIdentity.Volume &&
                Path.GetFileName(layout.IndexPath) == "index" &&
                layout.RelativeIndex is null or ".git/index" &&
                (externalIndex?.Identity ?? gitDirectory) is { } parent &&
                parent.Volume == RootIdentity.Volume && FileIdentity.At(layout.GitDir) == parent)
            {
                sampleDirectory = parent;
                WatchCommonIndex(parent);
            }
            if (journal != null && VolumeFormat == "NTFS")
            {
                string store = Path.Combine(layout.CommonDir, "lfs");
                string path = Path.Combine(store, "tmp");
                if (FileIdentity.At(path) is { } tmp && tmp.Volume == RootIdentity.Volume &&
                    FileIdentity.At(store) is { } storage && storage.Volume == tmp.Volume)
                {
                    snapshots = new(path, tmp, storage);
                    journal.CheckInitialLfsUnlink(snapshots);
                }
            }
        }
        catch { Dispose(); throw; }
    }

    // A linked tree can miss the entire lifetime of an intermediate
    // common index between two requests. Only wake to sample its name.
    private void WatchCommonIndex(FileIdentity owner)
    {
        if (layout.CommonDir == layout.GitDir) return;
        try
        {
            if (FileIdentity.At(layout.CommonDir) is not { } common ||
                common.Volume != owner.Volume || common == owner) return;
            var hints = new DirectoryWatch(layout.CommonDir, false,
                NotifyFilters.FileName | NotifyFilters.LastWrite);
            if (hints.Identity != common) { hints.Dispose(); return; }
            commonHints = hints;
            Signals = [.. Signals, hints.Signal];
        }
        catch (Exception e) when (HintUnavailable(e)) { }
    }

    private static bool HintUnavailable(Exception e) => e is System.ComponentModel.Win32Exception or
        IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    private static bool IndexHint(PathChange item, bool inTree) =>
        item.Path == (inTree ? ".git/index" : "index")
            ? item.Kind is ChangeKind.Modified or ChangeKind.RenamedTo or ChangeKind.Added
            : item.Path == (inTree ? ".git/index.lock" : "index.lock") &&
                item.Kind is ChangeKind.Added or ChangeKind.RenamedFrom or ChangeKind.Removed;

    private void CollectCommonHint(DirectoryWatch hints)
    {
        try
        {
            if (!hints.Signal.WaitOne(0)) return;
            List<PathChange> events = [];
            if (hints.Drain(events))
            {
                if (!events.Exists(static item => IndexHint(item, false))) return;
                if (FileIdentity.At(layout.CommonDir) == hints.Identity)
                {
                    sampleCommon = true;
                    return;
                }
            }
        }
        catch (Exception e) when (HintUnavailable(e)) { }
        // The service rebuilds WaitAny's array when the reference changes.
        Signals = Signals[..^1];
        commonHints = null;
        sampleCommon = false;
        hints.Dispose();
    }

    public void SetIndex(FileIdentity id)
    {
        expectedIndex = id;
        if (VolumeFormat == "ReFS" && id.Volume == RootIdentity.Volume)
            journal?.RecordIndex(id);
    }

    // A replacement can make the helper's remaining scan obsolete long
    // before its next progress frame. Inspect only newly queued names.
    // Never consume the notification here. Publication still needs the
    // complete drain, including the journal and both index identities.
    public int Collect(FileIdentity? scanning, out bool replaced)
    {
        replaced = false;
        if (!CanCollect) return 0;
        var indexWatch = externalIndex ?? worktree;
        int start = indexWatch.CollectedPaths.Length;
        int duplicates = worktree.CollectWorktree();
        externalIndex?.Collect();
        var queued = indexWatch.CollectedPaths;
        if (commonHints != null) CollectCommonHint(commonHints);
        if (sampleDirectory != null && !sampleIndex && queued.Length > start)
            foreach (var change in queued[start..])
                if (IndexHint(change, externalIndex == null))
                {
                    sampleIndex = true;
                    break;
                }
        if (scanning is { } previous && queued.Length > start)
        {
            string name = layout.RelativeIndex ?? Path.GetFileName(layout.IndexPath);
            foreach (var change in queued[start..])
                if (change.Path.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    replaced = FileIdentity.At(layout.IndexPath) is { } current && current != previous;
                    break;
                }
        }
        return duplicates;
    }

    internal bool WarmJournal()
    {
        if (!CanCollect || journal == null) return false;
        if (sampleIndex || sampleCommon)
        {
            var budget = new JournalFence.ReadBudget(TimeProvider.System);
            if (sampleIndex && sampleDirectory is { } own)
                journal.SampleIndex(own, false, budget);
            if (sampleCommon && commonHints != null)
                journal.SampleIndex(commonHints.Identity, true, budget);
            sampleIndex = sampleCommon = false;
        }
        return !worktree.CollectedPaths.IsEmpty && journal.WarmJournal();
    }

    public bool StillWatchingOriginalPaths() =>
        FileIdentity.At(layout.Root) == worktree.Identity &&
        (externalIndex == null ||
            FileIdentity.At(Path.GetDirectoryName(layout.IndexPath)!) == externalIndex.Identity);

    public Changes Drain(Action<UInt128> observeFile, bool largeRead, TrackedCache? tracked = null,
        TimeProvider? clock = null)
    {
        const StringComparison cmp = StringComparison.OrdinalIgnoreCase;
        if (!largeRead && journal?.Deferred == true) return DeclineProbe();
        // Count only notifications already collected by the service, before
        // either queue is consumed. A warm read or a deferred probe does not
        // certify the cursor, even if the volume itself has not advanced.
        long age = Environment.TickCount64 - verifiedAt;
        int queued = worktree.CollectedPaths.Length;
        int? external = externalIndex == null ? null : externalIndex.CollectedPaths.Length;
        var current = FileIdentity.At(layout.IndexPath);
        bool index = current == null || current != expectedIndex;
        bool rules = false;

        void ObserveFile(UInt128 id)
        {
            // An external hard link may be the only name that receives
            // a notification. Cover edits on both sides of a replacement.
            var file = new FileIdentity(RootIdentity.Volume, id);
            if (file == expectedIndex || file == current) index = true;
            ignoreInputs.Observe(id);
            observeFile(id);
        }

        var parents = new HashSet<string>(StringComparer.Ordinal);
        bool ambiguous = false;
        List<JournalFence.DeletedTree>? deleted = null;
        JournalFence.FileEdits edits = default;
        var imports = journal == null ? null : new ImportedDirectories();
        // Snapshot the already queued notifications before USN revokes
        // the old IDs. Drain the watch again after reading the journal.
        var writes = journal != null && tracked is { Count: > 0 }
            ? JournalFence.TrackedWrites.Capture(tracked, worktree.CollectedPaths) : null;
        // Do not withdraw a verified ID or append to an outstanding
        // ticket twice when a short probe leaves the batch for a reader.
        List<UInt128>? staged = null;
        void StageFile(UInt128 id) => (staged ??= []).Add(id);
        long? usnStart = journal?.NextUsn;
        GapContext? Context() => journal == null ? null :
            new(usnStart, journal.BatchEnd, journal.MixedParents, Read: journal.LastRead,
                BoundaryFailure: imports?.BoundaryFailure, Deletes: journal.LastDeletes,
                UsnFirst: journal.BatchFirst, UsnCursorAgeMs: age,
                QueuedWorktreePaths: queued, QueuedIndexPaths: external);
        var result = journal?.Drain(parents, out ambiguous, out deleted,
            out edits, imports, largeRead ? ObserveFile : StageFile, snapshots, largeRead, writes,
            clock, largeRead ? WorktreeChanges(worktree.CollectedPaths) : 0,
            tracked?.Count ?? 0, largeRead ? null : worktree) ?? DrainResult.Complete;
        if (result.Outcome == DrainOutcome.Deferred)
        {
            snapshots = snapshots?.ForProbe();
            // This attempt actually observed the volume. A watch loss
            // can override deferral, unlike a later skipped probe above.
            var decline = DeclineProbe();
            return decline.Lost ? decline with { GapContext = Context() } : decline;
        }
        if (snapshots != null) snapshots = snapshots.NextBatch();
        if (!StillWatchingOriginalPaths() && result.Outcome == DrainOutcome.Complete)
            result = DrainResult.Lost(GapReason.DirectoryIdentityChanged);
        if (result.Outcome == DrainOutcome.Lost)
            return new(index, false, [], result) { GapContext = Context() };
        if (staged != null)
            foreach (var id in staged) ObserveFile(id);

        // Git owns refs, objects and configuration. Only the actual index
        // and directory rules need invalidation under the metadata tree.
        parents.RemoveWhere(IsMetadata);
        GapReason? gap = null;
        GapDetailCode? detail = null;
        List<PathChange> events = [];
        if (!worktree.Drain(events, largeRead)) gap = worktree.LastLoss ?? GapReason.WatcherOverflow;
        List<PathChange> paths = [];
        foreach (var item in events)
        {
            string path = item.Path;
            if (path.Equals(layout.RelativeIndex, cmp)) index = true;
            if (path.Equals(".git", cmp))
            {
                if (item.Kind != ChangeKind.Modified || path != ".git" ||
                    gitDirectory == null || FileIdentity.At(layout.GitDir) != gitDirectory)
                    gap ??= GapReason.DirectoryIdentityChanged;
            }
            else if (path.StartsWith(".git/", cmp))
            {
                if (path.Equals(".git/info/exclude", cmp) ||
                    item.Kind != ChangeKind.Modified && path.Equals(".git/info", cmp))
                    rules = true;
            }
            else
            {
                // Match the actual notification against USN, but invalidate
                // both live and in-flight data by a shared directory name.
                var change = VolumeFormat == "ReFS" ? item : ScopeShortName(item);
                paths.Add(change);
                if (change.Path.Length == 0) rules = true;
                int slash = path.LastIndexOf('/');
                parents.Remove(slash < 0 ? "" : path[..slash]);
            }
        }
        if (externalIndex != null)
        {
            events.Clear();
            if (!externalIndex.Drain(events)) gap ??= externalIndex.LastLoss ?? GapReason.WatcherOverflow;
            string name = Path.GetFileName(layout.IndexPath);
            if (events.Exists(item => item.Path.Equals(name, cmp))) index = true;
        }

        if (gap == null && edits.UnmatchedTree is { } pending)
        {
            gap = GapReason.DeletedDirectory;
            detail = pending;
        }
        // A notification for a sibling can consume the last unmatched
        // parent without accounting for either end of a directory move.
        // Require the import or boundary proof even for an empty set.
        bool moving = edits.DirectoryMove && VolumeFormat == "ReFS";
        // A watch event can precede its USN record by one drain. Keep
        // the single data-write shortcut below for an unchanged listing.
        if (gap == null && parents.Count != 0 && VolumeFormat == "ReFS" &&
            deleted == null && !edits.UnsafeDirectory &&
            (edits.DataWrite == null || paths.Count != 0 || index || rules) &&
            imports?.RecoverWrites(journal!, layout.Root, parents, paths) is { } plan)
        {
            plan.Apply(paths, ObserveFile);
            parents.Clear();
            // Include recovered parents before checking the rule inputs.
            // An exterior alias can still hide a name outside that scope.
            rules |= journal!.LinksChanged;
        }

        // A missing parent can still be recovered below. In that case
        // assess touched rules only after adding the enclosing scopes.
        bool deferRules = gap != null || moving || parents.Count != 0 &&
            edits.RuleWrite == null && edits.DataWrite == null;
        if (!deferRules)
            rules |= ignoreInputs.Changed(layout.Root, HasJournal ? RootIdentity.Volume : null, paths);
        if (rules && parents.Count == 1 && edits.RuleWrite is { } rule &&
            parents.Contains(rule.Parent) && ignoreInputs.Matches(layout.Root, RootIdentity.Volume, rule))
            parents.Remove(rule.Parent);

        // A late close can follow an earlier watch notification. Require
        // the same ordinary path, physical parent and single file link.
        ListingWrite? listingWrite = null;
        if (gap == null && !index && !rules && !ambiguous && deleted == null &&
            edits.LinkParents == null && edits.DataWrite is { } write &&
            journal!.ResolveWrite(write) is { } file && RepositoryLayout.OrdinaryPath(file) &&
            paths.TrueForAll(item => item.Kind == ChangeKind.Modified && item.Path == file))
        {
            if (paths.Count == 0) paths.Add(new(file, ChangeKind.Modified));
            parents.Remove(write.Parent);
            listingWrite = new(file, write);
        }
        // USN and the watch may refer to different aliases. A timestamp
        // restored after a write also qualifies, but no structural event.
        // Only accept a complete match for the physical child and parent.
        if (gap == null && !index && !rules && !ambiguous && deleted == null &&
            journal is { LinksChanged: false } && edits.RuleWrite is { } linked &&
            parents.Count == 1 && parents.Contains(linked.Parent) &&
            journal.ResolveLinks(linked, paths) is { } aliases)
        {
            parents.Remove(linked.Parent);
            paths.Clear();
            foreach (string name in aliases) paths.Add(new(name, ChangeKind.Modified));
        }
        // Late closes in unrelated directories may share a batch with a
        // deletion. They cannot supply a missing name to either proof.
        // Exterior links need the original watch and the common boundary
        // check. Do not resolve the closes or compact the names first.
        var late = gap == null && parents.Count != 0 && deleted != null &&
            VolumeFormat == "ReFS" && !edits.UnsafeDirectory &&
            (journal is { LinksChanged: false } || edits.LinkParents != null)
            ? imports?.RecoverIndependentCloses(journal!, layout.Root, parents) : null;
        if (gap == null && (parents.Count != 0 || moving) && late == null)
        {
            if (imports?.CanRelist(journal!, layout.Root, paths, parents) != true)
            {
                gap = GapReason.UnmatchedNotifications;
                detail = imports?.LateWriteFailure;
            }
            // An exterior link change can hide a former local name.
            // Its ID was withdrawn before filtering parents. Keep the
            // other tracked entries, but retire all walks and rules.
            else if (journal!.LinksChanged) rules = true;
        }

        if (gap == null && deferRules)
            rules |= ignoreInputs.Changed(layout.Root, HasJournal ? RootIdentity.Volume : null, paths);
        bool verifiedLinks = false;
        if (gap == null && deleted != null)
        {
            bool Verify(Dictionary<string, List<PathChange>> groups)
            {
                if (!imports!.IndependentReplacements(groups, edits.LinkParents)) return false;
                verifiedLinks = edits.LinkParents != null;
                return true;
            }
            if (!ScopeDeletions(deleted, paths, ref rules, edits,
                    VolumeFormat == "ReFS" && imports != null ? (Verify, ignoreInputs) : null) ||
                late != null && journal!.LinksChanged && !verifiedLinks)
            {
                gap = GapReason.DeletedDirectory;
                detail = GapDetailCode.UnmatchedDeletion;
            }
            else late?.Apply(paths, ObserveFile);
        }
        if (gap == null && edits.LinkParents != null)
        {
            if (verifiedLinks)
            {
                foreach (var parent in edits.LinkParents) paths.Add(new(parent, ChangeKind.Removed));
                rules = true;
            }
            else rules |= RelistParents(paths, edits.LinkParents);
        }
        // A scoped close cannot stand in for a missing watch event.
        // Revoke descendants in both the live bitmap and pending fills.
        if (gap == null && edits.ScopedDeletes is { } scopes)
        {
            foreach (var parent in scopes) paths.Add(new(parent, ChangeKind.Removed));
            rules = true;
        }
        // Only a mismatch between two complete sources can be scoped.
        // Do not let a watch failure or a lost journal interval enter
        // this path. Retain every watch name.
        if (gap is GapReason.UnmatchedNotifications or GapReason.DeletedDirectory &&
            VolumeFormat == "ReFS" &&
            (edits.LinkParents == null && (!edits.UnsafeDirectory || journal is { LinksChanged: false }) ||
                imports?.HasScopedUnlinks == true) &&
            (edits.ScopedDeletes == null || edits.UnsafeDirectory) &&
            (edits.UnmatchedTree != null || deleted != null || journal is { LinksChanged: false }) &&
            imports?.RecoverBoundaries(journal!, layout.Root, RootIdentity, parents, paths,
                deleted != null || edits.UnmatchedTree != null) is { } boundary)
        {
            boundary.Apply(paths, ObserveFile);
            // Never lend a history-derived name to the watch proof.
            // Include these additional revocations only after it passed.
            int additional = 0;
            if (edits.ScopedDeletes is { } verified)
            {
                var covered = new HashSet<string>(boundary.Scopes.Select(p => p.Path), StringComparer.Ordinal);
                foreach (var parent in verified)
                    if (covered.Add(parent))
                    {
                        paths.Add(new(parent, ChangeKind.Removed));
                        additional++;
                    }
                rules = true;
            }
            // An exterior link may have lost an earlier local name. A
            // top-level removal can affect every rule and directory view.
            rules |= boundary.RootChanged || journal!.LinksChanged;
            // A different sibling can be the only notification for a
            // change to a rule or nested repository. Keep the same relist
            // obligation as the precise deletion path.
            if (edits.StructuralParents != null)
                rules |= RelistParents(paths, edits.StructuralParents);
            rules |= ignoreInputs.Changed(layout.Root, RootIdentity.Volume, paths);
            verifiedAt = Environment.TickCount64;
            // A late close can stand for an earlier name. Force another
            // index read and revisit every descendant, including rules.
            return new(true, rules, paths)
            {
                ScopedParents = boundary.Scopes.Count + (boundary.RootChanged ? 1 : 0) + additional,
                Deletes = journal!.CompletedDeletes
            };
        }
        if (gap == null) verifiedAt = Environment.TickCount64;
        return new(index, rules, paths, gap is { } reason
            ? DrainResult.Lost(reason, detail) : DrainResult.Complete)
        {
            ListingWrite = listingWrite, GapContext = gap == null ? null : Context(),
            Deletes = gap == null ? journal?.CompletedDeletes : null
        };

        Changes DeclineProbe()
        {
            // Leave both notification queues armed and unconsumed. A
            // known overflow or a moved watch is already a real gap.
            var loss = worktree.LastLoss ?? externalIndex?.LastLoss;
            if (!StillWatchingOriginalPaths()) loss ??= GapReason.DirectoryIdentityChanged;
            return new(false, false, [], loss is { } cause
                ? DrainResult.Lost(cause) : DrainResult.Deferred);
        }
    }

    internal static PathChange ScopeShortName(PathChange change)
    {
        int parent = RepositoryLayout.ShortNameParent(change.Path);
        return parent < 0 ? change : new(change.Path[..parent], ChangeKind.Removed);
    }

    // ReFS can report a sibling edit but omit the removal of an open
    // file. Even a rule or nested .git marker can lose its last name.
    internal static bool RelistParents(List<PathChange> paths, IReadOnlyCollection<string> parents)
    {
        if (parents.Contains("")) return true;
        foreach (var parent in parents)
            paths.Add(new(parent, ChangeKind.Modified));
        return false;
    }

    internal static bool IsMetadata(string path) =>
        path.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(".git/", StringComparison.OrdinalIgnoreCase);

    // Only a probe that might otherwise defer for an expensive history
    // read needs this lookahead. Keep all events queued: the normal drain
    // still has to check each event, the index and any watcher loss.
    internal static bool MissingParents(List<string> parents, DirectoryWatch? notifications)
    {
        if (notifications == null) return true;
        notifications.CollectWorktree();
        return MissingParents(parents, notifications.CollectedPaths);
    }

    internal static bool MissingParents(List<string> parents, ReadOnlySpan<PathChange> queued)
    {
        var missing = new HashSet<string>(parents, StringComparer.Ordinal);
        missing.RemoveWhere(IsMetadata);
        var names = missing.GetAlternateLookup<ReadOnlySpan<char>>();
        foreach (var change in queued)
        {
            if (missing.Count == 0) break;
            if (!IsMetadata(change.Path))
                names.Remove(change.Path.AsSpan(0, Math.Max(0, change.Path.LastIndexOf('/'))));
        }
        return missing.Count > 0;
    }

    // A linked worktree's external index watch is a separate queue.
    internal static int WorktreeChanges(ReadOnlySpan<PathChange> queued)
    {
        int count = 0;
        foreach (var item in queued)
            if (!IsMetadata(item.Path)) count++;
        return count;
    }

    // USN supplies counts at the first surviving parent but no names.
    // Require the entire deleted forest. A previously resolved ID can
    // distinguish the actual directory from a late, same-sized removal.
    internal static bool ScopeDeletions(IReadOnlyList<JournalFence.DeletedTree> trees,
        List<PathChange> paths, ref bool rules, JournalFence.FileEdits edits = default,
        (Func<Dictionary<string, List<PathChange>>, bool> Verify, IgnoreInputs Inputs)? replacements = null)
    {
        if (trees.Count == 0 || edits.UnsafeDirectory) return false;

        static ReadOnlySpan<char> Parent(ReadOnlySpan<char> path) =>
            path[..Math.Max(0, path.LastIndexOf('/'))];

        var surviving = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var seen = new (int Count, int Roots, int Created, int DirectCreated)[trees.Count];
        var identified = new bool[trees.Count];
        for (int i = 0; i < trees.Count; i++)
        {
            var tree = trees[i];
            if (tree.TransientProbe)
                return TransientRootProbe.Match(trees, paths, edits);
            if (tree.LeafLinkChanged)
            {
                if (trees.Count != 1 || tree.Parent.Length != 0 || tree.Roots != 1 ||
                    tree.Count != 1 || tree.Created != 0 || tree.DirectCreated != 0 ||
                    tree.Rewritten || edits.StructuralParents != null || edits.LinkParents != null ||
                    !MatchesRootLinkChange(tree.KnownPath, paths)) return false;
                // The name may have an alias elsewhere. USN revoked the
                // file ID even if the watch describes a different tree.
                // Keep all paths and discard all directory views and fills.
                rules = true;
                return true;
            }
            if (tree.Roots < 1 || tree.Count <= tree.Roots ||
                tree.Parent.Length != 0 && !RepositoryLayout.OrdinaryPath(tree.Parent) ||
                !surviving.TryAdd(tree.Parent, i)) return false;
            if (tree.Rewritten && (trees.Count != 1 || tree.Count != 2 ||
                tree.Created != 0 || !MatchesRewrite(tree.Parent, paths))) return false;
        }

        // ReFS can report Modified for an existing sibling directory
        // when one of its children disappears. Corroborate the exact
        // physical parent with a structural notification one level down.
        var structural = new Dictionary<string, bool>(StringComparer.Ordinal);
        if (edits.StructuralParents != null)
            foreach (var parent in edits.StructuralParents) structural[parent] = false;
        var directories = structural.GetAlternateLookup<ReadOnlySpan<char>>();
        // Split independent file publications once. Each physical parent
        // needs its own ordered events and all groups share one suffix.
        bool Independent(ref bool changedRules)
        {
            if (replacements is not { } proof ||
                !JournalFence.ReadBudget.CanGrow((long)paths.Count * 160)) return false;
            const StringComparison fold = StringComparison.OrdinalIgnoreCase;
            var groups = new Dictionary<string, List<PathChange>>(StringComparer.OrdinalIgnoreCase);
            var created = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in paths)
            {
                if (!RepositoryLayout.OrdinaryPath(item.Path)) return false;
                if (item.Kind == ChangeKind.Modified) continue;
                bool split = item.Kind == ChangeKind.RenamedFrom ||
                    item.Kind == ChangeKind.Added && !created.Add(item.Path);
                if (directories.TryGetValue(Parent(item.Path), out string? parent, out _))
                {
                    structural[parent] = true;
                    if (split) groups.TryAdd(parent, []);
                }
                else if (split) return false;
            }
            var ancestors = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string parent in groups.Keys)
            {
                if (!RepositoryLayout.OrdinaryPath(parent)) return false;
                string prefix = parent + "/";
                foreach (var tree in trees)
                {
                    // A surviving parent can contain the deleted tree and
                    // a live sibling. Never separate the deleted branch.
                    if (tree.Rewritten || tree.Parent.Length == 0 || tree.Parent.Equals(parent, fold) ||
                        tree.Parent.StartsWith(prefix, fold) ||
                        parent.StartsWith(tree.Parent + "/", fold) &&
                            !parent.StartsWith(tree.Parent, StringComparison.Ordinal) ||
                        tree.KnownPath is { } old &&
                            (parent.Equals(old, fold) || parent.StartsWith(old + "/", fold)))
                        return false;
                }
                for (var name = parent.AsSpan(); !name.IsEmpty; name = Parent(name))
                {
                    string value = name.ToString();
                    if (ancestors.TryGetValue(value, out string? prior) && prior != value ||
                        value != parent && groups.ContainsKey(value)) return false;
                    ancestors.Add(value);
                }
            }
            List<PathChange> remaining = [];
            var branches = groups.GetAlternateLookup<ReadOnlySpan<char>>();
            foreach (var item in paths)
            {
                if (ancestors.TryGetValue(item.Path, out string? ancestor))
                {
                    if (item.Path != ancestor || item.Kind != ChangeKind.Modified) return false;
                    // The wider removal below subsumes this notification.
                    if (groups.ContainsKey(ancestor)) continue;
                }
                var direct = Parent(item.Path);
                if (branches.TryGetValue(direct, out string? branch, out var own))
                {
                    if (!direct.SequenceEqual(branch)) return false;
                    // A separately changed directory can sit beside the
                    // rotating files. Never let it stand in for a file.
                    if (!structural.GetValueOrDefault(item.Path))
                    {
                        own.Add(item);
                        continue;
                    }
                    if (item.Kind != ChangeKind.Modified) return false;
                }
                for (var name = direct; !name.IsEmpty; name = Parent(name))
                    if (branches.TryGetValue(Parent(name), out branch, out _) &&
                        (!Parent(name).SequenceEqual(branch) ||
                         !directories.TryGetValue(name, out bool changed) || !changed))
                        return false;
                remaining.Add(item);
            }
            if (!proof.Verify(groups) ||
                !ScopeDeletions(trees, remaining, ref changedRules, edits)) return false;
            paths.Clear();
            paths.AddRange(remaining);
            List<PathChange> scopes = [];
            foreach (var (parent, own) in groups)
            {
                paths.AddRange(own);
                scopes.Add(new(parent, ChangeKind.Removed));
            }
            paths.AddRange(scopes);
            if (!changedRules) proof.Inputs.ForgetLocal(scopes);
            return true;
        }
        var removed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var added = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int n = 0; n < paths.Count; n++)
        {
            var item = paths[n];
            if (!RepositoryLayout.OrdinaryPath(item.Path)) return false;
            switch (item.Kind)
            {
                case ChangeKind.Modified: break;
                case ChangeKind.Added:
                    if (!added.TryAdd(item.Path, n)) return Independent(ref rules);
                    break;
                case ChangeKind.Removed:
                    if (!removed.Add(item.Path)) return false;
                    break;
                case ChangeKind.RenamedFrom: return Independent(ref rules);
                default: return false;
            }
            if (item.Kind != ChangeKind.Modified &&
                directories.TryGetValue(Parent(item.Path), out string? directory, out _))
                structural[directory] = true;
        }
        if (trees[0].Rewritten && (added.Count != 0 || removed.Count != 2)) return false;

        var names = removed.GetAlternateLookup<ReadOnlySpan<char>>();
        var creations = added.GetAlternateLookup<ReadOnlySpan<char>>();
        var roots = surviving.GetAlternateLookup<ReadOnlySpan<char>>();
        // Case folding can disprove a match but cannot establish one.
        // No surviving parent or ancestor may itself have been replaced.
        bool CompatibleAncestors(ReadOnlySpan<char> path, bool survivor)
        {
            for (; !path.IsEmpty; path = Parent(path))
                if (names.Contains(path) ||
                    creations.TryGetValue(path, out int start) &&
                        (survivor || !path.SequenceEqual(paths[start].Path)) ||
                    roots.TryGetValue(path, out int i) && !path.SequenceEqual(trees[i].Parent))
                    return false;
            return true;
        }
        foreach (var tree in trees)
            if (!CompatibleAncestors(tree.Parent, true)) return false;

        for (int n = 0; n < paths.Count; n++)
        {
            var item = paths[n];
            bool gone = removed.TryGetValue(item.Path, out var old);
            bool created = added.TryGetValue(item.Path, out int start);
            if (gone && old != item.Path || created && paths[start].Path != item.Path) return false;
            if (surviving.TryGetValue(item.Path, out int self))
            {
                if (item.Path != trees[self].Parent) return false;
                continue;
            }
            var parent = Parent(item.Path);
            bool direct = true;
            while (names.TryGetValue(parent, out var ancestor))
            {
                if (!parent.SequenceEqual(ancestor)) return false;
                direct = false;
                parent = Parent(parent);
            }
            if (!roots.TryGetValue(parent, out int i))
            {
                // Independent edits, including file replacements, retain
                // their original events. Never skip a missing tree level.
                if (!direct || !CompatibleAncestors(parent, false)) return false;
                continue;
            }
            if (!parent.SequenceEqual(trees[i].Parent) || created && n < start) return false;
            if (!gone && (!direct || !created && !structural.GetValueOrDefault(item.Path)))
                return false;
            if (item.Kind == ChangeKind.Added)
            {
                seen[i].Created++;
                if (direct) seen[i].DirectCreated++;
            }
            if (item.Kind != ChangeKind.Removed) continue;
            seen[i].Count++;
            if (direct)
            {
                seen[i].Roots++;
                identified[i] = trees[i].KnownPath == item.Path;
            }
        }
        for (int i = 0; i < trees.Count; i++)
        {
            var tree = trees[i];
            if (seen[i] != (tree.Count, tree.Roots, tree.Created, tree.DirectCreated) ||
                tree.Rewritten && tree.KnownPath != null && !identified[i]) return false;
        }

        // Each deleted regular file has already invalidated its ID and
        // pending publications. Also retain the direct removal names for
        // tracked descendants and case aliases. A surviving parent needs
        // a directory relist, not a new stat of every tracked sibling.
        // Keep the wider fallback on rewrites and conflicting identities.
        static bool KeepRoots(JournalFence.DeletedTree tree) =>
            tree.KnownPath == null && !tree.Rewritten;
        paths.RemoveAll(item =>
        {
            if (surviving.ContainsKey(item.Path)) return true;
            if (!removed.Contains(item.Path)) return false;
            var parent = Parent(item.Path);
            if (names.Contains(parent)) return true;
            if (!roots.TryGetValue(parent, out int i)) return false;
            return item.Kind != ChangeKind.Removed || !parent.IsEmpty && !KeepRoots(trees[i]);
        });
        for (int i = 0; i < trees.Count; i++)
        {
            var tree = trees[i];
            // At the root the watch still revokes the removed directory.
            // Without an exact earlier ID-to-name match, retire all walks.
            if (!rules && identified[i] && tree.Roots == 1 && tree.Created == 0 &&
                (!tree.Rewritten || tree.Parent.Length == 0))
            {
                if (tree.Parent.Length != 0)
                    paths.Add(new(tree.KnownPath!, ChangeKind.Removed));
                continue;
            }
            if (tree.Parent.Length == 0) rules = true;
            else paths.Add(new(tree.Parent, KeepRoots(tree) ? ChangeKind.Modified : ChangeKind.Removed));
        }
        // An independent creation or removal may be the only reported
        // sibling of a rule change. Relist that parent as well, without
        // allowing its notifications to count toward a deleted tree.
        if (structural.Count != 0)
        {
            foreach (var item in paths) structural.Remove(item.Path);
            rules |= RelistParents(paths, structural.Keys);
        }
        return true;
    }

    private static bool MatchesRootLinkChange(string? known, List<PathChange> paths)
    {
        if (paths is not [{ Kind: ChangeKind.Modified } leaf,
            { Kind: ChangeKind.Removed } parent, ..] || parent.Path.Contains('/') ||
            known != null && parent.Path != known ||
            !DirectoryAncestry.Direct(parent.Path, leaf.Path)) return false;
        for (int i = 2; i < paths.Count; i++)
        {
            var (path, kind) = paths[i];
            int slash = path.IndexOf('/');
            if (kind != ChangeKind.Modified || slash <= 0 ||
                path.AsSpan(0, slash).Equals(parent.Path, StringComparison.OrdinalIgnoreCase) ||
                !RepositoryLayout.OrdinaryPath(path)) return false;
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
        if (folder.LastIndexOf('/') != (parent.Length == 0 ? -1 : parent.Length) ||
            !folder.StartsWith(parent, StringComparison.Ordinal) ||
            file.LastIndexOf('/') != folder.Length ||
            !file.StartsWith(folder, StringComparison.Ordinal) ||
            !RepositoryLayout.OrdinaryPath(file)) return false;
        return paths.FindIndex(0, first,
            p => p.Kind == ChangeKind.Modified && p.Path == file) >= 0;
    }

    public void Dispose()
    {
        commonHints?.Dispose();
        journal?.Dispose();
        externalIndex?.Dispose();
        worktree.Dispose();
    }
}
