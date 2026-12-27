using static FastGit.ChangeKind;
using static FastGit.JournalFence;

namespace FastGit;

internal sealed partial class ImportedDirectories
{
    internal bool IndependentReplacements(Dictionary<string, List<PathChange>> groups,
        HashSet<string>? linkParents)
    {
        if (source == null || batch != source.Batch || source.LinksChanged != (linkParents != null))
            return false;
        var budget = readBudget;
        budget.Extend(busy: true);
        var members = new HashSet<UInt128>();
        bool Collect(IReadOnlySet<UInt128> ids, ReadBudget time)
        {
            foreach (var id in ids)
                if (time.Expired || !members.Add(id)) return false;
            return true;
        }
        foreach (var (parent, paths) in groups)
        {
            // A linked scratch name may be reused. Its complete physical
            // history is verified below, separately from the publications.
            if (linkParents?.Contains(parent) == true)
            {
                foreach (var item in paths)
                    if (budget.Expired || item.Kind is not (Added or Removed or Modified) ||
                        !DirectoryAncestry.Direct(parent, item.Path)) return false;
                continue;
            }
            if (!CheckReplacement(parent, paths, budget, source.ResolveWrite,
                source.ConfirmedGone, Collect)) return false;
        }
        if (groups.Count == 0 || budget.Expired) return false;
        return linkParents == null ? ConfirmLateBatch(members, budget) :
            ConfirmReplacementLinks(members, linkParents, source.ResolveChild,
                new(source.ConfirmedGone, source.ConfirmLateParent,
                    source.CheckExterior, ConfirmPhysicalBatch), budget);
    }

    // The replacement and every unrelated link must be disjoint and
    // stay valid through the same journal suffix.
    internal bool ConfirmReplacementLinks(IReadOnlySet<UInt128> ids, HashSet<string> expected,
        Func<FileWrite, bool, string?> resolve, LateWriteChecks checks, ReadBudget budget)
    {
        var members = new HashSet<UInt128>(ids);
        var parents = new HashSet<string>(StringComparer.Ordinal);
        return CheckLateLinks(members, parents, resolve, checks, budget) &&
            parents.SetEquals(expected) && checks.Confirm(members, budget) && !budget.Expired;
    }

