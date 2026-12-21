using static FastGit.ChangeKind;
using static FastGit.JournalFence;

namespace FastGit;

internal sealed partial record DirectoryRotation
{
    internal int RetiredFiles { get; init; }
    internal bool ExistingGuard { get; init; }

    // Both sides stay under Root. Match the lock's file rename, both
    // halves of the exchange and the final release in journal order.
    private bool MatchSiblings(List<PathChange> paths, bool guardOnly = false)
    {
        const StringComparison fold = StringComparison.OrdinalIgnoreCase;
        var changes = new List<PathChange>();
        foreach (var item in paths)
        {
            string path = item.Path;
            if (!CheckScope(path, item.Kind, out bool inside)) return false;
            if (!inside) continue;
            if (!RepositoryLayout.OrdinaryPath(path) ||
                path.Equals(Current, fold) && path != Current) return false;
            if (item.Kind != Modified) changes.Add(item);
        }

        int position = 0;
        string? Take(string parent, ChangeKind kind)
        {
            if (position == changes.Count || Budget.Expired) return null;
            var item = changes[position++];
            return item.Kind == kind && Direct(parent, item.Path) ? item.Path : null;
        }

        string? guard = null, owner = null;
        if (!ExistingGuard)
        {
            guard = Take(Root, Added);
            if (guard == null || Take(guard, Added) is not { } temp ||
                Take(guard, RenamedFrom) != temp ||
                (owner = Take(guard, RenamedTo)) == null || owner.Equals(temp, fold)) return false;
            if (guardOnly)
                return Take(Root, RenamedFrom) == guard &&
                    Take(Root, RenamedTo) is { } released && !released.Equals(guard, fold) &&
                    Take(released, Removed) == released + owner[guard.Length..] &&
                    Take(Root, Removed) == released && position == changes.Count && !Budget.Expired;
        }
        else if (guardOnly) return false;
        if (Take(Root, Added) is not { } stage) return false;

        var installed = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < Files.Count; i++)
            if (Take(stage, Added) is not { } file ||
                !installed.Add(Current + file[stage.Length..])) return false;
        if (!installed.SetEquals(Files) || Take(Root, RenamedFrom) != Current ||
            Take(Root, RenamedTo) is not { } old || Take(Root, RenamedFrom) != stage ||
            Take(Root, RenamedTo) != Current) return false;

        var removed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < RetiredFiles; i++)
            if (Take(old, Removed) is not { } gone || !removed.Add(gone)) return false;
        if (Take(Root, Removed) != old || Take(Root, RenamedFrom) is not { } locked ||
            guard != null && locked != guard ||
            Take(Root, RenamedTo) is not { } release ||
            Take(release, Removed) is not { } leaf ||
            owner != null && leaf != release + owner[locked.Length..] ||
            Take(Root, Removed) != release || position != changes.Count) return false;

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { Current, stage, old, locked, release };
        return names.Count == 5 && !Budget.Expired;
    }
}

