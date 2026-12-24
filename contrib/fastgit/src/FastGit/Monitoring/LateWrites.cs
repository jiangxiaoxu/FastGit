using static FastGit.JournalFence;

namespace FastGit;

internal sealed partial class ImportedDirectories
{
    internal GapDetailCode? LateWriteFailure { get; private set; }
    private int lateTerminalRecords = -1, lateTerminalCount;
    private bool ValidLateCapture => !invalidJournal && (terminals == 0 ||
        !rejected && lateTerminalRecords == records.Count && lateTerminalCount == terminals);

    // A separately verified final close from an earlier unlink has no
    // name in the active batch. It can neither explain a missing watch
    // event nor relax the independent move or import proofs.
    internal void VerifyLateTerminals(DeferredDeletes deletes, long from)
    {
        if (!rejected && !invalidJournal && terminals == deletes.Count && deletes.OnlyTerminals(from))
        {
            lateTerminalRecords = records.Count;
            lateTerminalCount = terminals;
        }
    }

    // A close can arrive after the notification for the original open or
    // rename. Count the potential lookups without trusting it as proof.
    private static bool MayNeedName(uint reason, FileAttributes attributes) =>
        (reason & ~NewName) == Close && (attributes & (FileAttributes.Directory | Special)) == 0;

    internal bool NeedsFullCloseRead(ReadBudget budget)
    {
        if (lateCloses < 2 || !ValidLateCapture || budget.CanProbeImport(lateCloses))
            return false;
        HashSet<UInt128>? files = null;
        foreach (var entry in records)
        {
            if (!MayNeedName(entry.Reason, entry.Attributes) ||
                !locations.TryGetValue((entry.Parent, true), out var parent) || parent == null ||
                parent.Length != 0 && !RepositoryLayout.OrdinaryPath(parent)) continue;
            if ((files ??= []).Add(entry.Child) && files.Count > 1 &&
                !budget.CanProbeImport(files.Count)) return true;
        }
        return false;
    }

    internal LateWritePlan? RecoverWrites(JournalFence journal, string root,
        HashSet<string> unmatched, List<PathChange> paths)
    {
        // A retried read can resolve all parents without retaining a
        // complete capture. No link or write history was checked yet.
        if (source != journal || batch != journal.Batch)
        {
            LateWriteFailure = GapDetailCode.LateWriteCapture;
            return null;
        }
        if (!journal.Watches(root))
        {
            LateWriteFailure = GapDetailCode.LateWriteConfirmation;
            return null;
        }
        var budget = readBudget;
        budget.Extend(busy: true);
        bool checkLinks = !journal.CanCheckImport(this);
        DeferredDeletes? history = null;
        var plan = CheckWrites(unmatched, journal.ResolveChild, budget,
            new(journal.ConfirmedGone, journal.ConfirmLateParent, journal.CheckExterior,
                checkLinks ? ConfirmLinks : ConfirmLateBatch,
                checkLinks ? new(paths, journal.ResolveLocalLinks, journal.CheckExteriorFile,
                    (targets, limit) => (history = journal.LinkHistory(start, targets, limit)) != null) : null),
            checkLinks);
        if (plan != null && history != null) journal.RememberLinks(history, start);
        return plan;

        bool ConfirmLinks(IReadOnlySet<UInt128> members, ReadBudget limit) =>
            history == null ? ConfirmPhysicalBatch(members, limit) :
                source == journal && batch == journal.Batch &&
                journal.ConfirmLateBatch(start with { Next = history.First }, members, limit);
    }

    internal readonly record struct LateChild(FileWrite File, bool Directory, uint Reason, int First);

    // The deletion proof still needs the original notifications and all
    // structural events. Only recover unrelated data closes here.
    internal LateWritePlan? RecoverIndependentCloses(JournalFence journal, string root,
        HashSet<string> unmatched)
    {
        if (source != journal || batch != journal.Batch || !journal.Watches(root)) return null;
        var budget = readBudget;
        budget.Extend(busy: true);
        return CheckIndependentCloses(unmatched, journal.ResolveWrite, ConfirmPhysicalBatch, budget);
    }

