using static FastGit.JournalFence;

namespace FastGit;

// Moving an initialized directory into a watch reports its name, but
// not the individual writes made before the move. The volume journal
// still reports those parents at their new locations. This evidence is
// only good for one continuous read and one verified destination tree.
internal sealed class ImportedDirectories
{
    internal const int RecordLimit = 4096;
    internal const int ChildLimit = 256;
    private const uint Data = 0x7, Create = 0x100, Basic = 0x8000;
    private const uint OldName = 0x1000, NewName = 0x2000, Close = 0x80000000;
    private const FileAttributes Special =
        FileAttributes.ReparsePoint | FileAttributes.Device;

    private readonly record struct Entry(UInt128 Parent, UInt128 Child,
        bool Extended, uint Reason, FileAttributes Attributes);
    private readonly List<Entry> records = [];
    private readonly Dictionary<(UInt128, bool), string?> locations = [];
    private JournalFence? source;
    private long batch;
    private bool rejected;

    internal void Begin()
    {
        source = null;
        rejected = false;
        records.Clear();
        locations.Clear();
    }

    internal void Record(ParentId parent, UInt128 child, uint reason,
        FileAttributes attributes)
    {
        if (rejected) return;
        if (records.Count >= RecordLimit || parent.Value == 0 ||
            child == 0 || child == parent.Value)
        {
            rejected = true;
            return;
        }
        records.Add(new(parent.Value, child, parent.Extended,
            reason, attributes));
    }

    // Never collect names outside the worktree. An old name must come
    // from a successfully resolved exterior parent, not a vanished ID.
    internal void Locate(ParentId id, string? name)
    {
        if (rejected) return;
        if (id.DeletedSubtree ||
            !locations.TryAdd((id.Value, id.Extended), name))
            rejected = true;
    }

    internal void Complete(JournalFence journal)
    {
        source = journal;
        batch = journal.Batch;
    }

    public bool CanRelist(JournalFence journal, string root,
        List<PathChange> paths, HashSet<string> unmatched)
    {
        FileIdentity? original = null;
        bool SameDirectory(string name)
        {
            if (FileIdentity.At(Path.Combine(root, name)) is not { } id)
                return false;
            original ??= id;
            return original == id;
        }

        return source == journal && batch == journal.Batch &&
            !journal.LinksChanged && journal.Watches(root) &&
            Matches(paths, unmatched, SameDirectory, journal.ResolveChild);
    }

    internal bool Matches(List<PathChange> paths, HashSet<string> unmatched,
        Func<string, bool> verifyRoot,
        Func<FileWrite, bool, string?> resolveChild)
    {
        if (rejected || unmatched.Count is 0 or > ChildLimit ||
            paths.Count is 0 or > ChildLimit) return false;
        string first = unmatched.First();
        int slash = first.IndexOf('/');
        if (slash < 1 || !RepositoryLayout.OrdinaryPath(first)) return false;
        string root = first[..slash];
        if (!verifyRoot(root)) return false;
        string prefix = root + "/";
        bool Inside(string path) => (path == root ||
            path.StartsWith(prefix, StringComparison.Ordinal)) &&
            RepositoryLayout.OrdinaryPath(path);

        // Reconstruct the original (case-sensitive) match. A second
        // parent outside the imported tree is unsafe even if the watch
        // has already consumed a matching notification for it.
        var missing = new HashSet<string>(StringComparer.Ordinal);
        foreach (var parent in locations.Values)
            if (parent != null && (!Inside(parent) || !missing.Add(parent)))
                return false;
        var added = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in paths)
        {
            if (!Inside(item.Path)) return false;
            if (item.Kind == ChangeKind.Added)
            {
                if (item.Path == root || !added.Add(item.Path)) return false;
            }
            else if (item.Kind != ChangeKind.Modified) return false;
            int end = item.Path.LastIndexOf('/');
            if (end > 0) missing.Remove(item.Path[..end]);
        }
        if (added.Count == 0 || !missing.SetEquals(unmatched)) return false;

        var outside = new HashSet<(UInt128, bool)>();
        var unsafeOutside = new HashSet<(UInt128, bool)>();
        var moved = new HashSet<FileWrite>();
        var children = new Dictionary<FileWrite, bool>();
        foreach (var entry in records)
        {
            if (!locations.TryGetValue((entry.Parent, entry.Extended),
                out string? parent)) return false;
            bool directory =
                (entry.Attributes & FileAttributes.Directory) != 0;
            uint reason = entry.Reason;
            var id = (entry.Child, entry.Extended);
            if (parent == null)
            {
                // A moved directory's own earlier records still name
                // the exterior parent. Keep vetoes for that same ID.
                if (!directory || (entry.Attributes & Special) != 0 ||
                    reason == 0 ||
                    (reason & ~(Create | Basic | OldName | Close)) != 0)
                    unsafeOutside.Add(id);
                else if (reason == OldName || reason == (OldName | Close))
                    outside.Add(id);
                continue;
            }
            // A veto survives all later CREATE, CLOSE and rename records.
            // Do not infer safety from the parent's aggregate flags.
            uint allowed = Create | Basic | Close |
                (directory ? NewName : Data);
            if (reason == 0 || (reason & ~allowed) != 0 ||
                (entry.Attributes & Special) != 0) return false;
            var child = new FileWrite(parent, entry.Child, entry.Parent,
                entry.Extended);
            if ((reason & NewName) != 0)
            {
                if (!outside.Contains(id)) return false;
                moved.Add(child);
            }
            if (children.TryGetValue(child, out bool prior))
            {
                if (prior != directory) return false;
            }
            else
            {
                if (reason == Close || children.Count == ChildLimit)
                    return false;
                children.Add(child, directory);
            }
        }
        if (moved.Count == 0) return false;

        var imports = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (child, directory) in children)
        {
            // Verify every file ID, including writes under matched
            // parents. A pre-existing hard link needs no link event.
            if (unsafeOutside.Contains((child.Child, child.Extended)))
                return false;
            string? path = resolveChild(child, directory);
            if (path == null || !Inside(path)) return false;
            if (!moved.Contains(child)) continue;
            if (!added.Contains(path)) return false;
            imports.Add(path);
        }
        var names = imports.GetAlternateLookup<ReadOnlySpan<char>>();
        foreach (string parent in missing)
        {
            ReadOnlySpan<char> path = parent;
            while (!names.Contains(path))
            {
                int end = path.LastIndexOf('/');
                if (end < 1) return false;
                path = path[..end];
            }
        }
        return verifyRoot(root);
    }
}