internal sealed partial class ImportedDirectories
{
    // A complete same-parent publication leaves one new directory alive.
    // The old one and the guard each leave through an in-place rename.
    internal DirectoryRotation? TrySiblingRotation(string root, UInt128 id, ReadBudget budget,
        Func<FileWrite, bool, string?> resolveChild, Func<IReadOnlySet<UInt128>, bool> confirm,
        IReadOnlySet<UInt128>? nested = null)
    {
        const FileAttributes dir = FileAttributes.Directory, file = FileAttributes.Archive;
        const uint deleted = 0x80000200;
        if (incompleteJournal || id == 0 || budget.Expired ||
            !RepositoryLayout.OrdinaryPath(root) ||
            !ReadBudget.CanGrow((long)records.Count * 160)) return null;

        var members = new HashSet<UInt128> { id };
        if (!CollectMembers(members, budget)) return null;
        var local = new List<Entry>();
        int first = -1, last = -1;
        if (nested != null && members.Overlaps(nested)) return null;
        foreach (var entry in records)
        {
            if (budget.Expired) return null;
            if (nested?.Contains(entry.Parent) == true)
            {
                if (first < 0) first = local.Count;
                last = local.Count;
            }
            if (members.Contains(entry.Parent)) local.Add(entry);
            else if (members.Contains(entry.Child)) return null;
        }

        int position = 0;
        var seen = new HashSet<UInt128> { id };
        UInt128 Next() => position < local.Count ? local[position].Child : 0;
        bool Take(UInt128 parent, UInt128 child, uint reason, FileAttributes attributes) =>
            !budget.Expired && position < local.Count &&
            local[position++] == new Entry(parent, child, true, reason, attributes);
        bool DirectoryCreated(UInt128 child) =>
            seen.Add(child) && Take(id, child, Create, dir) && Take(id, child, Create | Close, dir);
        bool Rename(UInt128 parent, UInt128 child, FileAttributes attributes) =>
            Take(parent, child, OldName, attributes) && Take(parent, child, NewName, attributes) &&
            Take(parent, child, NewName | Close, attributes);

        // Writers may overlap. Each regular file must be newly created
        // and closed under its original parent before either name moves.
        bool FilesCreated(UInt128 parent, List<UInt128> created)
        {
            var open = new HashSet<UInt128>();
            while (position < local.Count && local[position].Parent == parent &&
                local[position].Reason != OldName)
            {
                var entry = local[position++];
                uint reason = entry.Reason;
                if (budget.Expired || !RotationFile(entry.Attributes, reason) || (reason & Create) == 0 ||
                    (reason & ~(Create | Data | Basic | Close)) != 0) return false;
                if (reason == Create)
                {
                    if (!seen.Add(entry.Child)) return false;
                    open.Add(entry.Child);
                    created.Add(entry.Child);
                }
                else if (!open.Contains(entry.Child)) return false;
                if ((reason & Close) != 0) open.Remove(entry.Child);
            }
            return open.Count == 0 && created.Count != 0;
        }

        bool Lock(UInt128 child, List<UInt128> owner) =>
            DirectoryCreated(child) && FilesCreated(child, owner) && owner.Count == 1 &&
            Rename(child, owner[0], file);
        bool Release(UInt128 child, UInt128 owner) =>
            Rename(id, child, dir) && Take(child, owner, deleted, file) &&
            Take(id, child, deleted, dir);

        if (nested != null)
        {
            UInt128 outer = Next();
            var owner = new List<UInt128>();
            if (!Lock(outer, owner) || first != position || last != position ||
                !Release(outer, owner[0])) return null;
            if (position == local.Count)
                return !budget.Expired && confirm(members)
                    ? new(root, root, "", 0)
                        { Steps = [], Budget = budget, Files = new HashSet<string>() }
                    : null;
        }
        // The lock may have been acquired before this read. In that
        // case it is an existing tree and must be retired in full. Never
        // complete a partial acquisition with the later release.
        UInt128 guard = 0, ownerId = 0;
        UInt128 current = Next();
        var installed = new List<UInt128>();
        if (!DirectoryCreated(current) || !FilesCreated(current, installed)) return null;
        if (position < local.Count && local[position].Parent == current)
        {
            if (installed.Count != 1 || !Rename(current, installed[0], file)) return null;
            guard = current;
            ownerId = installed[0];
            current = Next();
            installed.Clear();
            if (!DirectoryCreated(current) || !FilesCreated(current, installed)) return null;
        }
        else if (nested != null) return null;
        UInt128 old = Next();
        if (!seen.Add(old) || !Rename(id, old, dir) || !Rename(id, current, dir)) return null;
        int retired = 0;
        while (position < local.Count && local[position].Parent == old)
        {
            UInt128 child = Next();
            if (!seen.Add(child) || !Take(old, child, deleted, file)) return null;
            retired++;
        }
        if (retired == 0 || !Take(id, old, deleted, dir)) return null;
        bool existingGuard = guard == 0;
        if (existingGuard)
        {
            if (local.Count - position != 5) return null;
            guard = Next();
            ownerId = local[position + 3].Child;
            if (!seen.Add(guard) || !seen.Add(ownerId)) return null;
        }
        if (!Release(guard, ownerId) ||
            position != local.Count || budget.Expired ||
            resolveChild(new(root, current, id, true), true) is not { } live ||
            !DirectoryRotation.Direct(root, live)) return null;
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var child in installed)
        {
            if (budget.Expired || resolveChild(new(live, child, current, true), false)
                is not { } path || !DirectoryRotation.Direct(live, path) || !files.Add(path))
                return null;
        }
        return !budget.Expired && confirm(members) && !budget.Expired
            ? new(root, root, live, 1)
                { Steps = [], Budget = budget, Files = files, RetiredFiles = retired,
                    ExistingGuard = existingGuard }
            : null;
    }
}
