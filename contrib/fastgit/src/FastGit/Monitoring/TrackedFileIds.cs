namespace FastGit;

// A write under another name can be reported with a parent outside
// the worktree. Match the child ID before filtering parents. A match
// can only add a stat check. An unknown ID never certifies a path.
internal sealed class TrackedFileIds
{
    private readonly Dictionary<UInt128, string> names;
    private Dictionary<UInt128, HashSet<string>>? aliases;
    private HashSet<string>? touched;
    private int remaining;

    public TrackedFileIds(GitIndex index, ReadOnlySpan<UInt128> ids)
    {
        remaining = Math.Max(ids.Length, Repository.PendingPathLimit);
        names = new(ids.Length);
        for (int i = 0; i < ids.Length; ++i)
            Add(ids[i], index.Entries[i].Path);
    }

    private void Add(UInt128 id, string path)
    {
        if (id == 0 || names.TryAdd(id, path) || names[id] == path) return;
        aliases ??= new();
        if (!aliases.TryGetValue(id, out var others))
            aliases[id] = others = new(StringComparer.Ordinal);
        others.Add(path);
    }

    // A replacement can introduce a new ID. Old IDs remain a source
    // of redundant invalidations only. Bound growth between baselines.
    public void Update(string root, string path)
    {
        if (FileIdentity.At(Path.Combine(root, path)) is not { } file)
            return;
        if (names.TryGetValue(file.Id, out var prior) &&
            (prior == path || aliases?.GetValueOrDefault(file.Id)?.Contains(path) == true))
            return;
        if (remaining == 0)
            throw new NotSupportedException("tracked file ID limit");
        Add(file.Id, path);
        remaining--;
    }

    public void Observe(UInt128 id)
    {
        if (!names.TryGetValue(id, out var path)) return;
        touched ??= new(StringComparer.Ordinal);
        touched.Add(path);
        if (aliases != null && aliases.TryGetValue(id, out var others))
            touched.UnionWith(others);
    }

    // Old IDs stay in the table. The caller must also verify the current
    // index entry and the actual child through its parent and file IDs.
    internal bool MatchesWrite(UInt128 child, string path) =>
        names.TryGetValue(child, out var known) && known == path &&
        aliases?.ContainsKey(child) != true && IgnoredDirectories.ValidPath(path);

    public void AppendTo(List<PathChange> paths)
    {
        if (touched == null) return;
        foreach (var item in paths) touched.Remove(item.Path);
        foreach (var path in touched)
            paths.Add(new(path, ChangeKind.Modified));
        touched = null;
    }
}
