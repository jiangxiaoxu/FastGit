using static FastGit.ChangeKind;
using static FastGit.JournalFence;

namespace FastGit;

internal sealed partial class ImportedDirectories
{
    // Overlapping creates and in-place renames defeat the simple deletion
    // counts. Require the complete lifetime of a temporary directory and
    // each of its files. No member may have another parent in this read.
    private DirectoryRotation? TryTemporaryDirectory(string root, UInt128 id, ReadBudget budget,
        Func<IReadOnlySet<UInt128>, bool> confirm)
    {
        const uint deleted = 0x80000200;
        const FileAttributes dir = FileAttributes.Directory, file = FileAttributes.Archive;
        if (incompleteJournal || id == 0 || budget.Expired ||
            !RepositoryLayout.OrdinaryPath(root) ||
            !ReadBudget.CanGrow((long)records.Count * 160)) return null;

        // An older sibling can be removed first. Its leaves precede the
        // only record naming that directory, so discover both roots first.
        UInt128 old = 0, folder = 0;
        foreach (var entry in records)
        {
            if (budget.Expired) return null;
            if (entry.Parent != id) continue;
            if (entry.Attributes != dir) return null;
            if (entry.Reason == Create)
            {
                folder = entry.Child;
                break;
            }
            if (old != 0 || entry.Reason != deleted) return null;
            old = entry.Child;
        }
        if (folder == 0 || folder == old) return null;
        var members = new HashSet<UInt128> { id, folder };
        if (old != 0) members.Add(old);
        if (!CollectMembers(members, budget)) return null;

        var local = new List<Entry>();
        foreach (var entry in records)
        {
            if (budget.Expired) return null;
            if (members.Contains(entry.Parent)) local.Add(entry);
            else if (members.Contains(entry.Child)) return null;
        }
        int position = 0;
        bool Take(UInt128 parent, UInt128 child, uint reason, FileAttributes attributes) =>
            !budget.Expired && position < local.Count &&
            local[position++] == new Entry(parent, child, true, reason, attributes);
        var seen = new HashSet<UInt128> { id, folder };
        int retired = 0;
        if (old != 0)
        {
            seen.Add(old);
            while (position < local.Count && local[position].Parent == old)
            {
                UInt128 child = local[position].Child;
                if (!seen.Add(child) || !Take(old, child, deleted, file)) return null;
                retired++;
            }
            if (retired == 0 || !Take(id, old, deleted, dir)) return null;
        }
        if (!Take(id, folder, Create, dir) || !Take(id, folder, Create | Close, dir)) return null;

        var open = new HashSet<UInt128>();
        var live = new HashSet<UInt128>();
        var steps = new List<(ChangeKind, UInt128)>();
        while (position < local.Count && local[position].Parent == folder)
        {
            var entry = local[position++];
            if (budget.Expired || entry.Attributes != file) return null;
            UInt128 child = entry.Child;
            uint reason = entry.Reason;
            if (reason == Create)
            {
                if (!seen.Add(child)) return null;
                open.Add(child);
                steps.Add((Added, child));
            }
            else if (reason == OldName)
            {
                if (!live.Contains(child) || !Take(folder, child, NewName, file) ||
                    !Take(folder, child, NewName | Close, file)) return null;
                steps.Add((RenamedFrom, child));
                steps.Add((RenamedTo, child));
            }
            else if (reason == deleted)
            {
                if (!live.Remove(child)) return null;
                steps.Add((Removed, child));
            }
            else if (!open.Contains(child) || (reason & Create) == 0 ||
                (reason & ~(Create | Data | Close)) != 0) return null;
            else if ((reason & Close) != 0)
            {
                open.Remove(child);
                live.Add(child);
            }
        }
        if (steps.Count == 0 || open.Count != 0 || live.Count != 0 ||
            !Take(id, folder, deleted, dir) || position != local.Count ||
            !confirm(members) || budget.Expired) return null;
        return new(root, root, "", 0)
        {
            RetiredFiles = retired, Temporary = steps, Budget = budget,
            Steps = [], Files = new HashSet<string>()
        };
    }
}

internal sealed partial record DirectoryRotation
{
    internal IReadOnlyList<(ChangeKind Kind, UInt128 Id)>? Temporary { get; init; }

    private bool MatchTemporary(List<PathChange> paths)
    {
        var changes = new List<PathChange>();
        foreach (var (path, kind) in paths)
        {
            if (!CheckScope(path, kind, out bool inside)) return false;
            if (!inside) continue;
            if (!RepositoryLayout.OrdinaryPath(path)) return false;
            if (kind != Modified) changes.Add(new(path, kind));
        }
        int position = 0;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (RetiredFiles > 0)
        {
            if (changes.Count <= RetiredFiles) return false;
            string old = changes[RetiredFiles].Path;
            if (!Direct(Root, old) || !names.Add(old)) return false;
            while (position < RetiredFiles)
            {
                var (path, kind) = changes[position++];
                if (Budget.Expired || kind != Removed || !Direct(old, path) ||
                    !names.Add(path)) return false;
            }
            if (changes[position++].Kind != Removed) return false;
        }
        if (changes.Count - position != Temporary!.Count + 2) return false;
        string folder = changes[position].Path;
        if (changes[position++].Kind != Added || !Direct(Root, folder) ||
            !names.Add(folder)) return false;
        var live = new Dictionary<UInt128, string>();
        foreach (var (expected, id) in Temporary)
        {
            var (path, kind) = changes[position++];
            if (Budget.Expired || kind != expected || !Direct(folder, path)) return false;
            if (kind is Added or RenamedTo)
            {
                if (!names.Add(path) || !live.TryAdd(id, path)) return false;
            }
            else if (!live.Remove(id, out string? name) || name != path) return false;
        }
        return live.Count == 0 && changes[position] == new PathChange(folder, Removed) &&
            !Budget.Expired;
    }
}
