using System.Text;

namespace FastGit;

internal sealed partial record TreeScan
{
    private string Root { get; init; } = "";
    private IReadOnlyList<string> Folders { get; init; } = [];

    // Bound each check-ignore input, including NULs. Charge a minimum
    // per name to also bound allocations for short names and empty trees.
    private sealed class PathBudget
    {
        private static readonly UTF8Encoding Utf8 = new(false, true);
        private int remaining = 4 * 1024 * 1024;
        public bool Exhausted => Volatile.Read(ref remaining) < 0;

        public bool Include(ReadOnlySpan<char> path)
        {
            if (Exhausted) return false;
            try
            {
                int cost = Math.Max(32, Utf8.GetByteCount(path) + 1);
                return Interlocked.Add(ref remaining, -cost) >= 0;
            }
            catch (EncoderFallbackException)
            {
                Interlocked.Exchange(ref remaining, -1);
                return false;
            }
        }
    }

    private static bool Special(ReadOnlySpan<char> name, FileAttributes flags)
    {
        const StringComparison ignoreCase = StringComparison.OrdinalIgnoreCase;
        return (flags & (FileAttributes.ReparsePoint | FileAttributes.Device))
            != 0 || name.IsEmpty || name[^1] is ' ' or '.' ||
            name.Equals(".git", ignoreCase) || name.Equals("git~1", ignoreCase);
    }

    private static bool CanDescend(ReadOnlySpan<char> name,
        FileAttributes flags) =>
        (flags & FileAttributes.Directory) != 0 && !Special(name, flags);

    // Folders contains only ordinary directories that have no index
    // entry or tracked descendant, including case-insensitive matches.
    // Test the directory itself before pruning any ignored leaves.
    public string[] IgnoredRoots(HashSet<string> visible) =>
        Folders.Where(path => !path.Contains('/') && !visible.Contains(path))
            .Take(IgnoredDirectories.Limit).ToArray();

    // Only Git can decide whether a file is ignored. A root can be
    // dropped if we saw its entire tree and Git ignored every leaf.
    public void PruneIgnoredDirectories(HashSet<string> scopes,
        Func<string[], HashSet<string>?> visible, CancellationToken stop = default)
    {
        if (Folders.Count == 0) return;
        var budget = new PathBudget();
        var complete = new List<(string Folder, List<string> Files)>();
        Parallel.ForEach(Folders, StatScan.Options(Root, stop), (folder, loop) =>
        {
            if (budget.Exhausted) loop.Stop();
            else if (scopes.Contains(folder))
            {
                try
                {
                    if (Leaves(folder, budget, stop) is { } files)
                        lock (complete) complete.Add((folder, files));
                }
                catch (Exception e) when (e is IOException or
                    UnauthorizedAccessException or NotSupportedException)
                {
                    // Let Git retry this subtree with its own diagnostics.
                }
            }
        });
        if (budget.Exhausted || complete.Count == 0) return;

        var paths = complete.SelectMany(x => x.Files).ToArray();
        Array.Sort(paths, GitPath.Compare);
        stop.ThrowIfCancellationRequested();
        HashSet<string>? kept = paths.Length == 0 ? [] : visible(paths);
        if (kept == null) return;
        foreach (var (folder, files) in complete)
            if (!files.Exists(kept.Contains)) scopes.Remove(folder);
    }

    private List<string>? Leaves(string folder, PathBudget budget, CancellationToken stop)
    {
        var start = new DirectoryInfo(Path.Combine(Root, folder));
        if (!CanDescend(start.Name, start.Attributes)) return null;
        var pending = new Stack<(string Path, DirectoryInfo Directory)>();
        pending.Push((folder, start));
        var files = new List<string>();
        while (pending.TryPop(out var parent))
        {
            stop.ThrowIfCancellationRequested();
            foreach (var item in parent.Directory.EnumerateFileSystemInfos())
            {
                stop.ThrowIfCancellationRequested();
                if (Special(item.Name, item.Attributes)) return null;
                string path = parent.Path + "/" + item.Name;
                if (!budget.Include(path)) return null;
                if (item is DirectoryInfo dir) pending.Push((path, dir));
                else files.Add(path);
            }
        }
        return files;
    }
}
