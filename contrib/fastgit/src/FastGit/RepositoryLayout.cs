namespace FastGit;

internal readonly record struct Stamp(long Length, DateTime Modified, DateTime Created)
{
    public static Stamp Read(string path)
    {
        var file = new FileInfo(path);
        return file.Exists ? new(file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc) : default;
    }
}

// Git resolved these paths and read the configuration for this request.
// The journal needs physical parents even for a missing exclude file.
internal sealed record RepositoryLayout(string Root, string GitDir, string CommonDir,
    string IndexPath, int HashLength)
{
    private string[] Inputs =>
        [Path.Combine(Root, ".git"), IndexPath, Path.Combine(CommonDir, "info", "exclude")];

    internal string? RelativeIndex { get; } = WorktreeInput(Root, IndexPath);

    internal bool HasInputIn(ReadOnlySpan<(string Location, FileIdentity Id)> directories) =>
        HasInputIn(Inputs, directories);

    internal static bool HasInputIn(IEnumerable<string> paths,
        ReadOnlySpan<(string Location, FileIdentity Id)> directories)
    {
        // Resolve each spelling once per batch. Distinct spellings can
        // point to distinct physical directories on case-sensitive paths.
        HashSet<string>? seen = directories.Length > 1 ? new(StringComparer.Ordinal) : null;
        foreach (string path in paths)
        {
            string? parent = Path.GetDirectoryName(path);
            if (parent == null || seen?.Add(parent) == false) continue;
            foreach (var directory in directories)
                if (directory.Location.Equals(parent, StringComparison.OrdinalIgnoreCase))
                    return true;
            if (FileIdentity.At(parent) is not { } id) continue;
            foreach (var directory in directories)
                if (directory.Id == id) return true;
        }
        return false;
    }

    // An input may be missing or use a different drive letter. Its nearest
    // existing directory must stay in place throughout the journal check.
    internal HashSet<UInt128>? InputAnchors(ulong volume) =>
        InputAnchors(Inputs, volume);

    internal static HashSet<UInt128>? InputAnchors(IEnumerable<string> paths,
        ulong volume)
    {
        var anchors = new HashSet<UInt128>();
        foreach (string path in paths)
        {
            string? parent = Path.GetDirectoryName(path);
            while (true)
            {
                if (parent == null) return null;
                if (FileIdentity.At(parent) is { } id)
                {
                    if (id.Volume == volume) anchors.Add(id.Id);
                    break;
                }
                parent = Path.GetDirectoryName(parent);
            }
        }
        return anchors;
    }

    internal static string? WorktreeInput(string root, string full)
    {
        string path = Path.GetRelativePath(root, full).Replace('\\', '/');
        return path is "." or ".." || path.StartsWith("../",
            StringComparison.Ordinal) || Path.IsPathRooted(path) ||
            path.Equals(".git", StringComparison.OrdinalIgnoreCase)
            ? null : path;
    }

    // An NTFS rename can report the old 8.3 spelling even when Git
    // walked the long name. The old name can no longer be expanded.
    // Return the length of the parent before the first such component.
    internal static int ShortNameParent(ReadOnlySpan<char> path)
    {
        if (!path.Contains('~')) return -1;
        foreach (var part in path.Split('/'))
        {
            var name = path[part];
            int dot = name.IndexOf('.');
            if (dot >= 0)
            {
                if (name.Length - dot > 4) continue;
                name = name[..dot];
            }
            int tilde = name.LastIndexOf('~');
            if (name.Length <= 8 && tilde >= 0 && tilde < name.Length - 1 &&
                !name[(tilde + 1)..].ContainsAnyExceptInRange('0', '9'))
                return Math.Max(0, part.Start.Value - 1);
        }
        return -1;
    }

    // A content-only write must never hide a change to a directory rule
    // or a nested repository. Use the same exclusions for imported trees.
    internal static bool OrdinaryPath(string path)
    {
        foreach (var part in path.AsSpan().Split('/'))
        {
            var name = path.AsSpan()[part];
            if (name.IsEmpty || name[^1] is '.' or ' ' ||
                name.ContainsAny('\\', ':') ||
                name.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("git~1", StringComparison.OrdinalIgnoreCase) ||
                name.Equals(".gitignore", StringComparison.OrdinalIgnoreCase) ||
                name.Equals(".gitattributes", StringComparison.OrdinalIgnoreCase) ||
                name.Equals(".gitmodules", StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }
}
