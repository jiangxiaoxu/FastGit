namespace FastGit;

// Only affects five-minute renewal. Never suppress a ref notification.
// Recognize the files written by fetch --prefetch, including the remote
// HEAD lock taken even when Git leaves the symref alone.
internal sealed class PrefetchBatch
{
    private HashSet<string>? published;
    private HashSet<string>? remoteDirectories;
    public bool Confirmed { get; private set; }

    public bool Accept(string path, ChangeKind kind)
    {
        const StringComparison cmp = StringComparison.Ordinal;
        if (path == "objects/maintenance.lock" ||
            path.StartsWith("refs/prefetch/", cmp))
        {
            Confirmed = true;
            return true;
        }
        if (path is "refs/prefetch" or "objects/info/commit-graphs")
            return kind is ChangeKind.Added or ChangeKind.Modified;
        if (path is "refs" or "objects" or "objects/pack" or "objects/info")
            return kind == ChangeKind.Modified;

        if (path.StartsWith("refs/remotes/", cmp))
        {
            const string suffix = "/HEAD.lock";
            if (path.EndsWith(suffix, cmp))
            {
                (remoteDirectories ??= new(StringComparer.Ordinal))
                    .Add(path[..^suffix.Length]);
                return true;
            }
            return kind == ChangeKind.Modified &&
                remoteDirectories?.Contains(path) == true;
        }

        int slash = path.LastIndexOf('/');
        if (slash <= 0) return false;
        var name = path.AsSpan(slash + 1);
        switch (path.AsSpan(0, slash))
        {
            case "objects/pack":
                if (Temporary(name, "tmp_pack_") ||
                    Temporary(name, "tmp_idx_") || Temporary(name, "tmp_rev_"))
                    return true;
                if (!HasHash(name, "pack-")) return false;
                if (name.EndsWith(".keep", cmp)) return true;
                if (name[name.LastIndexOf('.')..] is not
                    (".pack" or ".idx" or ".rev")) return false;
                if (kind is ChangeKind.Added or ChangeKind.RenamedTo)
                {
                    (published ??= new(StringComparer.Ordinal)).Add(path);
                    return true;
                }
                // ReFS reports timestamp changes after a rename. Existing
                // packs being rewritten or disappearing are not a prefetch.
                return kind == ChangeKind.Modified &&
                    published?.Contains(path) == true;
            case "objects/info/commit-graphs":
                return name is "commit-graph-chain" or "commit-graph-chain.lock"
                    || Temporary(name, "tmp_graph_") ||
                    (name.EndsWith(".graph", cmp) && HasHash(name, "graph-"));
            default:
                return false;
        }
    }

    private static bool Temporary(ReadOnlySpan<char> name, string prefix)
    {
        if (name.Length != prefix.Length + 6 ||
            !name.StartsWith(prefix, StringComparison.Ordinal)) return false;
        foreach (char c in name[prefix.Length..])
            if (!char.IsAsciiLetterOrDigit(c)) return false;
        return true;
    }

    private static bool HasHash(ReadOnlySpan<char> name, string prefix)
    {
        int dot = name.LastIndexOf('.');
        return dot - prefix.Length is 40 or 64 &&
            name.StartsWith(prefix, StringComparison.Ordinal) &&
            !name[prefix.Length..dot].ContainsAnyExcept("0123456789abcdef");
    }
}
