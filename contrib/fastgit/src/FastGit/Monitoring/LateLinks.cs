using static FastGit.JournalFence;

namespace FastGit;

internal sealed partial class ImportedDirectories
{
    private const uint HardLink = 0x10000, ClosedLink = HardLink | Close;
    private enum LinkStep : byte { None, Created, Written, Closed, Linked, Deleted }

    // ReFS can report the name that survived a link operation, even if
    // another directory received the notification. Collect all affected
    // parents first, including any that the watch already matched.
    // The caller must confirm the combined IDs against input anchors and
    // the journal suffix, retire these parents, and discard directory views.
    internal bool CheckLateLinks(HashSet<UInt128> members, HashSet<string> parents,
        Func<FileWrite, bool, string?> resolveChild, LateWriteChecks checks, ReadBudget budget)
    {
        if (incompleteJournal || !ReadBudget.CanGrow((long)records.Count * 160)) return false;
        var linked = new Dictionary<UInt128, FileWrite>();
        foreach (var entry in records)
        {
            if (budget.Expired) return false;
            if ((entry.Reason & HardLink) == 0) continue;
            if (entry.Reason != ClosedLink || entry.Attributes != FileAttributes.Archive ||
                !locations.TryGetValue((entry.Parent, true), out var parent) ||
                parent == null || !RepositoryLayout.OrdinaryPath(parent)) return false;
            if (linked.TryAdd(entry.Parent, new(parent, entry.Child, entry.Parent, true)) &&
                (!members.Add(entry.Parent) || !parents.Add(parent))) return false;
        }
        if (linked.Count == 0) return false;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var parent in locations.Values)
            if (budget.Expired || parent != null && !names.Add(parent)) return false;
        if (collapsed != null)
            foreach (var parent in collapsed.Values)
                if (budget.Expired || parent != null && !names.Add(parent)) return false;

        // Other files can interleave freely. Keep each ID's complete
        // create/write/close sequence and reject any use after deletion.
        var files = new Dictionary<UInt128, (FileWrite File, LinkStep Step)>();
        foreach (var entry in records)
        {
            if (budget.Expired) return false;
            if (!linked.TryGetValue(entry.Parent, out var owner)) continue;
            if (entry.Attributes != FileAttributes.Archive ||
                locations.ContainsKey((entry.Child, true))) return false;
            if (!files.TryGetValue(entry.Child, out var prior))
            {
                if (!members.Add(entry.Child)) return false;
                prior = (owner with { Child = entry.Child }, LinkStep.None);
            }
            else if (prior.File.ParentId != entry.Parent) return false;
            var next = (prior.Step, entry.Reason) switch
            {
                (LinkStep.None, Create) => LinkStep.Created,
                (LinkStep.Created, 0x102) => LinkStep.Written,
                (LinkStep.Written, 0x80000102) => LinkStep.Closed,
                (LinkStep.Closed or LinkStep.Linked, ClosedLink) => LinkStep.Linked,
                // The previous temporary file may be deleted in this drain.
                (LinkStep.None or LinkStep.Linked, ClosedDelete) => LinkStep.Deleted,
                _ => LinkStep.None
            };
            if (next == LinkStep.None) return false;
            files[entry.Child] = (prior.File, next);
        }
        // An earlier use as a parent or an alias under any other parent
        // is a veto, even outside the worktree or below a deleted root.
        foreach (var entry in records)
            if (budget.Expired || linked.ContainsKey(entry.Child) || files.ContainsKey(entry.Parent) ||
                files.TryGetValue(entry.Child, out var file) && file.File.ParentId != entry.Parent)
                return false;

        foreach (var file in linked.Values)
            if (budget.Expired || !checks.Parent(file)) return false;
        // Link counts cannot be inferred from the number of edits. Check
        // the live single name or verify an explicit final deletion by ID.
        foreach (var (file, step) in files.Values)
        {
            if (budget.Expired) return false;
            if (step == LinkStep.Deleted)
            {
                if (!checks.Gone(file.Child)) return false;
            }
            else if (step != LinkStep.Linked || resolveChild(file, false) is not { } path ||
                !DirectoryRotation.Direct(file.Parent, path) || !names.Add(path)) return false;
        }
        return !budget.Expired;
    }
}
