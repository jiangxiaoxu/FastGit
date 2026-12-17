namespace FastGit;

// The worktree, its private Git directory and the common store have
// different owners. Classify the Git inputs once for both immediate
// invalidation and periodic renewal. Configured paths take precedence.
internal enum GitChange { None, Index, Lock, Refs, Objects, Header, Layout, Lfs }

internal static class GitMetadata
{
    internal static GitChange Classify(string path, ChangeKind kind,
        bool otherIndex, bool attributeTree, bool gitlinks = false)
    {
        const StringComparison cmp = StringComparison.OrdinalIgnoreCase;
        int slash = path.IndexOf('/');
        var top = (slash < 0 ? path : path[..slash]).ToLowerInvariant();
        switch (top)
        {
            case "index":
                return !otherIndex ? GitChange.Index :
                    gitlinks ? GitChange.Layout : GitChange.None;
            case "index.lock":
                return otherIndex ? GitChange.None : GitChange.Lock;
            case "objects":
                return GitChange.Objects;
            case "lfs":
                return GitChange.Lfs;
            case "head" or "orig_head" or "bisect_start" or
                "packed-refs" or "refs" or "merge_head" or
                "merge_msg" or "merge_mode" or "squash_msg" or
                "cherry_pick_head" or "revert_head" or "rebase_head" or
                "rebase-merge" or "rebase-apply" or "sequencer":
                return GitChange.Refs;
            case "commondir" or "gitdir" or "config" or "config.worktree" or
                "hooks" or "info" or "reftable" or "shallow" or "modules" or
                "bisect_log" or "branches" or "remotes":
                return GitChange.Layout;
            case "logs":
                // A directory rename can be the only event for a whole
                // reflog tree. Attribute sources can refer to other logs.
                return attributeTree || path.Equals("logs/HEAD", cmp) ||
                    path.Equals("logs/refs/stash", cmp) ||
                    kind != ChangeKind.Modified &&
                        (slash < 0 || path.Equals("logs/refs", cmp))
                    ? GitChange.Refs : GitChange.None;
            case "worktrees":
                // Another worktree's index and tool files are private.
                // Its HEAD and per-worktree refs can still be resolved.
                if (gitlinks) return GitChange.Layout;
                if (attributeTree) return GitChange.Refs;
                int next = slash < 0 ? -1 : path.IndexOf('/', slash + 1);
                if (next < 0)
                    return kind == ChangeKind.Modified ? GitChange.None : GitChange.Header;
                var tail = path.AsSpan(next + 1);
                return IsRootRef(tail) || tail.Equals("refs", cmp) ||
                    tail.StartsWith("refs/", cmp) ? GitChange.Header : GitChange.None;
        }
        if (top.StartsWith("sharedindex.", StringComparison.Ordinal))
            return otherIndex && !gitlinks ? GitChange.None : GitChange.Layout;
        if (top is "head.lock" or "packed-refs.lock" or "config.lock")
            return GitChange.Lock;
        // For example, a detached checkout may refer to FETCH_HEAD.
        // Only the rendered text depends on it in an ordinary checkout.
        if (IsRootRef(top))
            return attributeTree ? GitChange.Refs : GitChange.Header;
        // attr.tree accepts revision expressions. A new root ref can
        // change a previously unresolved name.
        return attributeTree ? GitChange.Layout : GitChange.None;
    }

    private static bool IsRootRef(ReadOnlySpan<char> name)
    {
        const StringComparison cmp = StringComparison.OrdinalIgnoreCase;
        // A ref named like a full object ID can add an ambiguity warning.
        return Git.IsFullObjectId(name) ||
            name.Equals("HEAD", cmp) || name.EndsWith("_HEAD", cmp) ||
            name.Equals("AUTO_MERGE", cmp) || name.Equals("MERGE_AUTOSTASH", cmp) ||
            name.Equals("BISECT_EXPECTED_REV", cmp) ||
            name.Equals("NOTES_MERGE_PARTIAL", cmp) || name.Equals("NOTES_MERGE_REF", cmp);
    }

    // Only used for ordinary worktrees. Gitlinks and attribute sources
    // already require a fresh view in Classify.
    internal static GitChange ChildImpact(ReadOnlySpan<char> parent)
    {
        const StringComparison cmp = StringComparison.OrdinalIgnoreCase;
        const string peers = "worktrees/";
        if (parent.Equals("logs", cmp) || parent.Equals("logs/refs", cmp))
            return GitChange.Refs;
        if (parent.Equals("worktrees", cmp) ||
            parent.StartsWith(peers, cmp) && !parent[peers.Length..].Contains('/'))
            return GitChange.Header;
        return GitChange.None;
    }
}