    internal LateWritePlan? CheckIndependentCloses(HashSet<string> unmatched,
        Func<FileWrite, string?> resolve, Func<IReadOnlySet<UInt128>, ReadBudget, bool> confirm,
        ReadBudget budget = default)
    {
        if (incompleteJournal || unmatched.Count == 0 || collapsed == null ||
            !ReadBudget.CanGrow((long)records.Count * 160)) return null;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var parents = new Dictionary<UInt128, string>();
        foreach (var ((id, _), name) in locations)
        {
            if (budget.Expired || name != null && !names.Add(name)) return null;
            if (name != null && unmatched.Contains(name)) parents.Add(id, name);
        }
        if (parents.Count != unmatched.Count) return null;
        foreach (var parent in collapsed.Values)
            if (budget.Expired || parent != null && !names.Add(parent)) return null;

        var children = new Dictionary<UInt128, LateChild>();
        var members = new HashSet<UInt128>();
        foreach (var entry in records)
        {
            if (budget.Expired || parents.ContainsKey(entry.Child)) return null;
            if (!parents.TryGetValue(entry.Parent, out var parent)) continue;
            if (entry.Attributes != FileAttributes.Archive || (entry.Reason & ~Data) != Close ||
                (entry.Reason & Data) == 0) return null;
            members.Add(entry.Parent);
            members.Add(entry.Child);
            children[entry.Child] = new(new(parent, entry.Child, entry.Parent, true),
                false, entry.Reason, 0);
        }
        if (!members.IsSupersetOf(parents.Keys)) return null;
        foreach (var entry in records)
            if (budget.Expired || children.ContainsKey(entry.Parent) ||
                children.TryGetValue(entry.Child, out var child) && child.File.ParentId != entry.Parent)
                return null;
        budget = budget.ForImport(children.Count);
        var recovered = new List<PathChange>(children.Count);
        foreach (var (file, _, _, _) in children.Values)
        {
            if (budget.Expired || resolve(file) is not { } path ||
                !DirectoryRotation.Direct(file.Parent, path) || !names.Add(path)) return null;
            recovered.Add(new(path, ChangeKind.Modified));
        }
        return !budget.Expired && confirm(members, budget) && !budget.Expired
            ? new(children, recovered) : null;
    }

    // ReFS can deliver multiple closes without another watch event, or
    // deliver the name before a create or write reaches the journal.
    // Recover every child of every missing parent from this one batch.
    internal LateWritePlan? CheckWrites(HashSet<string> unmatched,
        Func<FileWrite, bool, string?> resolveChild, ReadBudget budget = default,
        LateWriteChecks? checks = null, bool checkLinks = false)
    {
        // Keep the failing stage, never the names or IDs of journal entries.
        LateWriteFailure = GapDetailCode.LateWriteCapture;
        var plan = BuildWritePlan(unmatched, resolveChild, ref budget, checks, checkLinks);
        if (plan != null) LateWriteFailure = null;
        else if (budget.Expired)
        {
            LateWriteFailure = GapDetailCode.LateWriteTimeLimit;
            if (source?.Batch == batch) source.RecordBoundaryTimeout(budget);
        }
        return plan;
    }

