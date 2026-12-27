using System.Numerics;
using System.Runtime.InteropServices;
using static FastGit.JournalFence;

namespace FastGit;

internal sealed partial class ImportedDirectories
{
    internal GapDetailCode? BoundaryFailure { get; private set; }

    // When the exact walk cannot be reconstructed, bound its effects.
    // The order of two different files' operations is immaterial. Each ID
    // must have a verified parent on each side of a move and a verifiable end state.
    internal readonly record struct BoundaryPlan(List<PathChange> Scopes, List<UInt128> Unseen,
        bool RootChanged)
    {
        internal void Apply(List<PathChange> paths, Action<UInt128> observe)
        {
            foreach (var id in Unseen) observe(id);
            paths.AddRange(Scopes);
        }
    }

    internal readonly record struct RootWatch(IReadOnlyList<PathChange> Paths,
        Func<string, bool> Missing,
        IReadOnlyDictionary<(UInt128, bool), DirectoryLocations.Removal>? Known = null,
        DirectoryLocations.Departure? Move = null);

    private sealed class BoundaryNode(UInt128 parent, bool directory)
    {
        internal readonly UInt128 Origin = parent;
        internal UInt128 Parent = parent;
        internal readonly bool Directory = directory;
        internal uint Last;
        internal bool Closed => (Last & Close) != 0;
        internal bool Observed;
        internal bool Born;
        internal bool Moved;
        internal bool OpenWrite = true;
        internal bool ViaTemporary;
        internal bool Clearing;
        internal string? LiveName;

        // Clearing Archive before deleting a replacement reports Normal
        // on all three records. Never accept Normal as a live file or
        // combine it with a rename, write, link change or another handle.
        internal bool ClearAndDelete(Entry entry)
        {
            if (Directory || entry.Attributes != FileAttributes.Normal ||
                entry.Parent != Parent || Last == ClosedDelete) return false;
            if (Clearing)
            {
                if (entry.Reason != (Last == Basic ? Basic | Close : ClosedDelete)) return false;
            }
            else if (entry.Reason != Basic || Last != 0 && !Closed) return false;
            Last = entry.Reason;
            Clearing = Last != ClosedDelete;
            Observed = true;
            return true;
        }

        internal bool Add(Entry entry, bool allowMove = false, bool verifiedUnlink = false)
        {
            if (Last == ClosedDelete ||
                entry.Attributes != (Directory ? FileAttributes.Directory : FileAttributes.Archive))
                return false;
            // A verified LINK has a separate, exact parentless DELETE.
            // Use the latter as this node's final state. All ordinary
            // lifetime, physical absence and suffix checks still apply.
            uint reason = verifiedUnlink ? ClosedDelete : entry.Reason;
            if (entry.Parent != Parent)
            {
                if (!allowMove || Last != OldName || reason != NewName)
                    return false;
                Parent = entry.Parent;
            }
            if (Last == 0 && reason == Create) Born = true;
            // A replacement can preserve security alone or basic attributes
            // and then security. Require each accumulated reason on the same
            // parent, including the close.
            const uint security = 0x800, secured = Basic | security;
            const uint aclOld = security | OldName, aclNew = security | NewName;
            const uint securedOld = secured | OldName, securedNew = secured | NewName;
            // A NEW_NAME close can arrive alone in the next read. Never
            // use it to repair a broken rename within the current read.
            bool valid = Last switch
            {
                Basic when reason == secured => !Directory && allowMove,
                security or secured => reason == (Last | OldName),
                aclOld or securedOld => reason == ((Last & ~OldName) | NewName),
                aclNew or securedNew => reason == (Last | Close),
                OldName => reason == NewName,
                NewName => reason == (NewName | Close),
                _ when reason == security => !Directory && allowMove && (Last == 0 || Closed),
                _ when reason == OldName => (!Directory || allowMove) && (Last == 0 || Closed),
                _ when reason == (NewName | Close) => !Directory && Last == 0,
                _ when reason == ClosedDelete => Last == 0 || Closed,
                // The journal accumulates an open handle's reasons. A
                // close on its own cannot close a preceding create.
                _ => reason != 0 && (reason & ~(Create | Basic | Close | (Directory ? 0 : Data))) == 0 &&
                    (Closed || (reason & Last) == Last) &&
                    ((reason & Create) == 0 || Last == 0 || !Closed && (Last & Create) != 0)
            };
            // An independent, still-open writer has a single accumulating
            // CREATE/DATA history. A previous close or rename rules it out.
            OpenWrite &= (reason & ~(Create | Data)) == 0 && BitOperations.IsPow2(reason ^ Last);
            Moved |= reason == NewName;
            Observed |= (reason & (Data | Basic | OldName | NewName)) != 0 || reason == ClosedDelete;
            Last = reason;
            return valid;
        }
    }

