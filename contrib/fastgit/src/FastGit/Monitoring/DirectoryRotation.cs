using static FastGit.JournalFence;

namespace FastGit;

// Staging is the stable non-root parent or one of its children.
// The watch must still name both ends of each swap.
internal sealed partial record DirectoryRotation(string Root, string Staging,
    string Current, int Rounds)
{
    internal bool ExtraGuard { get; init; }
    internal bool Probe { get; init; }
    internal DirectoryRotation? Nested { get; init; }

    internal enum Step : byte
    {
        Begin, Add, Remove, RetireFile, From, To, TakeOld, PutOld, TakeNew, PutNew, End
    }
    internal required IReadOnlyList<Step> Steps { get; init; }
    internal required ReadBudget Budget { get; init; }
    internal required IReadOnlySet<string> Files { get; init; }

    internal static bool Direct(string parent, string path) =>
        parent.Length > 0 && path.LastIndexOf('/') == parent.Length &&
        path.StartsWith(parent, StringComparison.Ordinal) &&
        RepositoryLayout.OrdinaryPath(path);

    private bool CheckScope(string path, ChangeKind kind, out bool inside)
    {
        const StringComparison fold = StringComparison.OrdinalIgnoreCase;
        inside = path.Length > Root.Length && path[Root.Length] == '/' &&
            path.StartsWith(Root, fold);
        if (Budget.Expired) return false;
        if (inside) return path.StartsWith(Root, StringComparison.Ordinal);
        if (path.Length <= Root.Length && Root.StartsWith(path, fold) &&
            (path.Length == Root.Length || Root[path.Length] == '/'))
            return kind == ChangeKind.Modified && Root.StartsWith(path, StringComparison.Ordinal);
        return true;
    }

    internal bool Match(List<PathChange> paths, HashSet<string> unmatched,
        ref bool rules, FileEdits edits)
    {
        if (ExtraGuard || Probe || ExistingGuard) return MatchCombined(paths, unmatched, ref rules, edits);
        if (Replacement != null)
        {
            if (unmatched.Count != 0 || !MatchReplacement(paths)) return false;
        }
        else if (Temporary != null)
        {
            if (unmatched.Count != 0 || !MatchTemporary(paths)) return false;
        }
        else if (Rounds < 1 || !Direct(Root, Current) ||
            unmatched.Count != 0 && !unmatched.SetEquals([Current]) ||
            !(Staging == Root ? MatchSiblings(paths) : MatchStaged(paths))) return false;

        // Retire the entire original tree, including in-flight writes
        // and rules. Independent structural parents still need a relist.
        unmatched.Clear();
        paths.Add(new(Root, ChangeKind.Removed));
        if (edits.StructuralParents != null)
            rules |= Observation.RelistParents(paths, edits.StructuralParents);
        return true;
    }

    private bool MatchStaged(List<PathChange> paths)
    {
        const StringComparison fold = StringComparison.OrdinalIgnoreCase;
        if (!Direct(Root, Staging) || Staging.Equals(Current, fold)) return false;
        int position = 0;
        string? stage = null, from = null, old = null, next = null;
        var stages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var children = new HashSet<string>(StringComparer.Ordinal);
        var removed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        HashSet<string>? previous = null;
        foreach (var (path, kind) in paths)
        {
            if (!CheckScope(path, kind, out bool inside)) return false;
            if (!inside) continue;

            // Only the original tree can lose an existing ignore rule.
            // A deletion elsewhere in staging cannot stand in for it.
            if (kind == ChangeKind.Removed && position < Steps.Count &&
                Steps[position] == Step.RetireFile)
            {
                if (previous != null || old == null || !children.Contains(old) ||
                    (!Direct(old, path) && (next == null || path != old + "/.gitignore")) ||
                    !removed.Add(path)) return false;
                position++;
                continue;
            }
            if (!RepositoryLayout.OrdinaryPath(path)) return false;
            if (kind == ChangeKind.Modified)
            {
                if (path.Equals(Staging, fold) && path != Staging ||
                    path.Equals(Current, fold) && path != Current) return false;
                continue;
            }
            if (position == Steps.Count) return false;
            var step = Steps[position++];
            if (step == Step.Begin)
            {
                if (stage != null || kind != ChangeKind.Added ||
                    !Direct(Staging, path) || !stages.Add(path)) return false;
                stage = path;
                old = next = null;
                children.Clear();
                removed.Clear();
            }
            else if (stage == null) return false;
            else if (step == Step.End)
            {
                if (kind != ChangeKind.Removed || path != stage || next == null ||
                    previous?.Count > 0) return false;
                // Only the files installed at Current may survive a round.
                // The next round must retire those very same names.
                previous = new(StringComparer.Ordinal);
                foreach (var file in children)
                {
                    if (Budget.Expired || !Direct(next, file)) return false;
                    previous.Add(Current + file[next.Length..]);
                }
                stage = null;
            }
            else if (step is Step.TakeOld or Step.PutNew)
            {
                if (path != Current || kind != (step == Step.TakeOld
                    ? ChangeKind.Removed : ChangeKind.Added)) return false;
            }
            else
            {
                if (path.Length <= stage.Length || path[stage.Length] != '/' ||
                    !path.StartsWith(stage, StringComparison.Ordinal)) return false;
                switch (step, kind)
                {
                    case (Step.Add, ChangeKind.Added):
                        if (!Direct(stage, path) &&
                            !children.Contains(path[..path.LastIndexOf('/')])) return false;
                        if (!children.Add(path)) return false;
                        break;
                    case (Step.PutOld, ChangeKind.Added) when Direct(stage, path):
                        if (!children.Add(path)) return false;
                        old = path;
                        break;
                    case (Step.TakeNew, ChangeKind.Removed) when Direct(stage, path):
                        if (path.Equals(old, fold) || !children.Remove(path)) return false;
                        next = path;
                        break;
                    case (Step.Remove, ChangeKind.Removed):
                        if (!removed.Add(path)) return false;
                        if (!children.Remove(path) && (old == null || !Direct(old, path) ||
                            previous?.Remove(Current + path[old.Length..]) != true))
                            return false;
                        break;
                    case (Step.From, ChangeKind.RenamedFrom):
                        if (!children.Remove(path)) return false;
                        from = path;
                        break;
                    case (Step.To, ChangeKind.RenamedTo) when from != null:
                        if (!Direct(from[..from.LastIndexOf('/')], path) ||
                            !children.Add(path)) return false;
                        from = null;
                        break;
                    default: return false;
                }
            }
        }
        return stage == null && from == null && position == Steps.Count &&
            stages.Count == Rounds && previous?.SetEquals(Files) == true &&
            !Budget.Expired;
    }
}

