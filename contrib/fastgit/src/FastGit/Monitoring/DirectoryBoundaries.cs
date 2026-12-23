using static FastGit.JournalFence;

namespace FastGit;

internal sealed partial class ImportedDirectories
{
    // When the exact walk cannot be reconstructed, bound its effects.
    // The order of two different files' operations is immaterial. Each ID
    // must have one physical parent and a verifiable end state.
    internal readonly record struct BoundaryPlan(List<PathChange> Scopes, List<UInt128> Unseen)
    {
        internal void Apply(List<PathChange> paths, Action<UInt128> observe)
        {
            foreach (var id in Unseen) observe(id);
            paths.AddRange(Scopes);
        }
    }

    private sealed class BoundaryNode(UInt128 parent, bool directory)
    {
        internal readonly UInt128 Parent = parent;
        internal readonly bool Directory = directory;
        internal uint Last;
        internal bool Closed => (Last & Close) != 0;
        internal bool Observed;

        internal bool Add(Entry entry)
        {
            if (entry.Parent != Parent || Last == ClosedDelete ||
                entry.Attributes != (Directory ? FileAttributes.Directory : FileAttributes.Archive))
                return false;
            uint reason = entry.Reason;
            // A NEW_NAME close can arrive alone in the next read. Never
            // use it to repair a broken rename within the current read.
            bool valid = Last switch
            {
                OldName => reason == NewName,
                NewName => reason == (NewName | Close),
                _ when reason == OldName => !Directory && (Last == 0 || Closed),
                _ when reason == (NewName | Close) => !Directory && Last == 0,
                _ when reason == ClosedDelete => Last == 0 || Closed,
                // The journal accumulates an open handle's reasons. A
                // close on its own cannot close a preceding create.
                _ => reason != 0 && (reason & ~(Create | Basic | Close | (Directory ? 0 : Data))) == 0 &&
                    (Closed || (reason & Last) == Last) &&
                    ((reason & Create) == 0 || Last == 0 || !Closed && (Last & Create) != 0)
            };
            Observed |= (reason & (Data | Basic | OldName | NewName)) != 0 || reason == ClosedDelete;
            Last = reason;
            return valid;
        }
    }

    internal BoundaryPlan? RecoverBoundaries(JournalFence journal, string root,
        HashSet<string> unmatched, List<PathChange> paths, bool deletion)
    {
        if (source != journal || batch != journal.Batch || !journal.Watches(root)) return null;
        var budget = readBudget;
        budget.Extend(busy: true);
        return CheckBoundaries(unmatched, deletion, journal.ResolveChild,
            new(journal.ConfirmedGone, journal.ConfirmLateParent, journal.CheckExterior,
                journal.LinksChanged ? ConfirmPhysicalBatch : ConfirmLateBatch,
                journal.LinksChanged ? new(paths, journal.ResolveLocalLinks, journal.CheckExteriorFile) : null),
            budget);
    }

    internal BoundaryPlan? CheckBoundaries(HashSet<string> unmatched, bool deletion,
        Func<FileWrite, bool, string?> resolve, LateWriteChecks checks, ReadBudget budget = default)
    {
        var plan = BuildBoundaryPlan(unmatched, deletion, resolve, checks, ref budget);
        // The journal read has already completed. A later timeout during
        // physical verification must include its actual, possibly larger budget.
        if (plan == null && budget.Expired && source?.Batch == batch)
            source.RecordBoundaryTimeout(budget);
        return plan;
    }

