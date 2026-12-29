using System.Runtime.CompilerServices;
using static FastGit.JournalFence;

namespace FastGit;

// Moving an initialized directory into a watch reports its name, but
// not the individual writes made before the move. The volume journal
// still reports those parents at their new locations. This evidence is
// only good for one continuous read and one verified destination tree.
internal sealed partial class ImportedDirectories
{
    private const int UntimedChildren = 256;
    private const uint Data = 0x7, Create = 0x100, Basic = 0x8000;
    private const uint OldName = 0x1000, NewName = 0x2000, Close = 0x80000000;
    private const FileAttributes Special =
        FileAttributes.ReparsePoint | FileAttributes.Device;

    private readonly record struct Entry(UInt128 Parent, UInt128 Child,
        bool Extended, uint Reason, FileAttributes Attributes);
    private readonly List<Entry> records = [];
    private readonly Dictionary<(UInt128, bool), string?> locations = [];
    private Dictionary<(UInt128, bool), string?>? collapsed;
    private IReadOnlyDictionary<(UInt128, bool), DirectoryLocations.Removal>? removedNames;
    private DirectoryLocations.Departure? rootMove;
    private JournalFence? source;
    private Watermark start;
    private ReadBudget readBudget;
    private long batch;
    private int lateCloses, terminals;
    private DeferredDeletes? terminalHistory;
    private bool rejected, invalidJournal;
    private int verifiedRecords = -1;
    private Dictionary<UInt128, string>? unlinkParents;
    private bool incompleteJournal => invalidJournal || terminals != 0;
    private bool CanVerifyBoundaries => !invalidJournal && (terminals == 0 || verifiedRecords == records.Count);
    internal bool HasScopedUnlinks => unlinkParents != null && CanVerifyBoundaries;

    internal void Begin()
    {
        source = null;
        LateWriteFailure = null;
        BoundaryFailure = null;
        lateCloses = terminals = 0;
        terminalHistory = null;
        rejected = invalidJournal = false;
        verifiedRecords = -1;
        lateTerminalRecords = -1;
        unlinkParents = null;
        transients = null;
        records.Clear();
        locations.Clear();
        collapsed?.Clear();
        removedNames = null;
        rootMove = null;
    }

    internal void RejectIncompleteJournal() => invalidJournal = true;

    // The ordinary import and replacement proofs need every record.
    // Only a physical move proof may use a separate, complete history
    // for the parentless closes omitted from records.
    internal void RecordTerminal(DeferredDeletes history)
    {
        if (terminals == 0) terminalHistory = history;
        else if (terminalHistory != history) invalidJournal = true;
        terminals++;
        verifiedRecords = -1;
    }

    internal bool VerifyTerminals(DeferredDeletes deletes, long from,
        HashSet<string>? linkParents = null, ReadBudget budget = default)
    {
        verifiedRecords = -1;
        unlinkParents = null;
        if (invalidJournal || terminalHistory != deletes || terminals != deletes.Count) return false;
        if (rejected)
        {
            // A folded exterior tree excludes ordinary imports. Keep it
            // for the independent physical and suffix checks below.
            if (linkParents == null || collapsed == null) return false;
            foreach (var name in collapsed.Values)
                if (budget.Expired || name != null) return false;
        }
        if (linkParents == null)
        {
            if (!deletes.IndependentCloses(from)) return false;
        }
        else
        {
            // Bind both views of the same interval. A terminal history
            // can explain exactly one LINK from its own parent. Require
            // every link (even outside the watch) and every local parent
            // to be accounted for before combining it with a move.
            if (deletes.CurrentUnlinks(from, budget) is not { } pending || linkParents.Count > pending.Count ||
                deletes.ScopedParents is not { } scoped) return false;
            var missing = new HashSet<string>(linkParents, StringComparer.Ordinal);
            var owners = new Dictionary<UInt128, string>();
            foreach (var row in records)
            {
                if (budget.Expired || pending.ContainsKey(row.Parent) ||
                    pending.TryGetValue(row.Child, out var parent) && parent != row.Parent) return false;
                if ((row.Reason & HardLink) == 0) continue;
                if (row.Reason != ClosedLink || row.Attributes != FileAttributes.Archive ||
                    !pending.Remove(row.Child, out var owner) || owner != row.Parent ||
                    !locations.TryGetValue((owner, true), out var name) || name == null ||
                    !scoped.TryGetValue(name, out var exact) || name != exact ||
                    owners.TryAdd(owner, name) && !missing.Remove(name)) return false;
            }
            if (pending.Count != 0 || missing.Count != 0) return false;
            unlinkParents = owners;
        }
        verifiedRecords = records.Count;
        return true;
    }

