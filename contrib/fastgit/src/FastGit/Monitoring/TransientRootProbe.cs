using static FastGit.JournalFence;

namespace FastGit;

internal sealed partial class ImportedDirectories
{
    // A capability probe can create and remove both an empty directory
    // and a directory link under a new top-level directory in one read.
    // The journal does not identify the link target. Never follow it.
    internal bool IsTransientRootProbe(ParentId root, ReadBudget budget = default)
    {
        UInt128 parent = root.Value, folder = root.FirstChild;
        // An unrelated deleted parent can prevent an import without
        // invalidating the complete journal used for this check.
        if (incompleteJournal || !root.Extended || !root.DeletedSubtree ||
            parent == 0 || folder == 0 || parent == folder) return false;

        Span<Entry> steps = stackalloc Entry[10];
        int count = 0;
        foreach (var entry in records)
        {
            if (budget.Expired) return false;
            if (entry.Parent != parent && entry.Parent != folder) continue;
            if (count == steps.Length) return false;
            steps[count++] = entry;
        }
        if (count != steps.Length) return false;
        UInt128 plain = steps[2].Child, link = steps[4].Child;
        if (plain == link || plain == parent || link == parent) return false;

        const uint reparse = 0x100000, removed = 0x80000200;
        const FileAttributes dir = FileAttributes.Directory, point = dir | FileAttributes.ReparsePoint;
        bool linkFirst = steps[7].Child == link;
        ReadOnlySpan<Entry> expected =
        [
            new(parent, folder, true, Create, dir),
            new(parent, folder, true, Create | Close, dir),
            new(folder, plain, true, Create, dir),
            new(folder, plain, true, Create | Close, dir),
            new(folder, link, true, Create, dir),
            new(folder, link, true, Create | reparse, point),
            new(folder, link, true, Create | reparse | Close, point),
            new(folder, linkFirst ? link : plain, true, removed, dir),
            new(folder, linkFirst ? plain : link, true, removed, dir),
            new(parent, folder, true, removed, dir)
        ];
        if (!steps.SequenceEqual(expected)) return false;

        // Check earlier uses as well. No child can have its own subtree,
        // cross a parent boundary or supply evidence for another lifetime.
        foreach (var entry in records)
        {
            if (budget.Expired || entry.Parent == plain || entry.Parent == link) return false;
            if (entry.Parent == parent || entry.Parent == folder) continue;
            if (entry.Child == folder || entry.Child == plain || entry.Child == link ||
                entry.Child == parent &&
                (entry.Attributes != dir || (entry.Reason & ~Close) != Basic)) return false;
        }
        return true;
    }
}

internal static class TransientRootProbe
{
    internal static readonly DeletedTree Tree =
        new("", 3, Created: 3, DirectCreated: 1) { TransientProbe = true };

    // Keep the removal and all concurrent writes for tracked entries,
    // directory views and outstanding fills, including a walk mid-probe.
    internal static bool Match(IReadOnlyList<DeletedTree> trees, List<PathChange> paths, FileEdits edits)
    {
        if (trees is not [var tree] || tree != Tree || edits.UnsafeDirectory ||
            edits.StructuralParents != null || edits.LinkParents != null)
            return false;
        return MatchPaths(paths);
    }

    internal static bool MatchBranch(IReadOnlyList<PathChange> paths, ReadBudget budget)
    {
        string? folder = null;
        foreach (var (path, kind) in paths)
        {
            if (budget.Expired) return false;
            if (path.Contains('/') || kind == ChangeKind.Modified) continue;
            if (folder == null) folder = path;
            else if (folder != path) return false;
        }
        if (folder == null) return false;
        List<PathChange> probe = [];
        foreach (var item in paths)
        {
            if (budget.Expired) return false;
            if (Branch(item.Path, 0).Equals(folder, StringComparison.OrdinalIgnoreCase))
                probe.Add(item);
        }
        return TransientRootProbe.MatchPaths(probe);
    }

    private static ReadOnlySpan<char> Branch(string path, int start)
    {
        int end = path.IndexOf('/', start);
        return end < 0 ? path : path.AsSpan(0, end);
    }

    private static bool MatchPaths(List<PathChange> paths)
    {
        int start = paths.FindIndex(item => item.Kind == ChangeKind.Added);
        if (start < 0) return false;
        string folder = paths[start].Path;
        if (folder.Contains('/')) return false;
        string? first = null, second = null;
        int step = 0;
        foreach (var (path, kind) in paths)
        {
            if (!RepositoryLayout.OrdinaryPath(path)) return false;
            if (kind == ChangeKind.Modified)
            {
                if (step is > 0 and < 6 && (path == folder || path == first || path == second))
                    continue;
                int slash = path.IndexOf('/');
                if (slash <= 0 || path.AsSpan(0, slash).Equals(folder, StringComparison.OrdinalIgnoreCase))
                    return false;
                continue;
            }
            if (kind != (step < 3 ? ChangeKind.Added : ChangeKind.Removed)) return false;
            switch (step++)
            {
                case 0 when path == folder: break;
                case 1 when DirectoryAncestry.Direct(folder, path):
                    first = path;
                    break;
                case 2 when DirectoryAncestry.Direct(folder, path) &&
                    !path.Equals(first, StringComparison.OrdinalIgnoreCase):
                    second = path;
                    break;
                case 3 or 4 when path == first:
                    first = null;
                    break;
                case 3 or 4 when path == second:
                    second = null;
                    break;
                case 5 when path == folder: break;
                default: return false;
            }
        }
        return step == 6;
    }
}