    // An independent editor can repeatedly publish to the same name while
    // a directory is deleted elsewhere. Never let any of these names or
    // IDs contribute to the counts of the disappearing directory.
    internal bool CheckReplacement(string parent, List<PathChange> paths, ReadBudget budget,
        Func<FileWrite, string?> resolve, Func<UInt128, bool> gone,
        Func<IReadOnlySet<UInt128>, ReadBudget, bool> confirm)
    {
        if (incompleteJournal || !RepositoryLayout.OrdinaryPath(parent) ||
            !ReadBudget.CanGrow((long)records.Count * 160)) return false;
        UInt128 id = 0;
        foreach (var ((value, extended), name) in locations)
        {
            if (budget.Expired) return false;
            if (!parent.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            if (id != 0 || !extended || parent != name) return false;
            id = value;
        }
        if (id == 0) return false;
        var local = new List<Entry>();
        foreach (var entry in records)
        {
            if (budget.Expired) return false;
            if (entry.Parent == id) local.Add(entry);
        }
        var changes = new List<PathChange>();
        var modified = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in paths)
        {
            if (budget.Expired || !DirectoryAncestry.Direct(parent, item.Path)) return false;
            if (item.Kind == Modified) modified.Add(item.Path);
            else changes.Add(item);
        }
        if (changes.Count < 2) return false;
        var members = new HashSet<UInt128> { id };
        // Expiring an archive is optional. Even when a rename follows a
        // separate file creation, its last record is NewName | Close.
        if (local is [{ Reason: OldName or ClosedDelete }, ..,
            { Reason: ClosedCreation or ClosedDelete }])
            return CheckFileRotation(parent, id, local, changes, modified, members, budget, resolve, gone) &&
                Isolated(members, budget, id) && confirm(members, budget) && !budget.Expired;
        var rows = new ReplacementRows(local, budget);
        if (changes[1].Kind == Removed)
        {
            // Overwrite reports a removed staging name and a modified
            // destination. An explicit delete before the move has the same
            // journal sequence, but names the removed target and both ends
            // of the rename. The watch may coalesce repeated modifications.
            UInt128 previous = 0;
            string? destination = null;
            bool overwrite = false;
            var scratch = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (changes.Count % 2 != 0) return false;
            for (int n = 0; n < changes.Count;)
            {
                var (path, kind) = changes[n++];
                var removed = changes[n++];
                UInt128 next = rows.Next.Child;
                if (kind != Added || removed.Kind != Removed ||
                    scratch.TryGetValue(path, out var prior) && prior != path ||
                    !members.Add(next) || !rows.CreateFile(id, next)) return false;
                if (removed.Path == path) overwrite = true;
                else
                {
                    destination ??= removed.Path;
                    if (removed.Path != destination || n == changes.Count ||
                        changes[n++] != new PathChange(path, RenamedFrom) ||
                        changes[n++] != new PathChange(destination, RenamedTo)) return false;
                }
                scratch.Add(path);
                modified.Remove(path);
                UInt128 old = rows.Next.Child;
                if ((previous == 0 ? !members.Add(old) : old != previous) ||
                    !rows.Take(id, old, ClosedDelete) || !rows.Rename(id, id, next) ||
                    budget.Expired || !gone(old)) return false;
                previous = next;
            }
            if (budget.Expired || resolve(new(parent, previous, id, true)) is not { } target ||
                destination != null && destination != target || scratch.Contains(target) ||
                !modified.Remove(target) && overwrite) return false;
        }
        else
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int n = 0; n < changes.Count;)
            {
                string from = changes[n].Path;
                UInt128 child = rows.Next.Child;
                if (!members.Add(child) || !names.Add(from)) return false;
                if (changes[n].Kind == Added)
                {
                    if (!rows.CreateFile(id, child)) return false;
                    n++;
                }
                if (n + 1 >= changes.Count || changes[n++] != new PathChange(from, RenamedFrom) ||
                    changes[n++] is not { Kind: RenamedTo } to || !names.Add(to.Path) ||
                    !rows.Rename(id, id, child) || budget.Expired ||
                    resolve(new(parent, child, id, true)) != to.Path) return false;
                modified.Remove(from);
                modified.Remove(to.Path);
            }
        }
        return modified.Count == 0 && rows.Complete && Isolated(members, budget, id) &&
            confirm(members, budget) && !budget.Expired;
    }

    private sealed class ReplacementRows(List<Entry> local, ReadBudget budget)
    {
        private int position;
        public bool Complete => position == local.Count && !budget.Expired;
        public Entry Next => position < local.Count ? local[position] : default;
        public bool Take(UInt128 folder, UInt128 child, uint reason,
            FileAttributes attributes = FileAttributes.Archive) =>
            !budget.Expired && position < local.Count &&
            local[position++] == new Entry(folder, child, true, reason, attributes);

        public bool CreateFile(UInt128 parent, UInt128 child) =>
            Take(parent, child, Create) && Take(parent, child, 0x102) &&
            Take(parent, child, 0x80000102);

        public bool Rename(UInt128 from, UInt128 to, UInt128 child) =>
            Take(from, child, OldName) && Take(to, child, NewName) && Take(to, child, NewName | Close);
    }

    // Include uses before the deletion. Neither a file nor one of the
    // parents may have had another location earlier in the read.
    private bool Isolated(HashSet<UInt128> members, ReadBudget budget,
        UInt128 root)
    {
        foreach (var entry in records)
        {
            if (budget.Expired) return false;
            if (entry.Parent != root &&
                (members.Contains(entry.Child) || members.Contains(entry.Parent))) return false;
        }
        return true;
    }
}
