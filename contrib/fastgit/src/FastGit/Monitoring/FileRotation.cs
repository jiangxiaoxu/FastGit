using static FastGit.ChangeKind;
using static FastGit.JournalFence;

namespace FastGit;

internal sealed partial class ImportedDirectories
{
    private const uint ClosedCreation = 0x80000102;

    // A set of open files can rotate together. Each archived name must
    // survive with its original ID. A new file must take each vacated
    // name, and only that ID can rotate from the same name next time.
    private static bool CheckFileRotation(string parent, UInt128 id, List<Entry> local,
        List<PathChange> changes, HashSet<string> modified, HashSet<UInt128> members, ReadBudget budget,
        Func<FileWrite, string?> resolve, Func<UInt128, bool> gone)
    {
        var rows = new ReplacementRows(local, budget);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var active = new List<(string Path, UInt128 Child)>();
        int n = 0;
        bool TakeDeletions()
        {
            while (rows.Next.Reason == ClosedDelete)
            {
                UInt128 child = rows.Next.Child;
                if (n == changes.Count || changes[n++] is not { Kind: Removed } removed ||
                    !names.Add(removed.Path) || !members.Add(child) ||
                    !rows.Take(id, child, ClosedDelete) || !gone(child)) return false;
            }
            return true;
        }

        if (!TakeDeletions()) return false;
        do
        {
            bool first = active.Count == 0;
            int moved = 0;
            while (rows.Next.Reason == OldName)
            {
                UInt128 child = rows.Next.Child;
                if (n + 1 >= changes.Count || changes[n++] is not { Kind: RenamedFrom } from ||
                    changes[n++] is not { Kind: RenamedTo } to || !rows.Rename(id, id, child))
                    return false;
                if (first)
                {
                    if (!members.Add(child) || !names.Add(from.Path)) return false;
                    active.Add((from.Path, child));
                }
                else if (moved >= active.Count || active[moved] != (from.Path, child)) return false;
                if (!names.Add(to.Path) || budget.Expired ||
                    resolve(new(parent, child, id, true)) != to.Path) return false;
                modified.Remove(to.Path);
                moved++;
            }
            if (moved == 0 || moved != active.Count) return false;
            for (int i = 0; i < active.Count; i++)
            {
                string path = active[i].Path;
                UInt128 child = rows.Next.Child;
                if (n == changes.Count || changes[n++] != new PathChange(path, Added) ||
                    !members.Add(child) || !rows.Take(id, child, Create)) return false;
                active[i] = (path, child);
                modified.Remove(path);
            }

            // Expirations can interleave with individual writes and
            // closes. They cannot consume any of the rotating IDs.
            foreach (var file in active)
                if (!TakeDeletions() || !rows.Take(id, file.Child, 0x102)) return false;
            foreach (var file in active)
                if (!TakeDeletions() || !rows.Take(id, file.Child, ClosedCreation)) return false;
            if (!TakeDeletions()) return false;
        } while (rows.Next.Reason == OldName);

        if (!rows.Complete || n != changes.Count || modified.Count != 0) return false;
        foreach (var (path, child) in active)
            if (budget.Expired || resolve(new(parent, child, id, true)) != path) return false;
        return true;
    }
}
