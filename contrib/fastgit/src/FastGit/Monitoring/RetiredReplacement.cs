using static FastGit.ChangeKind;
using static FastGit.JournalFence;

namespace FastGit;

internal sealed partial class ImportedDirectories
{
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
        UInt128 root, UInt128 old = default, UInt128 destination = default)
    {
        foreach (var entry in records)
        {
            if (budget.Expired) return false;
            if (entry.Parent != root && entry.Parent != old && entry.Parent != destination &&
                (members.Contains(entry.Child) || members.Contains(entry.Parent))) return false;
        }
        return true;
    }

    // A cache cleanup can be followed by a scratch file and a file
    // replacement in a different branch of the same surviving parent.
    // The destination watch reports Modified, not the replaced file ID.
    private DirectoryRotation? TryRetiredReplacement(string root, UInt128 id, ReadBudget budget,
        Func<FileWrite, bool, string?> resolveChild, Func<IReadOnlySet<UInt128>, bool> confirm)
    {
        const uint deleted = 0x80000200;
        if (incompleteJournal || id == 0 || !RepositoryLayout.OrdinaryPath(root) ||
            !ReadBudget.CanGrow((long)records.Count * 160)) return null;

        UInt128 old = 0, moved = 0, destination = 0;
        foreach (var entry in records)
        {
            if (budget.Expired) return null;
            if (entry.Parent == id)
            {
                if (old == 0) old = entry.Child;
                if (entry.Reason == OldName) moved = entry.Child;
            }
            else if (entry.Child == moved && entry.Reason == NewName) destination = entry.Parent;
        }
        if (old == 0 || moved == 0 || destination == 0 || destination == old ||
            !locations.TryGetValue((destination, true), out string? parent) ||
            parent == null || !parent.StartsWith(root + "/", StringComparison.Ordinal))
            return null;

        var local = new List<Entry>();
        foreach (var entry in records)
        {
            if (budget.Expired) return null;
            if (entry.Parent == id || entry.Parent == old || entry.Parent == destination)
                local.Add(entry);
        }
        var rows = new ReplacementRows(local, budget);
        var members = new HashSet<UInt128> { id, old, destination };
        int retired = 0;
        while (rows.Next.Parent == old)
        {
            UInt128 leaf = rows.Next.Child;
            if (!members.Add(leaf) || !rows.Take(old, leaf, deleted)) return null;
            retired++;
        }
        if (retired == 0 || !rows.Take(id, old, deleted, FileAttributes.Directory)) return null;
        UInt128 scratch = rows.Next.Child;
        if (!members.Add(scratch) || !rows.CreateFile(id, scratch) || !rows.Take(id, scratch, deleted) ||
            !members.Add(moved) || !rows.CreateFile(id, moved)) return null;
        UInt128 replaced = rows.Next.Child;
        if (!members.Add(replaced) || !rows.Take(destination, replaced, deleted) ||
            !rows.Rename(id, destination, moved) || !rows.Complete ||
            !Isolated(members, budget, id, old, destination) ||
            resolveChild(new(parent, moved, destination, true), false) is not { } target ||
            !DirectoryRotation.Direct(parent, target) || budget.Expired || !confirm(members))
            return null;
        return new(root, root, "", 0)
        {
            RetiredFiles = retired, Replacement = target, Budget = budget,
            Steps = [], Files = new HashSet<string>()
        };
    }
}

internal sealed partial record DirectoryRotation
{
    internal string? Replacement { get; init; }

    private bool MatchReplacement(List<PathChange> paths)
    {
        var changes = new List<PathChange>();
        bool installed = false;
        foreach (var (path, kind) in paths)
        {
            if (!CheckScope(path, kind, out bool inside)) return false;
            if (!inside) continue;
            if (!RepositoryLayout.OrdinaryPath(path)) return false;
            if (kind != Modified) changes.Add(new(path, kind));
            else if (path == Replacement)
            {
                if (changes.Count != RetiredFiles + 5) return false;
                installed = true;
            }
            else if (path.Equals(Replacement, StringComparison.OrdinalIgnoreCase)) return false;
        }
        if (!installed || changes.Count != RetiredFiles + 5) return false;
        string old = changes[RetiredFiles].Path;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { Branch(Replacement!, Root.Length + 1).ToString() };
        if (!Direct(Root, old) || !names.Add(old) || changes[RetiredFiles].Kind != Removed)
            return false;
        for (int i = 0; i < RetiredFiles; i++)
        {
            var (path, kind) = changes[i];
            if (Budget.Expired || kind != Removed || !Direct(old, path) || !names.Add(path))
                return false;
        }
        for (int i = RetiredFiles + 1; i < changes.Count; i += 2)
        {
            var (path, kind) = changes[i];
            if (kind != Added || !Direct(Root, path) || !names.Add(path) ||
                changes[i + 1] != new PathChange(path, Removed)) return false;
        }
        return !Budget.Expired;
    }
}