internal sealed partial class ImportedDirectories
{
    internal GapDetailCode RotationFailure { get; private set; } = GapDetailCode.MixedDeletion;

    internal DirectoryRotation? TryCombinedRotation((string Path, UInt128 Id)? origin,
        List<(string Path, UInt128 Id)> areas, bool probe, ReadBudget budget,
        Func<FileWrite, bool, string?> resolveChild, Func<IReadOnlySet<UInt128>, bool> confirm)
    {
        RotationFailure = GapDetailCode.MixedParentCount;
        if (areas.Count is < 1 or > 2 || areas.Count == 2 && origin == null) return null;

        // Resolve all surviving names before checking one common journal suffix.
        IReadOnlySet<UInt128>? members = null;
        DirectoryRotation? staged = null;
        var outer = areas[0];
        if (origin is { } parent)
        {
            RotationFailure = GapDetailCode.MixedOrigin;
            var area = areas[^1];
            if (!DirectoryRotation.Direct(parent.Path, area.Path))
            {
                area = areas[0];
                outer = areas[^1];
                if (!DirectoryRotation.Direct(parent.Path, area.Path)) return null;
            }
            RotationFailure = GapDetailCode.MixedStaged;
            staged = TryRotation(new(parent.Path, area.Id, parent.Id, true),
                budget, resolveChild, ids => { members = ids; return true; });
            if (staged == null || staged.Staging != area.Path) return null;
            if (areas.Count == 2)
            {
                RotationFailure = GapDetailCode.MixedOverlap;
                if (members!.Contains(outer.Id) ||
                    !parent.Path.StartsWith(outer.Path + "/", StringComparison.Ordinal))
                    return null;
            }
        }

        DirectoryRotation? result = staged;
        if (origin == null || areas.Count == 2)
        {
            RotationFailure = GapDetailCode.MixedSibling;
            bool Collect(IReadOnlySet<UInt128> ids)
            {
                if (members == null) members = ids;
                else
                {
                    var union = new HashSet<UInt128>(members);
                    union.UnionWith(ids);
                    members = union;
                }
                return true;
            }
            result = TrySiblingRotation(outer.Path, outer.Id, budget, resolveChild, Collect, members);
            if (result == null && origin == null && !probe)
                result = TryTemporaryDirectory(outer.Path, outer.Id, budget, Collect) ??
                    TryRetiredReplacement(outer.Path, outer.Id, budget, resolveChild, Collect);
            if (result == null) return null;
            if (staged != null) result = result with { ExtraGuard = true, Nested = staged };
        }
        RotationFailure = GapDetailCode.MixedSuffix;
        if (budget.Expired || !confirm(members!) || budget.Expired) return null;
        return result! with { Probe = probe };
    }

