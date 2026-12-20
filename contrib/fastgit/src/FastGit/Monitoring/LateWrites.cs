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
        return CheckWrites(unmatched, journal.ResolveChild, budget);
    }

    // ReFS can deliver multiple closes without another watch event, or
    // deliver the name before a create or write reaches the journal.
    // Recover every child of every missing parent from this one batch.
    internal LateWritePlan? CheckWrites(HashSet<string> unmatched,
        Func<FileWrite, bool, string?> resolveChild, ReadBudget budget = default)
    {
        if (rejected || incompleteJournal || unmatched.Count == 0 ||
            !ReadBudget.CanGrow((long)records.Count * 160)) return null;

        var children = new Dictionary<UInt128, (FileWrite File, bool Directory, uint Reason)>();
        var missing = new HashSet<string>(unmatched, StringComparer.Ordinal);
        foreach (var entry in records)
        {
            if (budget.Expired || !locations.TryGetValue((entry.Parent, true), out string? parent))
                return null;
            if (parent == null || !unmatched.Contains(parent)) continue;
            bool directory = (entry.Attributes & FileAttributes.Directory) != 0;
            uint allowed = Create | Basic | Close | (directory ? 0 : Data);
            if ((entry.Attributes & Special) != 0 || entry.Reason == 0 ||
                (entry.Reason & ~allowed) != 0 || directory && entry.Reason == Close)
                return null;

            uint reason = entry.Reason;
            if (children.TryGetValue(entry.Child, out var previous))
            {
                if (previous.File.ParentId != entry.Parent || previous.Directory != directory)
                    return null;
                reason |= previous.Reason;
            }
            children[entry.Child] = (new(parent, entry.Child, entry.Parent, true), directory, reason);
            missing.Remove(parent);
        }
        if (missing.Count != 0) return null;

        // A record under another parent, even outside the watch, may
        // identify a rename or an alias of a seemingly ordinary child.
        foreach (var entry in records)
            if (budget.Expired || children.TryGetValue(entry.Child, out var child) &&
                child.File.ParentId != entry.Parent) return null;

        budget = budget.ForImport(children.Count);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var recovered = new List<PathChange>(children.Count);
        foreach (var (file, directory, reason) in children.Values)
        {
            if (budget.Expired || resolveChild(file, directory) is not { } path ||
                !RepositoryLayout.OrdinaryPath(path) || !names.Add(path) ||
                path.LastIndexOf('/') != (file.Parent.Length == 0 ? -1 : file.Parent.Length) ||
                !path.StartsWith(file.Parent, StringComparison.Ordinal) ||
                locations.TryGetValue((file.Child, true), out var other) &&
                    (!directory || other != path)) return null;
            recovered.Add(new(path, (reason & Create) != 0 ? ChangeKind.Added : ChangeKind.Modified));
        }
        if (budget.Expired) return null;
        return new(children, recovered);
    }

    internal readonly struct LateWritePlan(
        Dictionary<UInt128, (FileWrite File, bool Directory, uint Reason)> children,
        List<PathChange> recovered)
    {
        internal void Apply(List<PathChange> paths, Action<UInt128> observeFile)
        {
            // CREATE and bare CLOSE may not have revoked the ID in ParsePage.
            foreach (var (file, directory, reason) in children.Values)
                if (!directory && (reason & (Data | Basic)) == 0) observeFile(file.Child);
            paths.AddRange(recovered);
        }
    }
}
