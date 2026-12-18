namespace FastGit;

internal sealed partial class Repository
{
    private static FileStream OpenIndex(RepositoryLayout target) =>
        new(target.IndexPath, FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete, 1, FileOptions.SequentialScan);

    private bool CurrentIndex(RepositoryLayout target)
    {
        if (index == null || checkIndex) return false;
        using var file = OpenIndex(target);
        return FileIdentity.IndexVersionOf(file, target.HashLength) == version.Metadata;
    }

    // The reader and the publisher each check identity on a real handle.
    // Even an unchanged version is reread after an observed index write.
    private bool ReadIndex(RepositoryLayout target, IndexVersion? request, out bool existing)
    {
        existing = false;
        using var file = OpenIndex(target);
        var actual = FileIdentity.IndexVersionOf(file, target.HashLength);
        if (request is { } expected && expected.Metadata != actual)
            return false;

        if (index != null && !checkIndex && version.Metadata == actual &&
            (request == null || request == version))
        {
            existing = true;
            return true;
        }

        var retired = spare;
        spare = null;
        var next = GitIndex.Read(file, target.HashLength, index, retired, out var changed);
        var loaded = actual.WithData(next);
        if (FileIdentity.IndexVersionOf(file, target.HashLength) != actual ||
            FileIdentity.At(target.IndexPath) != actual.Id ||
            request != null && request != loaded)
            return false;

        // A Git writer may have published only stat, TREE, FSMN or UNTR.
        // Carry forward clean positions only across equal persisted fields.
        if (index != null)
        {
            if (loaded != version)
            {
                indexTransitions++;
                generation++;
                lastInvalidation = "index update";
                fills.Clear();
                tracked?.Transition(next, changed!);
                if (directories.Count != 0 && changed!.Count != 0)
                {
                    // An added path changes directory folding and the
                    // treatment of its ancestors. Git can still reuse the
                    // unaffected subtrees of an unrestricted listing.
                    if (index.DirectoryChanges(next, changed) is { } paths)
                        directories.Invalidate(paths);
                    else
                        DropDirectories();
                }
            }
            else
            {
                existing = true;
                spare = next;
                checkIndex = false;
                return true;
            }
        }
        spare = index;
        index = next;
        version = loaded;
        checkIndex = false;
        watch!.SetIndex(version.Id);
        return true;
    }
}