    private enum Phase { Creating, Live, Moved, Closing, Deleted }
    private sealed class Member(UInt128 parent, bool directory, Phase phase)
    {
        internal UInt128 Parent = parent;
        internal readonly bool Directory = directory;
        internal Phase State = phase;
    }

    // Discover the IDs first so an earlier event outside the tree cannot
    // disappear when its child later enters the tree.
    private bool CollectMembers(HashSet<UInt128> members, ReadBudget budget)
    {
        foreach (var entry in records)
        {
            if (budget.Expired) return false;
            if (members.Contains(entry.Parent)) members.Add(entry.Child);
        }
        return true;
    }

    private static bool RotationFile(FileAttributes attributes, uint reason) =>
        attributes == FileAttributes.Archive ||
        attributes == (FileAttributes.Archive | FileAttributes.SparseFile) &&
        (reason & (Create | Basic | Close)) == (Create | Basic);

    internal DirectoryRotation? TryRotation(FileWrite staging, ReadBudget budget,
        Func<FileWrite, bool, string?> resolveChild,
        Func<IReadOnlySet<UInt128>, bool> confirm)
    {
        const uint removed = 0x80000200;
        UInt128 root = staging.ParentId, area = staging.Child;
        if (incompleteJournal || !staging.Extended || root == 0 ||
            area == 0 || area == root || budget.Expired ||
            !RepositoryLayout.OrdinaryPath(staging.Parent) ||
            resolveChild(staging, true) is not { } name ||
            !DirectoryRotation.Direct(staging.Parent, name) ||
            !ReadBudget.CanGrow((long)records.Count * 160)) return null;

        var members = new HashSet<UInt128> { root, area };
        if (!CollectMembers(members, budget)) return null;
        var known = new Dictionary<UInt128, Member>
        {
            [root] = new(0, true, Phase.Live),
            [area] = new(root, true, Phase.Live)
        };
        var steps = new List<DirectoryRotation.Step>();
        UInt128 stage = 0, initial = 0, current = 0, previous = 0;
        UInt128 moving = 0;
        bool installed = false;
        int rounds = 0;
        foreach (var entry in records)
        {
            if (budget.Expired) return null;
            UInt128 child = entry.Child, parent = entry.Parent;
            if (!members.Contains(parent))
            {
                if (members.Contains(child)) return null;
                continue;
            }
            if (moving != 0 && child != moving ||
                !known.TryGetValue(parent, out var owner) ||
                !owner.Directory || owner.State != Phase.Live ||
                child == root || child == area || parent == current) return null;
            uint reason = entry.Reason;
            bool directory = entry.Attributes == FileAttributes.Directory;
            if (!directory && !RotationFile(entry.Attributes, reason)) return null;
            if (!known.TryGetValue(child, out var node))
            {
                if (reason == Create && parent != root)
                {
                    if (parent == area)
                    {
                        if (!directory || stage != 0) return null;
                        stage = child;
                        steps.Add(DirectoryRotation.Step.Begin);
                    }
                    else steps.Add(DirectoryRotation.Step.Add);
                    known.Add(child, new(parent, directory, Phase.Creating));
                    continue;
                }
                else if (directory && reason == OldName && parent == root && initial == 0)
                {
                    initial = current = child;
                    node = new(parent, true, Phase.Live);
                }
                else if (!directory && reason == removed && parent == initial &&
                    previous == initial)
                {
                    known.Add(child, new(parent, false, Phase.Deleted));
                    steps.Add(DirectoryRotation.Step.RetireFile);
                    continue;
                }
                else return null;
                known.Add(child, node);
            }
            if (node.Directory != directory || node.Parent != parent) return null;
            switch (node.State)
            {
                case Phase.Creating:
                    uint allowed = Create | Close | (directory ? 0 : Data | Basic);
                    if (reason == Create || (reason & Create) == 0 ||
                        (reason & ~allowed) != 0) return null;
                    if ((reason & Close) != 0) node.State = Phase.Live;
                    break;
                case Phase.Live when reason == OldName:
                    if (directory)
                    {
                        if (stage == 0 || installed) return null;
                        if (parent == root && child == current && previous == 0)
                        {
                            node.Parent = stage;
                            steps.Add(DirectoryRotation.Step.TakeOld);
                            steps.Add(DirectoryRotation.Step.PutOld);
                        }
                        else if (parent == stage && child != previous &&
                            previous != 0 && current == 0)
                        {
                            node.Parent = root;
                            steps.Add(DirectoryRotation.Step.TakeNew);
                            steps.Add(DirectoryRotation.Step.PutNew);
                        }
                        else return null;
                    }
                    // A regular file can only change names in place.
                    else
                    {
                        steps.Add(DirectoryRotation.Step.From);
                        steps.Add(DirectoryRotation.Step.To);
                    }
                    moving = child;
                    node.State = Phase.Moved;
                    break;
                case Phase.Moved when reason == NewName:
                    node.State = Phase.Closing;
                    break;
                case Phase.Closing when reason == (NewName | Close):
                    if (directory && parent == root)
                    {
                        current = child;
                        installed = true;
                    }
                    else if (directory)
                    {
                        previous = child;
                        current = 0;
                    }
                    moving = 0;
                    node.State = Phase.Live;
                    break;
                case Phase.Live when reason == removed:
                    if (child == current || child == previous && !installed) return null;
                    if (child == previous) previous = 0;
                    if (child == stage)
                    {
                        if (previous != 0 || !installed) return null;
                        stage = 0;
                        installed = false;
                        rounds++;
                        steps.Add(DirectoryRotation.Step.End);
                    }
                    else steps.Add(DirectoryRotation.Step.Remove);
                    node.State = Phase.Deleted;
                    break;
                default: return null;
            }
        }
        if (stage != 0 || previous != 0 || current == 0 || rounds == 0 ||
            budget.Expired || resolveChild(staging with { Child = current }, true)
                is not { } live || !DirectoryRotation.Direct(staging.Parent, live) ||
            live.Equals(name, StringComparison.OrdinalIgnoreCase)) return null;
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (id, node) in known)
        {
            if (budget.Expired) return null;
            if (id == root || id == area || node.State == Phase.Deleted) continue;
            if (node.State != Phase.Live) return null;
            if (id == current) continue;
            if (node.Directory || node.Parent != current ||
                resolveChild(new(live, id, current, true), false) is not { } file ||
                !DirectoryRotation.Direct(live, file) || !files.Add(file)) return null;
        }
        return !budget.Expired && confirm(members) && !budget.Expired
            ? new(staging.Parent, name, live, rounds)
                { Steps = steps, Budget = budget, Files = files }
            : null;
    }
}

