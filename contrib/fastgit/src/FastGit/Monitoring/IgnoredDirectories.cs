namespace FastGit;

// Positive check-ignore results for ordinary, wholly untracked root
// directories. A directory whose current leaves are all ignored is not
// sufficient. Adding another leaf there can change the reported names.
internal sealed class IgnoredDirectories(RepositoryLayout layout)
{
    internal const int Limit = 64;
    public string Root => layout.Root;
    private readonly Dictionary<string, FileIdentity> roots =
        new(StringComparer.Ordinal);
    private readonly HashSet<string> checkedNames =
        new(StringComparer.Ordinal);
    private readonly string rules = Path.Combine(layout.Root, ".gitignore");
    private readonly Stamp stamp = Stamp.Read(
        Path.Combine(layout.Root, ".gitignore"));

    public void Remember(IEnumerable<string> ignored)
    {
        foreach (string name in ignored)
        {
            if (roots.Count >= Limit) break;
            if (!OrdinaryRoot(name)) continue;
            string path = Path.Combine(layout.Root, name);
            if (layout.ContainsGitInput(path) ||
                FileIdentity.At(path) is not { } id) continue;
            roots[name] = id;
        }
    }

    // Git may have supplied the original baseline, e.g. for a staged
    // index. Learn from the first confirmed untracked scope, alongside
    // its normal relist. Never infer exclusion from a missing result.
    public void Learn(Git git, HashSet<string> scopes, UntrackedPaths lookup)
    {
        if (checkedNames.Count >= Limit || roots.Count >= Limit) return;
        string[] candidates = scopes.Where(path =>
            !path.Contains('/') && !roots.ContainsKey(path) &&
            !checkedNames.Contains(path) && lookup.Boundary(path) == path &&
            OrdinaryRoot(path) && ExactName(path))
            .Take(Limit - checkedNames.Count).ToArray();
        if (candidates.Length == 0 ||
            git.Visible(candidates) is not { } visible) return;
        checkedNames.UnionWith(candidates);
        Remember(candidates.Where(path => !visible.Contains(path)));
    }

    // A notification can contain an 8.3 alias. The index lookup
    // above only proves the long name is absent if both spellings agree.
    private bool ExactName(string name) =>
        Directory.EnumerateDirectories(layout.Root, name).Any(
            path => Path.GetFileName(path) == name);

    private bool OrdinaryRoot(string name)
    {
        if (name.Length == 0 || name[^1] is ' ' or '.' ||
            name.Contains('/') ||
            name.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("git~1", StringComparison.OrdinalIgnoreCase))
            return false;
        var directory = new DirectoryInfo(Path.Combine(layout.Root, name));
        return directory.Exists && (directory.Attributes &
            (FileAttributes.ReparsePoint | FileAttributes.Device)) == 0;
    }

    public bool InvalidatedBy(List<PathChange> changes)
    {
        HashSet<string>? modified = null;
        foreach (var change in changes)
        {
            string name = change.Path;
            if (name.Equals(".gitignore", StringComparison.OrdinalIgnoreCase)) return true;
            if (name.Contains('/')) continue;
            if (!roots.ContainsKey(name))
            {
                if (checkedNames.Contains(name)) return true;
                continue;
            }
            if (change.Kind != ChangeKind.Modified) return true;
            (modified ??= new(StringComparer.Ordinal)).Add(name);
        }
        // Late directory timestamps still go through the Git relist.
        // Recheck the original ignored directory once per batch.
        return modified?.Any(name => !VerifyRoot(name) ||
            !OrdinaryRoot(name) || !ExactName(name)) == true;
    }

    public bool Covers(string path)
    {
        int slash = path.IndexOf('/');
        return slash > 0 && ValidPath(path) && VerifyRoot(path[..slash]);
    }

    public bool VerifyRoot(string name) =>
        roots.TryGetValue(name, out var id) && Stamp.Read(rules) == stamp &&
        FileIdentity.At(Path.Combine(layout.Root, name)) == id;

    public string? RemovedRoot(UInt128 child)
    {
        if (child == 0 || Stamp.Read(rules) != stamp ||
            FileIdentity.At(Root) is not { } root) return null;
        string? name = null;
        foreach (var pair in roots)
        {
            if (pair.Value.Volume != root.Volume || pair.Value.Id != child)
                continue;
            if (name != null) return null;
            name = pair.Key;
        }
        if (name == null) return null;
        try
        {
            return PathProbe.Read(Path.Combine(Root, name)) is
                { Opened: false, Listed: false } ? name : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static bool ValidPath(string path)
    {
        foreach (var part in path.AsSpan().Split('/'))
        {
            var name = path.AsSpan()[part];
            if (name.IsEmpty || name[^1] is '.' or ' ' ||
                name.ContainsAny('\\', ':') ||
                name.Equals(".git", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("git~1", StringComparison.OrdinalIgnoreCase) ||
                name.Equals(".gitignore",
                    StringComparison.OrdinalIgnoreCase) ||
                name.Equals(".gitattributes",
                    StringComparison.OrdinalIgnoreCase) ||
                name.Equals(".gitmodules",
                    StringComparison.OrdinalIgnoreCase))
                return false;
        }
        return true;
    }
}
