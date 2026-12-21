using static FastGit.JournalFence;

namespace FastGit;

internal sealed partial class ImportedDirectories
{
    // A batch of explicit CLOSE records may have no watch events at all.
    // Estimate the lookup cost by distinct worktree file, not volume traffic.
    internal bool NeedsFullCloseRead(ReadBudget budget)
    {
        if (bareCloses < 2 || rejected || incompleteJournal || budget.CanProbeImport(bareCloses))
            return false;
        HashSet<UInt128>? files = null;
        foreach (var entry in records)
        {
            if (entry.Reason != Close || (entry.Attributes & (FileAttributes.Directory | Special)) != 0 ||
                !locations.TryGetValue((entry.Parent, true), out var parent) || parent == null ||
                parent.Length != 0 && !RepositoryLayout.OrdinaryPath(parent)) continue;
            if ((files ??= []).Add(entry.Child) && files.Count > 1 &&
                !budget.CanProbeImport(files.Count)) return true;
        }
        return false;
    }

    internal LateWritePlan? RecoverWrites(JournalFence journal, string root,
        HashSet<string> unmatched)
    {
        if (source != journal || batch != journal.Batch || !journal.CanCheckImport(this) ||
            !journal.Watches(root)) return null;
        var budget = readBudget;
        budget.Extend(busy: true);
        return CheckWrites(unmatched, journal.ResolveChild, budget,
            new(journal.ConfirmedGone, journal.ConfirmLateParent, journal.CheckExterior, ConfirmLateBatch));
    }

    internal readonly record struct LateChild(FileWrite File, bool Directory, uint Reason, int First);

    // ReFS can deliver multiple closes without another watch event, or
    // deliver the name before a create or write reaches the journal.
    // Recover every child of every missing parent from this one batch.
    internal LateWritePlan? CheckWrites(HashSet<string> unmatched,
        Func<FileWrite, bool, string?> resolveChild, ReadBudget budget = default,
        LateWriteChecks? checks = null)
    {
        if (incompleteJournal || unmatched.Count == 0 ||
            !ReadBudget.CanGrow((long)records.Count * 160)) return null;

        HashSet<UInt128>? exterior = null;
        if (rejected && (checks == null ||
            (exterior = DeletedOutside(checks.Value.Outside, budget)) == null)) return null;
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
        if (scopes != null || exterior != null)
        {
            var members = exterior ?? [];
            foreach (var (file, _, _, _) in children.Values)
            {
                members.Add(file.ParentId);
                members.Add(file.Child);
            }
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