internal sealed unsafe partial class JournalFence
{
    private DirectoryRotation? ConfirmRotation(ImportedDirectories imports,
        (string Path, UInt128 Id)? origin, List<(string Path, UInt128 Id)> areas,
        bool probe, Watermark start, Watermark end, byte[] buffer, ReadBudget budget)
    {
        // A linked worktree may keep its index or exclude file in a
        // separate directory. A local relist cannot cover that change.
        bool Confirm(IReadOnlySet<UInt128> members) =>
            FileIdentity.At(_root) is { } root &&
            _layout?.InputAnchors(root.Volume) is { } anchors &&
            !members.Overlaps(anchors) &&
            CheckRotationSuffix(start, end, budget, members,
                position => ReadPage(_volume, start.Journal, position,
                    buffer.AsSpan(0, PageSize), out int size)
                    ? buffer.AsMemory(0, size) : default, () => Query(_volume));
        return imports.TryCombinedRotation(origin, areas, probe, budget, ResolveChild, Confirm);
    }

    // A suffix can veto an ID or parent resolution, never complete a
    // missing move. Keep the live cursor at the end of the original read.
    internal static bool CheckRotationSuffix(Watermark start, Watermark end,
        ReadBudget budget, IReadOnlySet<UInt128> members,
        Func<long, ReadOnlyMemory<byte>> read, Func<Watermark?> query,
        IReadOnlyDictionary<UInt128, UInt128>? closed = null)
    {
        budget.Extend(busy: true);
        if (start.Next < 0 || start.Next >= end.Next || !end.Covers(start) ||
            budget.Expired || query() is not { } mark || !mark.Covers(end) ||
            mark.First > start.Next) return false;
        if (mark.Next == end.Next) return !budget.Expired;
        const uint unsafeChange = 0x800 | 0x3000 | 0x10000 | 0x100000;
        long position = end.Next;
        return mark.Next - position <= budget.BeginHistory() &&
            new HistoryReader(budget, read).Replay(ref position, mark.Next,
                (_, child, parent, reason, source, attributes) =>
                    child != 0 && parent != 0 && child != parent && reason != 0 &&
                    source == 0 &&
                    // A boundary proof may see another read handle close
                    // on the same verified file. Never exempt its siblings
                    // or a close carrying any accumulated change.
                    (!members.Contains(child) && !members.Contains(parent) ||
                     reason == 0x80000000 && attributes == FileAttributes.Archive &&
                     closed != null && closed.TryGetValue(child, out var owner) && owner == parent) &&
                    ((attributes & FileAttributes.Directory) == 0 ||
                     (reason & unsafeChange) == 0), int.MaxValue) &&
            query() is { } final && final.Covers(mark) &&
            final.First <= start.Next && !budget.Expired;
    }
}