    private LateWritePlan? BuildWritePlan(HashSet<string> unmatched,
        Func<FileWrite, bool, string?> resolveChild, ref ReadBudget budget,
        LateWriteChecks? checks, bool checkLinks)
    {
        if (!ValidLateCapture || terminals != 0 && (checkLinks || checks == null) ||
            unmatched.Count == 0 ||
            !ReadBudget.CanGrow((long)records.Count * 160)) return null;

        LateWriteFailure = GapDetailCode.LateWriteHistory;
        HashSet<UInt128>? exterior = null;
        if (rejected && (checks == null ||
            (exterior = DeletedOutside(checks.Value.Outside, budget)) == null)) return null;
        HashSet<UInt128>? linkMembers = null;
        HashSet<string>? links = null;
        if (checkLinks && (checks == null || !CheckLateLinks(linkMembers = [],
            links = new(StringComparer.Ordinal), resolveChild, checks.Value, budget, exterior))) return null;
        LateWriteFailure = GapDetailCode.LateWriteHistory;
        if (linkMembers != null && exterior?.Overlaps(linkMembers) == true) return null;
        Dictionary<UInt128, Temporary?>? scopes = null;
        var children = new Dictionary<UInt128, LateChild>();
        var missing = new HashSet<string>(unmatched, StringComparer.Ordinal);
        for (int i = 0; i < records.Count; i++)
        {
            var entry = records[i];
            if (budget.Expired) return null;
            if (exterior?.Contains(entry.Parent) == true) continue;
            if (!locations.TryGetValue((entry.Parent, true), out string? parent)) return null;
            if (parent == null || !unmatched.Contains(parent)) continue;
            if (links?.Contains(parent) == true)
            {
                missing.Remove(parent);
                continue;
            }
            if (entry.Reason == ClosedDelete)
            {
                if (checks == null || parent.Length == 0 || !RepositoryLayout.OrdinaryPath(parent) ||
                    entry.Attributes != FileAttributes.Archive ||
                    locations.ContainsKey((entry.Child, true))) return null;
                var deleted = new LateChild(new(parent, entry.Child, entry.Parent, true),
                    false, ClosedDelete, i);
                scopes ??= [];
                if (children.TryGetValue(entry.Child, out var temp))
                {
                    if (i - temp.First < 3 || !CreatedFile(temp.First, entry) ||
                        !scopes.TryAdd(entry.Parent, new(temp.First, i))) return null;
                }
                else
                {
                    if (!IsReplacement(i, children) || !scopes.TryAdd(entry.Parent, null)) return null;
                    var next = records[i + 1];
                    children[next.Child] = new(new(parent, next.Child, entry.Parent, true),
                        false, NewName, i + 1);
                    i += 3;
                }
                children[entry.Child] = deleted;
                missing.Remove(parent);
                continue;
            }
            bool directory = (entry.Attributes & FileAttributes.Directory) != 0;
            uint allowed = Create | Basic | Close | (directory ? 0 : Data);
            if ((entry.Attributes & Special) != 0 || entry.Reason == 0 ||
                (entry.Reason & ~allowed) != 0 || directory && entry.Reason == Close)
                return null;

            uint reason = entry.Reason;
            int first = i;
            if (children.TryGetValue(entry.Child, out var previous))
            {
                if (previous.File.ParentId != entry.Parent || previous.Directory != directory ||
                    previous.Reason is ClosedDelete or NewName)
                    return null;
                reason |= previous.Reason;
                first = previous.First;
            }
            children[entry.Child] = new(new(parent, entry.Child, entry.Parent, true),
                directory, reason, first);
            missing.Remove(parent);
        }
        if (missing.Count != 0) return null;

        // A record under another parent, even outside the watch, may
        // identify a rename or an alias of a seemingly ordinary child.
        for (int i = 0; i < records.Count; i++)
        {
            var entry = records[i];
            if (budget.Expired || scopes?.ContainsKey(entry.Child) == true ||
                scopes?.GetValueOrDefault(entry.Parent) is { } temp && !temp.Includes(i) ||
                children.TryGetValue(entry.Child, out var child) &&
                child.File.ParentId != entry.Parent) return null;
        }

        budget = budget.ForImport(children.Count);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (scopes != null)
        {
            foreach (var parent in locations.Values)
                if (budget.Expired || parent != null && !names.Add(parent)) return null;
            names.Clear();
        }
        var recovered = new List<PathChange>(children.Count);
        if (links != null)
            foreach (var parent in links) recovered.Add(new(parent, ChangeKind.Removed));
        LateWriteFailure = GapDetailCode.LateWriteIdentity;
        foreach (var (file, directory, reason, _) in children.Values)
        {
            if (reason == ClosedDelete)
            {
                if (budget.Expired || !checks!.Value.Gone(file.Child) ||
                    scopes![file.ParentId] != null && (budget.Expired || !checks.Value.Parent(file)))
                    return null;
                recovered.Add(new(file.Parent, ChangeKind.Removed));
                continue;
            }
            if (budget.Expired || resolveChild(file, directory) is not { } path ||
                !RepositoryLayout.OrdinaryPath(path) || !names.Add(path) ||
                path.LastIndexOf('/') != (file.Parent.Length == 0 ? -1 : file.Parent.Length) ||
                !path.StartsWith(file.Parent, StringComparison.Ordinal) ||
                locations.TryGetValue((file.Child, true), out var other) &&
                    (!directory || other != path)) return null;
            if (scopes?.ContainsKey(file.ParentId) != true)
                recovered.Add(new(path, (reason & Create) != 0 ? ChangeKind.Added : ChangeKind.Modified));
        }
        if (scopes != null || exterior != null || linkMembers != null || terminals != 0)
        {
            var members = exterior ?? [];
            if (linkMembers != null) members.UnionWith(linkMembers);
            foreach (var (file, _, _, _) in children.Values)
            {
                members.Add(file.ParentId);
                members.Add(file.Child);
            }
            LateWriteFailure = GapDetailCode.LateWriteConfirmation;
            if (budget.Expired || !checks!.Value.Confirm(members, budget)) return null;
        }
        if (budget.Expired) return null;
        return new(children, recovered);
    }

    internal readonly struct LateWritePlan(
        Dictionary<UInt128, LateChild> children,
        List<PathChange> recovered)
    {
        internal void Apply(List<PathChange> paths, Action<UInt128> observeFile)
        {
            // CREATE and bare CLOSE may not have revoked the ID in ParsePage.
            foreach (var (file, directory, reason, _) in children.Values)
                if (!directory && reason != ClosedDelete && (reason & (Data | Basic | NewName)) == 0)
                    observeFile(file.Child);
            paths.AddRange(recovered);
        }
    }
}