    internal void Record(ParentId parent, UInt128 child, uint reason,
        FileAttributes attributes, uint source = 0)
    {
        if (rejected || source != 0 || !parent.Extended) invalidJournal = true;
        if (rejected) return;
        // Keep the complete evidence or reject it. Check memory only when
        // the backing array needs to grow.
        if (parent.Value == 0 || child == 0 || child == parent.Value ||
            records.Count == records.Capacity &&
            !ReadBudget.CanGrow(
                (long)records.Count * 2 * Unsafe.SizeOf<Entry>()))
        {
            rejected = invalidJournal = true;
            return;
        }
        if (MayNeedName(reason, attributes)) lateCloses++;
        records.Add(new(parent.Value, child, parent.Extended,
            reason, attributes));
    }

    // Never collect names outside the worktree. An old name must come
    // from a successfully resolved exterior parent, not a vanished ID.
    internal void Locate(ParentId id, string? name)
    {
        if (rejected && invalidJournal) return;
        // An import cannot use a folded subtree. Keep the other physical
        // parents for checks that independently account for the deletion.
        if (id.DeletedSubtree)
        {
            rejected = true;
            if (locations.ContainsKey(id.Key) || !(collapsed ??= []).TryAdd(id.Key, name))
                invalidJournal = true;
        }
        else if (collapsed?.ContainsKey(id.Key) == true || !locations.TryAdd(id.Key, name))
            rejected = invalidJournal = true;
    }

    internal void Complete(JournalFence journal, ReadBudget budget, Watermark start,
        DirectoryLocations history)
    {
        source = journal;
        batch = journal.Batch;
        readBudget = budget;
        this.start = start;
        rootMove = history.RootMove;
        if (collapsed?.ContainsValue("") == true) removedNames = history.TakeRemovedNames();
    }

    // Neither endpoint of a closed exterior link change may appear in
    // local evidence, including already matched names and Git metadata.
    internal bool OnlyExternalLinks()
    {
        const uint link = 0x10000;
        if (rejected || incompleteJournal ||
            !ReadBudget.CanGrow((long)records.Count * 128)) return false;
        var outside = new HashSet<UInt128>();
        foreach (var entry in records)
        {
            if ((entry.Reason & link) == 0) continue;
            if (entry.Reason != (link | Close) ||
                entry.Attributes != FileAttributes.Archive ||
                !locations.TryGetValue((entry.Parent, true), out var parent) ||
                parent != null || locations.ContainsKey((entry.Child, true))) return false;
            outside.Add(entry.Parent);
            outside.Add(entry.Child);
        }
        if (outside.Count == 0) return false;
        foreach (var entry in records)
            if (outside.Contains(entry.Child) &&
                (!locations.TryGetValue((entry.Parent, true), out var parent) || parent != null))
                return false;
        return true;
    }

    // ReFS can report a link change after a closed append, then delete
    // the containing directory without reporting a final file deletion.
    // Find the file first so an earlier use of either ID is also a veto.
    internal bool IsRootLinkChange(ParentId root, ReadBudget budget = default)
    {
        const uint link = 0x10000;
        UInt128 directory = root.FirstChild, file = 0;
        if (rejected || incompleteJournal || !root.Extended || !root.DeletedSubtree ||
            root.Value == 0 || directory == 0 || root.Value == directory) return false;
        foreach (var entry in records)
        {
            if (budget.Expired) return false;
            if ((entry.Reason & link) == 0) continue;
            if (file != 0 || entry.Parent != directory || entry.Child == root.Value)
                return false;
            file = entry.Child;
        }
        if (file == 0) return false;

        ReadOnlySpan<uint> append = [2, 2 | Close, link | Close];
        int step = 0;
        foreach (var entry in records)
        {
            if (budget.Expired || entry.Parent == file) return false;
            if (entry.Parent == directory || entry.Child == file)
            {
                if (entry.Parent != directory || entry.Child != file ||
                    entry.Attributes != FileAttributes.Archive ||
                    step >= append.Length || entry.Reason != append[step]) return false;
                step++;
            }
            else if (entry.Parent == root.Value || entry.Child == directory)
            {
                if (entry.Parent != root.Value || entry.Child != directory ||
                    entry.Attributes != FileAttributes.Directory ||
                    step != append.Length || entry.Reason != 0x80000200) return false;
                step++;
            }
            else if (entry.Child == root.Value &&
                (entry.Attributes != FileAttributes.Directory ||
                 (entry.Reason & ~Close) != Basic)) return false;
        }
        return step == append.Length + 1;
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

        if (source != journal || batch != journal.Batch ||
            !journal.CanCheckImport(this) || !journal.Watches(root)) return false;
        readBudget.Extend(busy: true);
        return Matches(paths, unmatched, SameDirectory, journal.ResolveChild,
            readBudget);
    }

    private static bool Inside(string root, string path) =>
        path.StartsWith(root, StringComparison.Ordinal) &&
        (path.Length == root.Length || path[root.Length] == '/') &&
        RepositoryLayout.OrdinaryPath(path);