    // A freshly written sibling can leave the watch while a different
    // subtree is being deleted. Check all uses of its ID, including any
    // exterior records before it was first seen under the local parent.
    private sealed class BoundaryDeparture(UInt128 origin, UInt128 destination)
    {
        internal readonly UInt128 Destination = destination;
        private static ReadOnlySpan<uint> Reasons =>
            [Create, 0x102, 0x80000102, OldName, NewName, NewName | Close];
        private int step;
        internal bool Complete => step == Reasons.Length;

        internal bool Add(Entry entry) =>
            !Complete && entry.Attributes == FileAttributes.Archive &&
            entry.Parent == (step < 4 ? origin : Destination) && entry.Reason == Reasons[step++];
    }

    // A local rename is outside the import shortcut. If even the
    // distinct local lookups cannot fit, leave both queues intact for
    // a full read. No path or ID is trusted on this estimate alone.
    internal bool NeedsMoveRead(ReadBudget budget)
    {
        if (!CanVerifyBoundaries || records.Count == 0) return false;
        var ids = new HashSet<UInt128>();
        bool localMove = false;
        foreach (var row in records)
        {
            if (budget.Expired) return true;
            if (!locations.TryGetValue((row.Parent, true), out var path) || path == null ||
                Observation.IsMetadata(path)) continue;
            localMove |= row.Attributes == FileAttributes.Directory && row.Reason == OldName;
            if (budget.CanProbeImport(ids.Count))
            {
                ids.Add(row.Parent);
                ids.Add(row.Child);
            }
            if (localMove && !budget.CanProbeImport(ids.Count)) return true;
        }
        return false;
    }

