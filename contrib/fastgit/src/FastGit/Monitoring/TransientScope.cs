using static FastGit.JournalFence;

namespace FastGit;

internal sealed unsafe partial class JournalFence
{
    // A local transient needs the same physical and suffix proof as a
    // folded deletion, including both ends of every file transfer.
    internal sealed class TransientScope(Func<UInt128, bool> gone)
    {
        internal readonly Dictionary<UInt128, string> Parents = [];
        internal readonly HashSet<UInt128> Gone = [];

        internal bool ConfirmGone(UInt128 id) => gone(id) && Gone.Add(id);

        internal bool TryScope(string root, string path, UInt128 id)
        {
            if (path.Length <= root.Length + 1 || path[root.Length] != '\\' ||
                !path.StartsWith(root, StringComparison.Ordinal)) return false;
            string name = path[(root.Length + 1)..].Replace('\\', '/');
            return RepositoryLayout.OrdinaryPath(name) && Parents.TryAdd(id, name);
        }
    }
}

internal sealed partial class ImportedDirectories
{
    private TransientScope? transients;

    // Only a forced boundary check may use this projection. The journal
    // already withdrew each affected file ID. Leave the original watch
    // events intact, along with every unrelated entry, even a sibling.
    internal bool PrepareTransients(TransientScope scope, ReadBudget budget)
    {
        if (incompleteJournal || transients != null ||
            scope.Parents.Count == 0 || scope.Gone.Count == 0) return false;
        foreach (var (id, name) in scope.Parents)
            if (budget.Expired || (locations.GetValueOrDefault((id, true)) ??
                collapsed?.GetValueOrDefault((id, true))) != name) return false;
        foreach (var entry in records)
        {
            if (budget.Expired) return false;
            if (scope.Gone.Contains(entry.Child)) continue;
            if (scope.Gone.Contains(entry.Parent) || (entry.Reason & HardLink) != 0 ||
                (entry.Attributes & FileAttributes.Directory) != 0 &&
                (entry.Reason & (OldName | NewName | 0x800 | 0x100000)) != 0) return false;
        }
        records.RemoveAll(entry => scope.Gone.Contains(entry.Child));
        transients = scope;
        return true;
    }

    private bool AddTransientRoots(Dictionary<UInt128, string> roots)
    {
        if (transients == null) return true;
        foreach (var (id, name) in transients.Parents)
            if (!roots.TryAdd(id, name) && roots[id] != name) return false;
        return true;
    }

    private void AddTransientMembers(HashSet<UInt128> members)
    {
        if (transients != null) members.UnionWith(transients.Gone);
    }
}
