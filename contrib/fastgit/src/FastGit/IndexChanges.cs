namespace FastGit;

internal sealed partial class Repository
{
    // Keep observing worktree changes across an index read failure.
    // Probes must wait for a full reread and old fills cannot publish.
    private bool RejectIndex(IndexVersion? actual = null)
    {
        // A late reader may still be using a previous index. Decline
        // just that reader if the file still matches our generation.
        if (index != null && (actual == version.Metadata || actual == version))
            return false;
        BypassOnce(Bypass.Index, "index", "index unavailable");
        checkIndex = true;
        fills.Clear();
        return false;
    }

    private static FileStream? OpenIndex(RepositoryLayout target, out IndexVersion actual)
    {
        FileStream? file = null;
        try
        {
            file = new(target.IndexPath, FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, 1, FileOptions.SequentialScan);
            actual = FileIdentity.IndexVersionOf(file, target.HashLength);
            return file;
        }
        catch (Exception e) when (Unavailable(e))
        {
            file?.Dispose();
            actual = default;
            return null;
        }
    }

    private bool CurrentIndex(RepositoryLayout target)
    {
        if (index == null || checkIndex) return false;
        using var file = OpenIndex(target, out var actual);
        if (file == null || actual != version.Metadata) return RejectIndex();
        return true;
    }

    // The reader and the publisher each check identity on a real handle.
    // Even an unchanged version is reread after an observed index write.
    private bool ReadIndex(RepositoryLayout target, IndexVersion? request, out bool existing)
    {
        existing = false;
        using var file = OpenIndex(target, out var actual);
        if (file == null) return RejectIndex();
        if (request is { } expected && expected.Metadata != actual)
            return RejectIndex(actual);

        if (index != null && !checkIndex && version.Metadata == actual &&
            (request == null || request == version))
        {
            existing = true;
            return true;
        }

        GitIndex next;
        IndexVersion loaded;
        HashSet<string>? changed;
        try
        {
            var retired = spare;
            spare = null;
            next = GitIndex.Read(file, target.HashLength, index, retired, out changed);
            loaded = actual.WithData(next);
            if (FileIdentity.IndexVersionOf(file, target.HashLength) != actual ||
                FileIdentity.At(target.IndexPath) != actual.Id)
                return RejectIndex();
            if (request != null && request != loaded)
            {
                spare = next;
                return RejectIndex(loaded);
            }
        }
        catch (Exception e) when (Unavailable(e))
        {
            return RejectIndex();
        }

        // A Git writer may have published only stat, TREE, FSMN or UNTR.
        // Carry forward clean positions only across equal persisted fields.
        if (index != null)
        {
            if (loaded != version)
            {
                int clean = tracked?.Count ?? 0, views = directories.Count, dirty = 0;
                indexTransitions++;
                generation++;
                lastRejection = default;
                lastInvalidation = "index update";
                fills.Clear();
                tracked?.Transition(next, changed!);
                if (directories.Count != 0 && changed!.Count != 0)
                {
                    // An added path changes directory folding and the
                    // treatment of its ancestors. Git can still reuse the
                    // unaffected subtrees of an unrestricted listing.
                    if (index.DirectoryChanges(next, changed) is { } paths)
                        dirty = directories.Invalidate(paths);
                    else
                        DropDirectories();
                }
                Invalidation("index", lastInvalidation, clean - (tracked?.Count ?? 0),
                    views - directories.Count, changed!.Count, dirty);
            }
            else
            {
                existing = true;
                spare = next;
                checkIndex = false;
                bypassed &= ~Bypass.Index;
                return true;
            }
        }
        spare = index;
        index = next;
        version = loaded;
        checkIndex = false;
        bypassed &= ~Bypass.Index;
        watch!.SetIndex(version.Id);
        return true;
    }
}