    private BoundaryPlan? BuildBoundaryPlan(HashSet<string> unmatched, bool deletion,
        Func<FileWrite, bool, string?> resolve, LateWriteChecks checks, ref ReadBudget budget)
    {
        if (incompleteJournal || !ReadBudget.CanGrow((long)records.Count * 320)) return null;
        var roots = new Dictionary<UInt128, string>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var missing = new HashSet<string>(unmatched, StringComparer.Ordinal);
        // Keep matched, independent parents on the normal watch path.
        // A failed deletion match also needs every folded local tree and
        // each branch whose rename might have consumed a removal name.
        foreach (var ((id, extended), path) in locations)
        {
            if (budget.Expired || !extended) return null;
            if (path == null) continue;
            if (!names.Add(path)) return null;
            if (missing.Remove(path)) roots.Add(id, path);
        }
        bool exterior = false;
        if (collapsed != null)
            foreach (var ((id, extended), path) in collapsed)
            {
                if (budget.Expired || !extended) return null;
                if (path == null) { exterior = true; continue; }
                if (!deletion || !names.Add(path)) return null;
                missing.Remove(path);
                roots.Add(id, path);
            }
        if (missing.Count != 0 || roots.Count == 0) return null;
        Dictionary<UInt128, Entry>? links = null;
        foreach (var entry in records)
        {
            if (budget.Expired) return null;
            if ((entry.Reason & HardLink) != 0)
            {
                // Only a resolved exterior parent can contribute a link.
                // Recheck every occurrence and live alias of these IDs
                // once the local members are known.
                if (!deletion || checks.Watch == null || entry.Reason != ClosedLink ||
                    entry.Attributes != FileAttributes.Archive ||
                    !locations.TryGetValue((entry.Parent, true), out var parent) ||
                    parent != null) return null;
                (links ??= []).TryAdd(entry.Child, default);
            }
            if ((entry.Attributes & FileAttributes.Directory) != 0)
            {
                // A moved ancestor could have changed the scope of even
                // an earlier write. Aggregate parent flags lose this fact
                // when ParsePage folds a removed directory into its parent.
                if (entry.Attributes != FileAttributes.Directory ||
                    entry.Reason == 0 || entry.Reason != ClosedDelete &&
                    (entry.Reason & ~(Create | Basic | Close)) != 0)
                    return null;
            }
            else if (deletion && (entry.Reason & (OldName | NewName)) != 0 &&
                locations.GetValueOrDefault((entry.Parent, true)) is { } path &&
                !Observation.IsMetadata(path))
                roots.TryAdd(entry.Parent, path);
        }
        if (checks.Watch != null && links == null) return null;

        // A new, surviving child directory may itself have children in
        // this batch. Include them even if the watch named that directory.
        var scopes = new HashSet<string>(roots.Values, StringComparer.Ordinal);
        foreach (var ((id, _), path) in locations)
        {
            if (budget.Expired) return null;
            if (path != null && Below(path, scopes)) roots.TryAdd(id, path);
        }

        // Follow explicit directory deletions backwards to the first
        // surviving parent. A missing edge, cycle or reuse after removal
        // leaves an unaccounted parent and invalidates the whole proof.
        var removed = new HashSet<UInt128>();
        var members = new HashSet<UInt128>(roots.Keys);
        for (int i = records.Count - 1; i >= 0; i--)
        {
            var entry = records[i];
            if (budget.Expired || !Known(entry.Parent) && !removed.Contains(entry.Parent))
                return null;
            if (entry.Reason != ClosedDelete || entry.Attributes != FileAttributes.Directory)
                continue;
            if (Known(entry.Child) || !removed.Add(entry.Child)) return null;
            if (members.Contains(entry.Parent)) members.Add(entry.Child);
        }

        var nodes = new Dictionary<UInt128, BoundaryNode>();
        var observed = new HashSet<UInt128>();
        foreach (var entry in records)
        {
            if (budget.Expired) return null;
            if (members.Contains(entry.Parent)) observed.Add(entry.Parent);
            else if (!roots.ContainsKey(entry.Child)) continue;
            if (!nodes.TryGetValue(entry.Child, out var child))
            {
                bool directory = entry.Attributes == FileAttributes.Directory;
                if (Known(entry.Child) && (!directory || !roots.ContainsKey(entry.Child))) return null;
                // A directory cannot have children before its first CREATE.
                // Later records can repeat CREATE until the handle closes.
                if (directory && (entry.Reason & Create) != 0 && observed.Contains(entry.Child)) return null;
                nodes.Add(entry.Child, child = new(entry.Parent, directory));
            }
            if (!child.Add(entry)) return null;
        }
        if (!observed.IsSupersetOf(roots.Keys)) return null;

        // A conflicting earlier use outside the branch can precede its
        // discovery. No occurrence of a child ID may escape its owner.
        foreach (var entry in records)
            if (budget.Expired || nodes.TryGetValue(entry.Child, out var child) &&
                child.Parent != entry.Parent) return null;

        budget = budget.ForImport(roots.Count + nodes.Count + (links?.Count ?? 0));
        if (exterior)
        {
            var outside = DeletedOutside(checks.Outside, budget, members);
            if (outside == null || members.Overlaps(outside)) return null;
            members.UnionWith(outside);
        }
        var changes = new List<PathChange>(scopes.Count);
        foreach (var (id, name) in roots)
        {
            if (budget.Expired || !RepositoryLayout.OrdinaryPath(name) ||
                !checks.Parent(new(name, 0, id, true))) return null;
            if (!Below(name, scopes)) changes.Add(new(name, ChangeKind.Removed));
        }
        List<UInt128> unseen = [];
        foreach (var (id, node) in nodes)
        {
            if (budget.Expired || !node.Closed) return null;
            members.Add(id);
            // ParsePage already withdrew writes, deletes and renames.
            if (!node.Directory && !node.Observed) unseen.Add(id);
            if (node.Last == ClosedDelete)
            {
                if (!checks.Gone(id)) return null;
                continue;
            }
            if (!roots.TryGetValue(node.Parent, out var parent))
            {
                // A surviving parent can itself be new. Require its own
                // complete history and confirm its exact live location.
                if (!node.Directory || !roots.ContainsKey(id) ||
                    !locations.TryGetValue((node.Parent, true), out parent) || parent == null)
                    return null;
                members.Add(node.Parent);
            }
            if (resolve(new(parent, id, node.Parent, true), node.Directory) is not { } name ||
                !DirectoryRotation.Direct(parent, name) ||
                (roots.TryGetValue(id, out var known) ? name != known : !names.Add(name)))
                return null;
        }
        if (links != null && !CheckExteriorLinks(links, null, members, checks, budget)) return null;
        return !budget.Expired && checks.Confirm(members, budget) && !budget.Expired
            ? new(changes, unseen) : null;

        bool Known(UInt128 id) => locations.ContainsKey((id, true)) ||
            collapsed?.ContainsKey((id, true)) == true;
    }
}
