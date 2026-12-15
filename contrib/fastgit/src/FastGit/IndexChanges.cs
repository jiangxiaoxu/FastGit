namespace FastGit;

internal sealed partial class Repository
{
    // Keep the continuous worktree observation across published indexes.
    // No caller supplies the staged objects or a list of "clean" paths.
    private bool Advance(Changes changes)
    {
        if (index == null || changes.Paths.Count > 8192) return false;
        if (records.Count == 0 && !changes.Index && !changes.Refs)
            return false;

        HashSet<string>? delta = new(StringComparer.Ordinal);
        GitIndex next = index;
        if (changes.Index)
        {
            if (prefetched is { } prepared &&
                FileIdentity.At(layout.IndexPath) == prepared.Identity)
            {
                next = prepared.Index;
                delta = prepared.Delta;
            }
            else next = index.ReadChanged(layout.IndexPath, out delta, spare);
            prefetched = null;
        }
        // An index-only client has no worktree snapshot to reconcile.
        // Keep the table current without starting a status or filter.
        if (records.Count == 0)
        {
            // A formatted diff can already have populated the ID table.
            if (changes.Index || changes.Paths.Count != 0)
                watch!.Tracked = null;
            if (changes.Index)
            {
                spare = index;
                index = next;
                listings.Clear();
                untracked = null;
                indexTransitions++;
            }
            files = null;
            refresh = null;
            observedAt = null;
            scopedStatus = false;
            generation++;
            return true;
        }
        if (delta == null || !index.CanScopeStatus ||
            !next.CanScopeStatus) return false;
        var current = new WorktreeFiles(layout, next, git, watch!);
        long previous = new DateTimeOffset(changes.PreviousIndex.Modified)
            .ToUnixTimeSeconds();
        if (changes.Index)
        {
            // A different index timestamp can move unchanged entries
            // across Git's racy boundary, including after an index copy.
            foreach (ref readonly var e in next.Entries.AsSpan())
            {
                if ((e.MTimeSeconds >= previous) !=
                    current.IsRacy(e.MTimeSeconds))
                {
                    delta.Add(e.Path);
                    if (delta.Count > 512) return false;
                }
            }
        }

        var paths = new HashSet<string>(StringComparer.Ordinal);
        var scopes = new HashSet<string>(StringComparer.Ordinal);
        UntrackedPaths? after = null;
        bool moved = false;
        foreach (string path in
            delta.Concat(changes.Paths.Select(x => x.Path)))
        {
            if (IsRule(path)) return false;

            // An unmerged name remains tracked through its stages.
            // Only Git interprets the stages and conflict status.
            bool oldFile = Files.TryFind(path, out _, includeUnmerged: true);
            bool newFile = current.TryFind(path, out _, includeUnmerged: true);
            if (oldFile || newFile) paths.Add(path);
            if (oldFile != newFile)
            {
                if (!HasExactSpelling(path)) return false;
                moved = true;
            }
            // The first or last tracked child changes normal mode's
            // folding. Relist from the side where it was untracked.
            if (oldFile && newFile)
            {
                if (Directory.Exists(Path.Combine(root, path))) return false;
                continue;
            }
            if (!oldFile)
            {
                var lookup = Boundaries;
                if (!changes.Index && lookup.IsTrackedDirectory(path))
                {
                    // A directory can be the sole notification for a
                    // whole subtree. Recheck both sides of the boundary.
                    if (!HasExactSpelling(path)) return false;
                    paths.Add(path);
                    scopes.Add(path);
                    continue;
                }
                if (lookup.Boundary(path) is not { } before) return false;
                scopes.Add(before);
            }
            if (!newFile && changes.Index)
            {
                after ??= new UntrackedPaths(next);
                if (after.Boundary(path) is not { } boundary) return false;
                scopes.Add(boundary);
            }
        }

        // Include both endpoints of earlier renames, and all staged paths
        // relative to a new HEAD. The latter can move without index edits.
        bool native = Git.InstallRoot != null;
        foreach (var snapshot in records.Values)
        {
            foreach (string path in
                snapshot.TrackedPaths(native || changes.Refs))
            {
                paths.Add(path);
                if (paths.Count > 8192) return false;
            }
        }
        if (!native && changes.Refs)
        {
            var staged = git.Worktree("diff-index", "--cached", "-z",
                "--no-renames", "--name-only", "--no-ext-diff",
                "--no-textconv", "--ignore-submodules=none", "HEAD", "--");
            if (staged.Code != 0 || staged.Error.Length != 0 ||
                staged.Output.Length > 64 * 1024) return false;
            paths.UnionWith(staged.Utf8.Split('\0',
                StringSplitOptions.RemoveEmptyEntries));
        }
        // With no worktree candidates, give Git a real path to keep
        // its preload from walking every tracked file.
        if (native && paths.Count == 0)
        {
            if (next.Entries.Length == 0) return false;
            paths.Add(next.Entries[0].Path);
        }
        byte[] tracked = [];
        if (paths.Count > 0)
        {
            string[]? selected = StatusRecords.Compact(paths);
            if (selected == null)
            {
                if (paths.Count > 512 ||
                    paths.Sum(x => x.Length + 3) > 16000) return false;
                selected = [.. paths];
            }
            // One pathspec preserves global rename/copy pairing.
            string[] scope = native ? ["--internal-worktree-paths"] : [];
            var status = git.Worktree(["--literal-pathspecs", "status",
                .. scope, "--porcelain=v2", "-z", "--no-show-stash",
                "-uno", "--", .. selected]);
            if (status.Code != 0 || status.Error.Length != 0 ||
                status.Output.Length > 16 * 1024 * 1024) return false;
            tracked = status.Output;
        }

        foreach (var mode in records.Keys.ToArray())
        {
            var updated = records[mode].WithTracked(tracked);
            updated.ConfirmDeletions(root);
            if (scopes.Count > 0 &&
                !UntrackedPaths.Refresh(git, updated, mode, scopes))
                return false;
            records[mode] = updated;
        }

        if (changes.Index)
        {
            listings.Clear();
            if (moved || untracked is { Ready: false }) untracked = after;
            // All dependent views now refer to the new table. No response
            // exposes the old index buffer directly.
            spare = index;
            index = next;
        }
        // A directory-only notification can replace IDs throughout a
        // subtree. Recollect the small table before the final drain.
        if (next.Entries.Length <= 4096 && scopes.Count != 0)
            watch!.Tracked = null;
        else if (watch!.Tracked is { } known)
        {
            foreach (string path in delta)
                if (current.TryFind(path, out _)) known.Update(root, path);
            foreach (var change in changes.Paths)
                if (current.TryFind(change.Path, out _))
                    known.Update(root, change.Path);
        }
        files = current;
        refresh = null;
        scopedStatus = true;
        if (changes.Index || changes.Refs)
        {
            indexTransitions++;
            generation++;
        }
        incrementalScans++;
        observedAt = DateTime.UtcNow;
        return true;
    }

    // A differently cased path can remain in a cached untracked listing
    // after an external --cacheinfo add or reappear after rm --cached.
    private bool HasExactSpelling(string path)
    {
        string parent = root;
        foreach (string component in path.Split('/'))
        {
            if (!Directory.Exists(parent)) break;
            foreach (string name in
                Directory.EnumerateFileSystemEntries(parent, component))
                if (Path.GetFileName(name) != component) return false;
            parent = Path.Combine(parent, component);
        }
        return true;
    }
}
