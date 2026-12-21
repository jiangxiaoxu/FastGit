using static FastGit.ChangeKind;
using static FastGit.JournalFence;

namespace FastGit;

internal sealed partial class ImportedDirectories
{
    internal bool IndependentReplacement(string parent, List<PathChange> paths)
    {
        if (source is not { LinksChanged: false } || batch != source.Batch)
            return false;
        var budget = readBudget;
        budget.Extend(busy: true);
        return CheckReplacement(parent, paths, budget, source.ResolveWrite,
            source.ConfirmedGone, ConfirmLateBatch);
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
            if (budget.Expired || !DirectoryRotation.Direct(parent, item.Path)) return false;
            if (item.Kind == Modified) modified.Add(item.Path);
            else changes.Add(item);
        }
        if (changes.Count < 2) return false;
        var rows = new ReplacementRows(local, budget);
        var members = new HashSet<UInt128> { id };
        if (changes[1].Kind == Removed)
        {
            // ReFS reports a replacement as removal of the staged name
            // and modification of the destination. The watch can coalesce
            // repeated modifications, but never the structural pairs.
            UInt128 previous = 0;
            var scratch = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (changes.Count % 2 != 0) return false;
            for (int n = 0; n < changes.Count; n += 2)
            {
                var (path, kind) = changes[n];
                UInt128 next = rows.Next.Child;
                if (kind != Added || changes[n + 1] != new PathChange(path, Removed) ||
                    scratch.TryGetValue(path, out var prior) && prior != path ||
                    !members.Add(next) || !rows.CreateFile(id, next)) return false;
                scratch.Add(path);
                modified.Remove(path);
                UInt128 old = rows.Next.Child;
                if ((previous == 0 ? !members.Add(old) : old != previous) ||
                    !rows.Take(id, old, ClosedDelete) || !rows.Rename(id, id, next) ||
                    budget.Expired || !gone(old)) return false;
                previous = next;
            }
            if (budget.Expired || resolve(new(parent, previous, id, true)) is not { } target ||
                !modified.Remove(target) || scratch.Contains(target)) return false;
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
}
