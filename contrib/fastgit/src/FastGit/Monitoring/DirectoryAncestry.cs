namespace FastGit;

internal static class DirectoryAncestry
{
    internal static bool Direct(string parent, string path) =>
        parent.Length > 0 && path.LastIndexOf('/') == parent.Length &&
        path.StartsWith(parent, StringComparison.Ordinal) &&
        RepositoryLayout.OrdinaryPath(path);

    // The caller binds the leaf ID to its canonical path and checks for
    // racing moves in the journal suffix. Any earlier move of this path
    // must involve a directory still on its ancestor chain. Share exact
    // spellings only within one volume, move set and sampling interval.
    internal static bool Unmoved(string location, FileIdentity id, IReadOnlySet<UInt128> moved,
        Func<string, FileIdentity?> identify, HashSet<string>? checkedPaths = null)
    {
        if (id.Id == 0 || moved.Contains(id.Id) || !Path.IsPathFullyQualified(location))
            return false;
        for (string? path = Path.GetDirectoryName(location); path != null;
            path = Path.GetDirectoryName(path))
        {
            if (checkedPaths?.Add(path) == false) break;
            if (identify(path) is not { } ancestor || ancestor.Volume != id.Volume ||
                ancestor.Id == 0 || moved.Contains(ancestor.Id))
            {
                checkedPaths?.Clear();
                return false;
            }
        }
        return true;
    }
}