    // A second parent outside the imported tree is unsafe even if the
    // watch has already consumed a matching notification for it.
    private HashSet<string>? LocalParents(string root)
    {
        var parents = new HashSet<string>(StringComparer.Ordinal);
        foreach (var parent in locations.Values)
            if (parent != null && (!Inside(root, parent) || !parents.Add(parent)))
                return null;
        return parents;
    }

    private static bool Below(string path, HashSet<string> roots,
        HashSet<string>? known = null)
    {
        var names = roots.GetAlternateLookup<ReadOnlySpan<char>>();
        ReadOnlySpan<char> part = path;
        while (true)
        {
            int end = part.LastIndexOf('/');
            if (end < 1) return false;
            if (names.Contains(part[..end]) && (known == null ||
                !known.GetAlternateLookup<ReadOnlySpan<char>>().Contains(part)))
                return true;
            part = part[..end];
        }
    }

    // This only schedules a full read. That read must still match the
    // watch and verify every physical identity, including the root.
    internal bool NeedsFullRead(ReadBudget budget)
    {
        if (rejected || !TryCollect(out var moved, out var children) ||
            budget.CanProbeImport(children.Count)) return false;
        string first = moved.First().Parent;
        int slash = first.IndexOf('/');
        var parents = LocalParents(slash < 0 ? first : first[..slash]);
        if (parents == null) return false;

        // A write in a known sibling is unrelated. Only infer a possible
        // ancestor when a deeper write did not expose the moved ID.
        var direct = new HashSet<(UInt128, bool)>();
        var unresolved = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in moved)
        {
            var id = (item.Child, item.Extended);
            if (!locations.TryGetValue(id, out var name))
                unresolved.Add(item.Parent);
            else
            {
                if (name == null || name.LastIndexOf('/') != item.Parent.Length ||
                    !name.StartsWith(item.Parent, StringComparison.Ordinal)) return false;
                direct.Add(id);
            }
        }
        foreach (var child in children.Keys)
            if (direct.Contains((child.ParentId, child.Extended)) ||
                unresolved.Count != 0 && Below(child.Parent, unresolved, parents))
                return true;
        return false;
    }

    private bool TryCollect(out HashSet<FileWrite> moved,
        out Dictionary<FileWrite, bool> children)
    {
        var outside = new HashSet<(UInt128, bool)>();
        var unavailable = new HashSet<(UInt128, bool)>();
        moved = [];
        children = [];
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
                    unavailable.Add(id);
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
                if (reason == Close) return false;
                children.Add(child, directory);
            }
        }
        if (moved.Count == 0) return false;
        // A single-link identity cannot belong to two local parents
        // or have a conflicting record outside the worktree.
        foreach (var child in children.Keys)
            if (!unavailable.Add((child.Child, child.Extended))) return false;
        return true;
    }

    internal bool Matches(List<PathChange> paths, HashSet<string> unmatched,
        Func<string, bool> verifyRoot,
        Func<FileWrite, bool, string?> resolveChild,
        ReadBudget budget = default)
    {
        // A matched sibling is not proof of an import. Keep the legacy
        // NTFS V2 path, but require a complete capture for ReFS moves.
        if (rejected || paths.Count == 0 || incompleteJournal && source?.VolumeFormat != "NTFS")
            return false;
        string? first = unmatched.FirstOrDefault() ?? paths.Find(p => p.Kind == ChangeKind.Added).Path;
        if (first == null) return false;
        int slash = first.IndexOf('/');
        if (slash < 1 || !RepositoryLayout.OrdinaryPath(first)) return false;
        string root = first[..slash];
        if (!verifyRoot(root)) return false;
        var missing = LocalParents(root);
        if (missing == null) return false;
        var added = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in paths)
        {
            if (!Inside(root, item.Path)) return false;
            if (item.Kind == ChangeKind.Added)
            {
                if (item.Path == root || !added.Add(item.Path)) return false;
            }
            else if (item.Kind != ChangeKind.Modified) return false;
            int end = item.Path.LastIndexOf('/');
            if (end > 0) missing.Remove(item.Path[..end]);
        }
        if (added.Count == 0 || !missing.SetEquals(unmatched) ||
            !TryCollect(out var moved, out var children)) return false;

        // Preserve small batches on slow volumes. Additional physical ID
        // lookups share the drain's deadline, including the final check.
        bool timed = children.Count > UntimedChildren;
        if (timed) budget = budget.ForImport(children.Count);
        var imports = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (child, directory) in children)
        {
            if (timed && budget.Expired) return false;
            // Verify every file ID, including writes under matched
            // parents. A pre-existing hard link needs no link event.
            string? path = resolveChild(child, directory);
            if (path == null || !Inside(root, path)) return false;
            if (!moved.Contains(child)) continue;
            if (!added.Contains(path)) return false;
            imports.Add(path);
        }
        foreach (string parent in missing)
            if (!imports.Contains(parent) && !Below(parent, imports)) return false;
        return verifyRoot(root) && (!timed || !budget.Expired);
    }
}