// New objects can change abbreviations. Losing an existing object can
// also invalidate the staged comparison without moving HEAD or the index.
internal sealed class ObjectBatch
{
    private HashSet<string>? published;
    internal bool RebuildWorktree { get; private set; }
    internal bool RecheckTracked { get; private set; }

    internal void Observe(string path, ChangeKind kind)
    {
        if (RebuildWorktree) return;
        const StringComparison cmp = StringComparison.OrdinalIgnoreCase;
        const string hex = "0123456789abcdefABCDEF";
        var name = path.AsSpan("objects".Length);
        bool removed = kind is ChangeKind.Removed or ChangeKind.RenamedFrom;
        // A directory can disappear with no notifications for its children.
        if (name.Equals("/info/alternates", cmp) ||
            removed && (name.IsEmpty || name.Equals("/info", cmp) ||
                name.Equals("/pack", cmp) || name.Length == 3 &&
                !name[1..].ContainsAnyExcept(hex)))
        {
            RebuildWorktree = true;
            return;
        }
        bool loose = name.Length is 42 or 66 && name[3] == '/' &&
            !name[1..3].ContainsAnyExcept(hex) && !name[4..].ContainsAnyExcept(hex);
        bool pack = name.StartsWith("/pack/", cmp) &&
            (name.EndsWith(".pack", cmp) || name.EndsWith(".idx", cmp) ||
             name.StartsWith("/pack/multi-pack-index", cmp));
        if (!loose && !pack) return;
        if (removed) RebuildWorktree = true;
        // A rename can be followed by a timestamp notification. A
        // standalone Modified can also be an in-place rewrite.
        else if (kind == ChangeKind.Modified)
            RecheckTracked |= published?.Contains(path) != true;
        else (published ??= new(StringComparer.Ordinal)).Add(path);
    }
}

// A name in .git must not excuse an unreported sibling such as index.
// For otherwise unrelated root entries pair every journal ID with a
// live, matching notification before removing that parent from the set.
internal sealed class GitMetadataBatch(FileIdentity directory)
{
    private HashSet<UInt128>? children;
    private Dictionary<string, JournalFence.ParentId>? subdirectories;
    private bool ambiguous;

    internal void Observe(UInt128 parent, UInt128 child, uint reason)
    {
        if (parent != directory.Id || ambiguous) return;
        const uint delete = 0x200, security = 0x800, rename = 0x3000,
            link = 0x10000, reparse = 0x100000;
        if (child == 0 || child == parent || children is { Count: >= 4096 } ||
            (reason & (delete | security | rename | link | reparse)) != 0)
            ambiguous = true;
        else
            (children ??= []).Add(child);
    }

    internal bool NeedsNames => !ambiguous && children is { Count: > 0 };

    internal bool Match(FileIdentity? child) =>
        NeedsNames && child is { } file && file.Volume == directory.Volume &&
        children!.Remove(file.Id) && children.Count == 0;

    internal void ResetParents() => subdirectories?.Clear();

    internal void Locate(string parent, JournalFence.ParentId id) =>
        (subdirectories ??= new(StringComparer.OrdinalIgnoreCase))[parent] = id;

    internal GitChange? Reconcile(string parent, string path, RepositoryLayout layout)
    {
        if (parent == ".git")
            return NeedsNames && Match(FileIdentity.At(path)) ? GitChange.None : null;
        if (subdirectories == null || !subdirectories.TryGetValue(parent, out var id))
            return null;
        var impact = layout.ContainsMetadataInput(Path.GetFullPath(parent, layout.Root),
            new(directory.Volume, id.Value)) ? GitChange.Layout :
            GitMetadata.ChildImpact(parent.AsSpan(5));
        if (impact == GitChange.None || MatchesChild(id, FileIdentity.At(path)))
            return GitChange.None;
        // Replacing a peer index involves multiple IDs. Account for a
        // possible peer ref update by dropping the rendered headers.
        // A missing event next to a config or reflog still blocks renewal.
        return impact == GitChange.Header ? GitChange.Header : null;
    }

    internal bool MatchesChild(JournalFence.ParentId id, FileIdentity? child) =>
        !id.Ambiguous && !id.DeletedSubtree && id.FirstChild != 0 &&
        child == new FileIdentity(directory.Volume, id.FirstChild);
}
