using static FastGit.ChangeKind;
using static FastGit.JournalFence;

namespace FastGit;

internal sealed partial record DirectoryRotation
{
    private bool MatchCombined(List<PathChange> paths, HashSet<string> unmatched,
        ref bool rules, FileEdits edits)
    {
        foreach (string name in unmatched)
            if (name != Nested?.Current && (Rounds == 0 || name != Current)) return false;
        if (Probe && !MatchProbe(paths)) return false;
        if (Staging != Root)
        {
            if (ExtraGuard || !Direct(Root, Current) || !MatchStaged(paths)) return false;
        }
        else if (!MatchPublications(paths)) return false;

        unmatched.Clear();
        paths.Add(new(Root, Removed));
        if (edits.StructuralParents != null)
            rules |= Observation.RelistParents(paths, edits.StructuralParents);
        return true;
    }

    private bool MatchProbe(List<PathChange> paths)
    {
        string? folder = null;
        foreach (var (path, kind) in paths)
        {
            if (Budget.Expired) return false;
            if (path.Contains('/') || kind == Modified) continue;
            if (folder == null) folder = path;
            else if (folder != path) return false;
        }
        if (folder == null) return false;
        List<PathChange> probe = [];
        foreach (var item in paths)
        {
            if (Budget.Expired) return false;
            if (Branch(item.Path, 0).Equals(folder, StringComparison.OrdinalIgnoreCase))
                probe.Add(item);
        }
        return TransientRootProbe.MatchPaths(probe);
    }

    private static ReadOnlySpan<char> Branch(string path, int start)
    {
        int end = path.IndexOf('/', start);
        return end < 0 ? path : path.AsSpan(0, end);
    }

    private bool MatchPublications(List<PathChange> paths)
    {
        // Reserve every direct structural name before inspecting descendants.
        // Other branches can contain independent file replacements.
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, kind) in paths)
        {
            if (!CheckScope(path, kind, out bool inside)) return false;
            if (inside && kind != Modified && path.LastIndexOf('/') == Root.Length)
                names.Add(path);
        }
        var branches = names.GetAlternateLookup<ReadOnlySpan<char>>();
        List<PathChange> guard = [], publication = [];
        int position = 0;
        foreach (var item in paths)
        {
            if (!CheckScope(item.Path, item.Kind, out bool inside)) return false;
            if (!inside) continue;
            bool reserved = branches.Contains(Branch(item.Path, Root.Length + 1));
            if (Nested != null)
            {
                if (!Nested.CheckScope(item.Path, item.Kind, out bool staged)) return false;
                if (staged)
                {
                    if (reserved || item.Kind != Modified && position != 4) return false;
                    continue;
                }
            }
            if (!reserved) continue;
            if (ExtraGuard && position < 8) guard.Add(item);
            else publication.Add(item);
            if (item.Kind != Modified) position++;
        }
        if (ExtraGuard && (Nested == null || !Nested.MatchStaged(paths) ||
            !MatchSiblings(guard, guardOnly: true))) return false;
        return Rounds == 0 ? publication.TrueForAll(p => p.Kind == Modified) :
            Direct(Root, Current) && MatchSiblings(publication);
    }
}