    internal BoundaryPlan? RecoverBoundaries(JournalFence journal, string root, FileIdentity identity,
        HashSet<string> unmatched, List<PathChange> paths, bool deletion)
    {
        BoundaryFailure = GapDetailCode.BoundaryCapture;
        if (source != journal || batch != journal.Batch || !journal.Watches(root)) return null;
        var budget = readBudget;
        budget.Extend(busy: true);
        FileIdentity? watchedRoot = null;
        Dictionary<UInt128, UInt128>? closed = deletion && lateCloses != 0 ? [] : null;
        bool Parent(FileWrite file)
        {
            if (file.Parent.Length != 0) return journal.ConfirmLateParent(file);
            if (file.ParentId != identity.Id || FileIdentity.At(root) != identity) return false;
            watchedRoot = identity;
            return true;
        }
        bool Missing(string name)
        {
            try { return PathProbe.Read(Path.Combine(root, name)) is { Opened: false, Listed: false }; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        }
        return CheckBoundaries(unmatched, deletion, journal.ResolveChild,
            new(journal.ConfirmedGone, Parent, journal.CheckExterior,
                (ids, deadline) => source == journal && batch == journal.Batch &&
                    journal.ConfirmLateBatch(start, ids, deadline, watchedRoot, closed),
                journal.LinksChanged ? new(paths, journal.ResolveLocalLinks, journal.CheckExteriorFile) : null),
            budget, new(paths, Missing, removedNames, rootMove), closed, journal.ConfirmDeparture);
    }

    internal BoundaryPlan? CheckBoundaries(HashSet<string> unmatched, bool deletion,
        Func<FileWrite, bool, string?> resolve, LateWriteChecks checks,
        ReadBudget budget = default, RootWatch? watch = null, Dictionary<UInt128, UInt128>? closed = null,
        Func<UInt128, UInt128, bool>? departed = null)
    {
        BoundaryFailure = GapDetailCode.BoundaryCapture;
        closed?.Clear();
        var plan = BuildBoundaryPlan(unmatched, deletion, resolve, checks, ref budget, watch, closed, departed);
        closed?.Clear();
        // The journal read has already completed. A later timeout during
        // physical verification must include its actual, possibly larger budget.
        if (plan != null) BoundaryFailure = null;
        else if (budget.Expired)
        {
            BoundaryFailure = GapDetailCode.BoundaryTimeLimit;
            if (source?.Batch == batch) source.RecordBoundaryTimeout(budget);
        }
        return plan;
    }

    private BoundaryPlan? FailBoundary(GapDetailCode stage)
    {
        BoundaryFailure = stage;
        return null;
    }

    private BoundaryPlan? BuildBoundaryPlan(HashSet<string> unmatched, bool deletion,
        Func<FileWrite, bool, string?> resolve, LateWriteChecks checks, ref ReadBudget budget,
        RootWatch? watch, Dictionary<UInt128, UInt128>? closed, Func<UInt128, UInt128, bool>? departed)
    {
        if (!CanVerifyBoundaries || !ReadBudget.CanGrow((long)records.Count * 320)) return null;
        BoundaryFailure = GapDetailCode.BoundaryScope;
        var roots = new Dictionary<UInt128, string>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var missing = new HashSet<string>(unmatched, StringComparer.Ordinal);
        UInt128 root = 0;
        // Keep matched, independent parents on the normal watch path.
        // A failed deletion match also needs every folded local tree and
        // each branch whose rename might have consumed a removal name.
        foreach (var ((id, extended), path) in locations)
        {
            if (budget.Expired || !extended) return null;
            if (path == null) continue;
            if (!names.Add(path)) return null;
            if (path.Length == 0 && watch?.Move?.Parent == id) root = id;
            if (missing.Remove(path) || id == root) roots.Add(id, path);
        }
        bool exterior = false;
        if (collapsed != null)
            foreach (var ((id, extended), path) in collapsed)
            {
                if (budget.Expired || !extended) return null;
                if (path == null) { exterior = true; continue; }
                if (!deletion || !names.Add(path)) return null;
                if (path.Length == 0)
                {
                    if (watch == null || id == 0) return null;
                    root = id;
                }
                missing.Remove(path);
                roots.Add(id, path);
            }
        if (missing.Count != 0) return null;
        Dictionary<UInt128, Entry>? links = null;
        HashSet<UInt128>? moveParents = null;
        UInt128 probeLink = 0;
        bool checkAliases = checks.Watch != null && unlinkParents == null;
        bool stable = deletion && root == 0 && terminals == 0 && checks.Watch == null;
        foreach (var entry in records)
        {
            if (budget.Expired) return null;
            if (entry.Child == root) return null;
            if (entry.Parent == root)
            {
                if (watch?.Move is { } move)
                {
                    // The only top-level edit is one move of a previously
                    // identified directory, possibly within the root.
                    const uint arrived = NewName | Close;
                    if (move.Parent != root || move.Child != entry.Child ||
                        entry.Reason is not (OldName or NewName or arrived) ||
                        entry.Attributes != FileAttributes.Directory)
                        return null;
                }
                else if ((entry.Reason & (OldName | NewName)) != 0) return null;
                if (locations.GetValueOrDefault((entry.Child, true)) is { } live)
                    roots.TryAdd(entry.Child, live);
            }
            if ((entry.Reason & HardLink) != 0)
            {
                // The history owns these final closes. Retire their full
                // parents even if a sibling already matched the watch.
                // Include the other children in the same physical proof.
                if (unlinkParents != null)
                {
                    if (!unlinkParents.TryGetValue(entry.Parent, out var owner)) return null;
                    roots.TryAdd(entry.Parent, owner);
                    continue;
                }
                // Only a resolved exterior parent can contribute a link.
                // Recheck every occurrence and live alias of these IDs
                // once the local members are known.
                if (!deletion || checks.Watch == null || entry.Reason != ClosedLink ||
                    entry.Attributes != FileAttributes.Archive ||
                    !locations.TryGetValue((entry.Parent, true), out var parent) ||
                    parent != null) return null;
                (links ??= []).TryAdd(entry.Child, default);
            }
            if ((entry.Attributes & FileAttributes.Directory) != 0)
            {
                // A moved ancestor could have changed the scope of even
                // an earlier write. Aggregate parent flags lose this fact
                // when ParsePage folds a removed directory into its parent.
                if (entry.Attributes != FileAttributes.Directory)
                {
                    // The only exceptional ID is a closed, already removed
                    // link in an independently proven top-level probe.
                    if (entry.Attributes != (FileAttributes.Directory | FileAttributes.ReparsePoint) ||
                        root == 0 || watch == null) return FailBoundary(GapDetailCode.BoundaryAttributes);
                    if (probeLink == 0)
                    {
                        if (!IsTransientRootProbe(new(root, true)
                                { DeletedSubtree = true, FirstChild = entry.Parent }, budget) ||
                            !TransientRootProbe.MatchBranch(watch.Value.Paths, budget))
                            return FailBoundary(GapDetailCode.BoundaryRoot);
                        probeLink = entry.Child;
                    }
                    if (entry.Child != probeLink) return FailBoundary(GapDetailCode.BoundaryAttributes);
                    continue;
                }
                if (entry.Reason == 0) return FailBoundary(GapDetailCode.BoundarySequence);
                if ((entry.Reason & (OldName | NewName)) != 0)
                {
                    stable = false;
                    // Collect every visit, including intermediate and
                    // already matched parents. An absent endpoint must
                    // later prove its entire temporary lifetime.
                    if (watch == null || checkAliases) return null;
                    if (!(moveParents ??= []).Add(entry.Parent)) continue;
                    if (!Known(entry.Parent) && deletion) continue;
                    if ((locations.GetValueOrDefault((entry.Parent, true)) ??
                        collapsed?.GetValueOrDefault((entry.Parent, true))) is not { } area ||
                        entry.Parent != root && !RepositoryLayout.OrdinaryPath(area)) return null;
                    roots.TryAdd(entry.Parent, area);
                }
                else if (entry.Reason != ClosedDelete &&
                    (entry.Reason & ~(Create | Basic | Close)) != 0)
                    return FailBoundary(GapDetailCode.BoundarySequence);
            }
            else if (deletion && (entry.Reason & (OldName | NewName)) != 0 &&
                locations.GetValueOrDefault((entry.Parent, true)) is { } path &&
                !Observation.IsMetadata(path))
                roots.TryAdd(entry.Parent, path);
        }
        // A move endpoint can itself be new. Anchor every such parent
        // before expanding the scopes, whether it survives or is removed.
        // Its exact creation, close and all uses are checked below.
        Dictionary<UInt128, uint>? createdParents = null;
        if (moveParents != null)
            foreach (var entry in records)
            {
                if (budget.Expired) return null;
                if (!moveParents.Contains(entry.Child) ||
                    !(createdParents ??= []).TryAdd(entry.Child, 0)) continue;
                if (entry.Reason != Create || entry.Attributes != FileAttributes.Directory ||
                    entry.Parent == root || (locations.GetValueOrDefault((entry.Parent, true)) ??
                        collapsed?.GetValueOrDefault((entry.Parent, true))) is not { } owner ||
                    !RepositoryLayout.OrdinaryPath(owner)) return FailBoundary(GapDetailCode.BoundaryAncestry);
                roots.TryAdd(entry.Parent, owner);
            }
        if (!AddTransientRoots(roots) || roots.Count == 0 || checkAliases && links == null) return null;

        // A new, surviving child directory may itself have children in
        // this batch. Include them even if the watch named that directory.
        var scopes = new HashSet<string>(roots.Values, StringComparer.Ordinal);
        foreach (var ((id, _), path) in locations)
        {
            if (budget.Expired) return null;
            if (path != null && Below(path, scopes)) roots.TryAdd(id, path);
        }

        // Follow explicit directory deletions backwards to the first
        // surviving parent. A missing edge, cycle or reuse after removal
        // leaves an unaccounted parent and invalidates the whole proof.
        BoundaryFailure = GapDetailCode.BoundaryAncestry;
        var removed = new HashSet<UInt128>();
        var members = new HashSet<UInt128>(roots.Keys);
        for (int i = records.Count - 1; i >= 0; i--)
        {
            var entry = records[i];
            if (budget.Expired || !Known(entry.Parent) && !removed.Contains(entry.Parent))
                return null;
            if (entry.Reason != ClosedDelete || entry.Attributes != FileAttributes.Directory)
                continue;
            if (Known(entry.Child) || !removed.Add(entry.Child)) return null;
            if (members.Contains(entry.Parent)) members.Add(entry.Child);
        }

        var nodes = new Dictionary<UInt128, BoundaryNode>();
        var observed = new HashSet<UInt128>();
        if (transients != null) observed.UnionWith(transients.Parents.Keys);
        HashSet<UInt128>? transit = null;
        Dictionary<UInt128, BoundaryDeparture>? departures = null;
        HashSet<UInt128>? destinations = null;
        foreach (var row in records)
        {
            if (budget.Expired) return null;
            // The exact root probe was checked above, including both
            // records carrying the reparse bit. Keep its CREATE and
            // CLOSE in the same lifetime proof as all other members.
            var entry = row.Child == probeLink && (row.Attributes & FileAttributes.ReparsePoint) != 0
                ? row with { Attributes = FileAttributes.Directory, Reason = row.Reason & ~0x100000u }
                : row;
            if (members.Contains(entry.Parent)) observed.Add(entry.Parent);
            else if (!roots.ContainsKey(entry.Child))
            {
                if (stable && departed != null && entry.Reason == NewName &&
                    locations.TryGetValue((entry.Parent, true), out var path) && path == null &&
                    nodes.TryGetValue(entry.Child, out var pending) && pending.Last == OldName &&
                    pending.Born && !pending.Moved && !pending.Directory && roots.ContainsKey(pending.Parent))
                {
                    if (!(departures ??= []).TryAdd(entry.Child, new(pending.Parent, entry.Parent)))
                        return null;
                    (destinations ??= []).Add(entry.Parent);
                }
                continue;
            }
            if (!nodes.TryGetValue(entry.Child, out var child))
            {
                if (entry.Parent == root && (entry.Reason & Create) != 0 &&
                    entry.Reason != Create) return null;
                bool directory = entry.Attributes == FileAttributes.Directory;
                if (Known(entry.Child) && (!directory || !roots.ContainsKey(entry.Child))) return null;
                // A directory cannot have children before its first CREATE.
                // Later records can repeat CREATE until the handle closes.
                if (directory && (entry.Reason & Create) != 0 && observed.Contains(entry.Child)) return null;
                nodes.Add(entry.Child, child = new(entry.Parent, directory));
            }
            if (entry.Attributes == FileAttributes.Normal || child.Clearing)
            {
                if (!deletion || entry.Parent == root || !child.ClearAndDelete(entry))
                    return FailBoundary(GapDetailCode.BoundaryAttributes);
                if (entry.Reason == Basic && !child.ViaTemporary)
                    (transit ??= []).Add(entry.Parent);
                continue;
            }
            // A new copy may be sparse only while its creating handle
            // accumulates BASIC. Require ordinary attributes at close.
            if (child.Born && !child.Directory && !child.Closed &&
                entry.Attributes == (FileAttributes.Archive | FileAttributes.SparseFile) &&
                (entry.Reason & (Create | Basic | Close)) == (Create | Basic))
                entry = entry with { Attributes = FileAttributes.Archive };
            if (entry.Attributes != (child.Directory ? FileAttributes.Directory : FileAttributes.Archive))
                return FailBoundary(GapDetailCode.BoundaryAttributes);
            if (child.Directory && child.Origin == root && child.Moved && entry.Reason == OldName)
                return FailBoundary(GapDetailCode.BoundaryRoot);
            if (!child.Directory && entry.Parent != child.Parent && !FileMove(child, entry.Parent))
                return null;
            if (!child.Add(entry, allowMove: true,
                verifiedUnlink: unlinkParents != null && entry.Reason == ClosedLink))
                return FailBoundary(GapDetailCode.BoundarySequence);
        }
        if (!observed.IsSupersetOf(roots.Keys)) return null;

        budget = budget.ForImport(roots.Count + nodes.Count + (links?.Count ?? 0) + (destinations?.Count ?? 0));
        HashSet<UInt128>? outside = null;
        if (exterior)
        {
            BoundaryFailure = GapDetailCode.BoundaryExterior;
            outside = DeletedOutside(checks.Outside, budget, members);
            if (outside == null || members.Overlaps(outside)) return null;
            // When combining local unlinks with folded exterior trees,
            // prove each exterior file's lifetime as well. No exterior
            // parent is a local root, so only confirmed losses can pass.
            if (unlinkParents != null)
            {
                foreach (var entry in records)
                {
                    if (budget.Expired) return null;
                    if (!outside.Contains(entry.Parent) || (entry.Attributes & FileAttributes.Directory) != 0)
                        continue;
                    if (Known(entry.Child) || removed.Contains(entry.Child)) return null;
                    if (!nodes.TryGetValue(entry.Child, out var child))
                        nodes.Add(entry.Child, child = new(entry.Parent, false));
                    if (child.Parent != entry.Parent || !child.Add(entry)) return null;
                }
                budget = budget.ForImport(roots.Count + nodes.Count);
            }
        }
        // An earlier use outside the branch can precede its discovery.
        // Every intermediate file parent must have participated in the
        // ordered proof above or in a complete, one-way departure.
        BoundaryFailure = GapDetailCode.BoundaryAncestry;
        foreach (var entry in records)
        {
            if (budget.Expired || destinations?.Contains(entry.Child) == true) return null;
            if (departures != null && departures.TryGetValue(entry.Child, out var move))
            {
                if (!move.Add(entry)) return null;
            }
            else if (nodes.TryGetValue(entry.Child, out var child) &&
                child.Parent != entry.Parent && !members.Contains(entry.Parent))
                return null;
            if (createdParents != null && !CheckCreatedParent(createdParents, entry)) return null;
        }
        if (outside != null) members.UnionWith(outside);
        if (destinations != null) members.UnionWith(destinations);

        BoundaryFailure = GapDetailCode.BoundaryParent;
        var changes = new List<PathChange>(scopes.Count);
        foreach (var (id, name) in roots)
        {
            if (budget.Expired || id != root && !RepositoryLayout.OrdinaryPath(name) ||
                !checks.Parent(new(name, 0, id, true))) return null;
            if (id != root && !Below(name, scopes)) changes.Add(new(name, ChangeKind.Removed));
        }
        List<UInt128> unseen = [];
        HashSet<string>? moved = null;
        if (!deletion || root != 0 || terminals != 0 || checks.Watch != null) closed = null;
        foreach (var (id, node) in nodes)
        {
            if (budget.Expired) return null;
            if (departures != null && departures.TryGetValue(id, out var move))
            {
                if (!move.Complete || nodes.ContainsKey(node.Parent) || !departed!(move.Destination, id))
                    return FailBoundary(GapDetailCode.BoundaryExterior);
                members.Add(id);
                continue;
            }
            // Unlike a move, a live, independent write need not have
            // closed. Reopen the exact single-link file below, retire its
            // whole parent and keep both IDs in the strict suffix check.
            if (!node.Closed && !(stable && node.OpenWrite && !node.Directory &&
                    roots.ContainsKey(node.Parent) && !nodes.ContainsKey(node.Parent)) || node.Clearing ||
                node.ViaTemporary && node.Last != ClosedDelete)
                return FailBoundary(GapDetailCode.BoundarySequence);
            members.Add(id);
            // ParsePage already withdrew writes, deletes and renames.
            if (!node.Directory && !node.Observed) unseen.Add(id);
            if (node.Last == ClosedDelete)
            {
                if (!checks.Gone(id)) return FailBoundary(GapDetailCode.BoundaryGone);
                continue;
            }
            if (!roots.TryGetValue(node.Parent, out var parent))
            {
                // A surviving parent can itself be new. Require its own
                // complete history and confirm its exact live location.
                if (!node.Directory || !roots.ContainsKey(id) ||
                    !locations.TryGetValue((node.Parent, true), out parent) || parent == null)
                    return FailBoundary(GapDetailCode.BoundaryAncestry);
                members.Add(node.Parent);
            }
            if (resolve(new(parent, id, node.Parent, true), node.Directory) is not { } name ||
                !(node.Parent == root ? !name.Contains('/') && RepositoryLayout.OrdinaryPath(name)
                    : DirectoryAncestry.Direct(parent, name)) ||
                (roots.TryGetValue(id, out var known) ? name != known : !names.Add(name)))
                return FailBoundary(GapDetailCode.BoundaryLive);
            // Only this exact ordinary file and physical parent were just
            // verified. A repeated bare close cannot repair an open write.
            if (!node.Directory && node.Last == Close) closed?.Add(id, node.Parent);
            if (node.Directory && node.Moved)
            {
                node.LiveName = name;
                (moved ??= new(StringComparer.OrdinalIgnoreCase)).Add(name);
            }
            else if (node.Parent == root)
            {
                node.LiveName = name;
                if (!roots.ContainsKey(id)) changes.Add(new(name, ChangeKind.Removed));
            }
        }
        BoundaryFailure = GapDetailCode.BoundaryAncestry;
        if (terminals != 0 && moved == null) return null;
        if (moveParents != null)
        {
            closed?.Clear();
            moved ??= new(StringComparer.OrdinalIgnoreCase);
            // A move before the first CREATE need not be in the file's
            // history. Check each live owner against the whole interval.
            if (unlinkParents != null)
                foreach (var id in unlinkParents.Keys)
                    if (budget.Expired || !Stable(id, moved)) return null;
            if (transit != null)
                foreach (var id in transit)
                    if (budget.Expired || !Stable(id, moved)) return null;
            // Even when every moved directory is gone, all former
            // endpoints must be anchored at stable, revoked parents.
            foreach (var id in moveParents)
            {
                UInt128 anchor = createdParents?.ContainsKey(id) == true ? nodes[id].Parent : id;
                if (budget.Expired || !Stable(anchor, moved)) return null;
            }
        }
        if (root != 0 && !(watch?.Move is { } origin
                ? nodes.TryGetValue(origin.Child, out var departing) && departing.Origin == root &&
                    departing.Directory && departing.Moved && departing.LiveName is { } target &&
                    MatchRootMove(origin.Name, target, watch!.Value, budget)
                : MatchRoot(root, watch!.Value, nodes, names, budget)))
            return FailBoundary(GapDetailCode.BoundaryRoot);
        AddTransientMembers(members);
        if (links != null && !CheckExteriorLinks(links, null, members, checks, budget))
            return FailBoundary(GapDetailCode.BoundaryExterior);
        BoundaryFailure = GapDetailCode.BoundarySuffix;
        return !budget.Expired && checks.Confirm(members, budget) && !budget.Expired
            ? new(changes, unseen, root != 0) : null;

        bool Known(UInt128 id) => locations.ContainsKey((id, true)) ||
            collapsed?.ContainsKey((id, true)) == true;

        bool Stable(UInt128 id, HashSet<string> moves) =>
            !nodes.ContainsKey(id) && roots.TryGetValue(id, out var path) &&
            !moves.Contains(path) && !Below(path, moves);

        bool FileMove(BoundaryNode file, UInt128 next)
        {
            if (file.Parent == root || next == root) return false;
            bool fromLive = roots.ContainsKey(file.Parent), toLive = roots.ContainsKey(next);
            if (!deletion && (file.Moved || !fromLive || !toLive)) return false;
            // Allow one visit to a disappearing directory. Bind it to one
            // surviving, revoked parent and require the file's entire life.
            if (!fromLive || !toLive)
            {
                UInt128 folder = fromLive ? next : file.Parent;
                if (fromLive == toLive || fromLive && file.ViaTemporary ||
                    !file.Born || !roots.ContainsKey(file.Origin) ||
                    !removed.Contains(folder) || !nodes.TryGetValue(folder, out var owner) ||
                    !owner.Directory || owner.Parent == root || !roots.ContainsKey(owner.Parent))
                    return false;
                file.ViaTemporary = true;
                (createdParents ??= []).TryAdd(folder, 0);
                (transit ??= []).Add(owner.Parent);
            }
            (transit ??= []).Add(file.Origin);
            if (fromLive) transit.Add(file.Parent);
            if (toLive) transit.Add(next);
            return true;
        }
    }

    // Every use must follow the parent's closed creation and precede
    // its optional removal. An absent parent also needs a proven DELETE.
    private static bool CheckCreatedParent(Dictionary<UInt128, uint> states, Entry entry)
    {
        const uint created = Create | Close;
        if (states.TryGetValue(entry.Parent, out uint state) && state != created) return false;
        if (!states.TryGetValue(entry.Child, out state)) return true;
        if ((state, entry.Reason) is not ((0, Create) or (Create, created) or (created, ClosedDelete)))
            return false;
        states[entry.Child] = entry.Reason;
        return true;
    }

    // At the watch root, retiring the entire parent would discard every
    // tracked sibling. Require the earlier ID's exact old name, an absent
    // source and a notification for the re-opened destination, in order.
    private static bool MatchRootMove(string old, string target, RootWatch watch, ReadBudget budget)
    {
        const StringComparison fold = StringComparison.OrdinalIgnoreCase;
        if (!RepositoryLayout.OrdinaryPath(old) || old.Contains('/') || old.Equals(target, fold))
            return false;
        ChangeKind? expected = null;
        bool arrived = false;
        foreach (var (name, kind) in watch.Paths)
        {
            if (budget.Expired) return false;
            if (name.Equals(old, fold))
            {
                if (name != old || expected != null) return false;
                if (kind == ChangeKind.Modified) continue;
                if (kind is not (ChangeKind.Removed or ChangeKind.RenamedFrom)) return false;
                expected = kind == ChangeKind.Removed ? ChangeKind.Added : ChangeKind.RenamedTo;
            }
            else if (name.Equals(target, fold))
            {
                if (name != target || !arrived && expected != kind ||
                    arrived && kind != ChangeKind.Modified) return false;
                arrived = true;
            }
            else if (name.Length > old.Length && name[old.Length] == '/' && name.StartsWith(old, fold))
            {
                if (expected != null || !name.StartsWith(old, StringComparison.Ordinal)) return false;
            }
            else if (!name.Contains('/') && kind != ChangeKind.Modified) return false;
        }
        return arrived && !budget.Expired && watch.Missing(old);
    }

    // Removing the empty path would discard every tracked sibling. Bind
    // pre-existing children to earlier physical names. For new temporary
    // children all names must be added, removed and independently absent.
    // The original watch paths remain in the live and pending invalidations.
    private static bool MatchRoot(UInt128 root, RootWatch watch,
        Dictionary<UInt128, BoundaryNode> nodes, HashSet<string> live, ReadBudget budget)
    {
        var added = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var removed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var descendants = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (path, kind) in watch.Paths)
        {
            if (budget.Expired) return false;
            int slash = path.IndexOf('/');
            if (slash >= 0)
            {
                var branch = path.AsSpan(0, slash);
                if (removed.GetAlternateLookup<ReadOnlySpan<char>>().Contains(branch) ||
                    added.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(branch, out var parent) &&
                        !branch.SequenceEqual(parent)) return false;
                var seen = descendants.GetAlternateLookup<ReadOnlySpan<char>>();
                if (!seen.Add(branch) && seen.TryGetValue(branch, out parent) &&
                    !branch.SequenceEqual(parent)) return false;
                continue;
            }
            if (!RepositoryLayout.OrdinaryPath(path) || removed.Contains(path)) return false;
            if (kind == ChangeKind.Modified) continue;
            if (kind == ChangeKind.Added)
            {
                if (descendants.Contains(path) || !added.Add(path)) return false;
            }
            else if (kind != ChangeKind.Removed || live.Contains(path) ||
                descendants.TryGetValue(path, out var old) && old != path ||
                !removed.Add(path) || !watch.Missing(path)) return false;
        }
        if (removed.Count == 0) return false;
        int temporary = 0;
        foreach (var (id, node) in nodes)
        {
            if (budget.Expired) return false;
            if (node.Parent != root) continue;
            if (node.LiveName is { } name)
            {
                if (node.Born && !Take(added, name)) return false;
            }
            else if (node.Born) temporary++;
            else if (!node.Directory || watch.Known == null ||
                !watch.Known.TryGetValue((id, true), out var old) ||
                old.Parent != root || !Take(removed, old.Path)) return false;
        }
        if (added.Count != temporary || removed.Count != temporary) return false;
        foreach (var name in removed)
            if (budget.Expired || !Take(added, name)) return false;
        return true;

        static bool Take(HashSet<string> names, string name) =>
            names.TryGetValue(name, out var exact) && exact == name && names.Remove(name);
    }
}

internal sealed partial class JournalFence
{
    internal bool ConfirmDeparture(UInt128 parent, UInt128 child)
    {
        var batch = new List<(string Location, FileIdentity Id)>(1);
        if (_layout == null || !ResolveDeleteParent(parent, batch)) return false;
        string root = batch[0].Location;
        return CheckDeleteScope(CollectionsMarshal.AsSpan(batch), null) &&
            ResolveChild(new("", child, parent, true), false, root) is { } name &&
            RepositoryLayout.OrdinaryPath(name);
    }
}
