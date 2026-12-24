using static FastGit.JournalFence;

namespace FastGit;

internal sealed partial class ImportedDirectories
{
    private const uint HardLink = 0x10000, ClosedLink = HardLink | Close;
    private enum LinkStep : byte { None, Created, Written, Closed, Old, New, Renamed, Linked, Unlinked, Deleted }
    internal readonly record struct LinkPrefix(UInt128 Parent, bool Unlinked);
    internal readonly record struct LinkWatch(List<PathChange> Paths,
        Func<FileWrite, ReadBudget, string[]?> Resolve,
        Func<UInt128, HashSet<UInt128>, ReadBudget, bool>? Outside = null,
        Func<IReadOnlyDictionary<UInt128, LinkPrefix>, ReadBudget, bool>? VerifyHistory = null);

    private static bool SplitPlacement(uint reason) =>
        reason is 0x102 or 0x80000102 or OldName or NewName || reason == (NewName | Close);

    // A local LINK may require a lookback over several MiB. Leave a
    // partial placement or a lone LINK for a foreground read before
    // consuming the watch. Complete create/link sequences stay cheap.
    internal bool NeedsLinkHistory(HashSet<string>? linkParents, ReadBudget budget)
    {
        if (linkParents == null || incompleteJournal) return false;
        if (!ReadBudget.CanGrow((long)records.Count * 96)) return true;
        var seen = new HashSet<UInt128>();
        HashSet<UInt128>? placed = null;
        foreach (var entry in records)
        {
            if (budget.Expired) return true;
            if (!locations.TryGetValue((entry.Parent, true), out var path) ||
                path == null || !linkParents.Contains(path) ||
                entry.Attributes != FileAttributes.Archive) continue;
            if (seen.Add(entry.Child) && (entry.Reason == ClosedLink || SplitPlacement(entry.Reason)))
                return true;
            if (entry.Reason == (NewName | Close)) (placed ??= []).Add(entry.Child);
            if (entry.Reason == ClosedLink && placed?.Contains(entry.Child) == true) return true;
        }
        return false;
    }

    // ReFS can report the name that survived a link operation, even if
    // another directory received the notification. Collect all affected
    // parents first, including any that the watch already matched.
    // The caller must confirm the combined IDs against input anchors and
    // the journal suffix, retire these parents, and discard directory views.
    internal bool CheckLateLinks(HashSet<UInt128> members, HashSet<string> parents,
        Func<FileWrite, bool, string?> resolveChild, LateWriteChecks checks, ReadBudget budget,
        IReadOnlySet<UInt128>? folded = null)
    {
        if (incompleteJournal || !ReadBudget.CanGrow((long)records.Count * 160)) return false;
        LateWriteFailure = GapDetailCode.LateLinkHistory;
        var linked = new Dictionary<UInt128, FileWrite>();
        Dictionary<UInt128, Entry>? exterior = null;
        foreach (var entry in records)
        {
            if (budget.Expired) return false;
            if ((entry.Reason & HardLink) == 0) continue;
            if (entry.Reason != ClosedLink || entry.Attributes != FileAttributes.Archive ||
                !locations.TryGetValue((entry.Parent, true), out var parent) &&
                folded?.Contains(entry.Parent) != true) return false;
            if (parent == null)
            {
                (exterior ??= []).TryAdd(entry.Child, default);
                continue;
            }
            if (!RepositoryLayout.OrdinaryPath(parent)) return false;
            if (linked.TryAdd(entry.Parent, new(parent, entry.Child, entry.Parent, true)) &&
                (!members.Add(entry.Parent) || !parents.Add(parent))) return false;
        }
        if (linked.Count == 0 && exterior == null) return false;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var parent in locations.Values)
            if (budget.Expired || parent != null && !names.Add(parent)) return false;
        if (collapsed != null)
            foreach (var parent in collapsed.Values)
                if (budget.Expired || parent != null && !names.Add(parent)) return false;
        if (exterior != null &&
            !CheckExteriorLinks(exterior, folded, members, checks, budget)) return false;
        if (linked.Count == 0) return !budget.Expired;
        LateWriteFailure = GapDetailCode.LateLinkHistory;

        // Other files can interleave freely. Keep each ID's complete
        // create/write/close sequence and reject any use after deletion.
        var files = new Dictionary<UInt128, (FileWrite File, LinkStep Step, bool Split)>();
        foreach (var entry in records)
        {
            if (budget.Expired) return false;
            if (!linked.TryGetValue(entry.Parent, out var owner)) continue;
            if (entry.Attributes != FileAttributes.Archive ||
                locations.ContainsKey((entry.Child, true))) return false;
            if (!files.TryGetValue(entry.Child, out var prior))
            {
                if (!members.Add(entry.Child)) return false;
                prior = (owner with { Child = entry.Child }, LinkStep.None, SplitPlacement(entry.Reason));
            }
            else if (prior.File.ParentId != entry.Parent) return false;
            var next = (prior.Step, entry.Reason) switch
            {
                (LinkStep.None, Create) => LinkStep.Created,
                (LinkStep.None or LinkStep.Created, 0x102) => LinkStep.Written,
                (LinkStep.None or LinkStep.Written, 0x80000102) => LinkStep.Closed,
                (LinkStep.None or LinkStep.Closed, OldName) => LinkStep.Old,
                (LinkStep.None or LinkStep.Old, NewName) => LinkStep.New,
                (LinkStep.None or LinkStep.New, NewName | Close) => LinkStep.Renamed,
                (LinkStep.None or LinkStep.Renamed, ClosedLink) => LinkStep.Unlinked,
                (LinkStep.Closed or LinkStep.Linked, ClosedLink) => LinkStep.Linked,
                // The previous temporary file may be deleted in this drain.
                (LinkStep.None or LinkStep.Linked, ClosedDelete) => LinkStep.Deleted,
                _ => LinkStep.None
            };
            if (next == LinkStep.None) return false;
            files[entry.Child] = (prior.File, next, prior.Split);
        }
        // An earlier use as a parent or an alias under any other parent
        // is a veto, even outside the worktree or below a deleted root.
        foreach (var entry in records)
            if (budget.Expired || linked.ContainsKey(entry.Child) || files.ContainsKey(entry.Parent) ||
                files.TryGetValue(entry.Child, out var file) && file.File.ParentId != entry.Parent)
                return false;

        LateWriteFailure = GapDetailCode.LateLinkParent;
        foreach (var file in linked.Values)
            if (budget.Expired || !checks.Parent(file)) return false;
        // The same two LINK records can leave one name or three. Only
        // a physical lookup can distinguish the two histories.
        HashSet<string>? added = null;
        Dictionary<UInt128, LinkPrefix>? prefix = null;
        foreach (var (file, step, split) in files.Values)
        {
            if (budget.Expired) return false;
            if (step is not (LinkStep.Linked or LinkStep.Deleted or LinkStep.Renamed or LinkStep.Unlinked) ||
                split && step is not (LinkStep.Renamed or LinkStep.Unlinked))
            {
                LateWriteFailure = GapDetailCode.LateLinkHistory;
                return false;
            }
            // A close at the start of a drain may finish a direct write
            // from the preceding drain. A LINK alone never proves loss.
            if (split || step == LinkStep.Unlinked)
            {
                (prefix ??= []).Add(file.Child, new(file.ParentId, step == LinkStep.Unlinked));
                if (step == LinkStep.Unlinked) continue;
            }
            LateWriteFailure = GapDetailCode.LateLinkIdentity;
            if (step == LinkStep.Deleted)
            {
                if (!checks.Gone(file.Child)) return false;
            }
            else if (resolveChild(file, false) is { } path)
            {
                if (!DirectoryRotation.Direct(file.Parent, path) || !names.Add(path)) return false;
            }
            else
            {
                if (step == LinkStep.Renamed || checks.Watch is not { } watch || budget.Expired ||
                    watch.Resolve(file, budget) is not { Length: >= 2 } links) return false;
                // Every live link must belong to this one verified parent
                // and have its own creation event in the original drain.
                // A recovered name cannot supply this evidence.
                foreach (string name in links)
                    if (budget.Expired || !DirectoryRotation.Direct(file.Parent, name) ||
                        !names.Add(name)) return false;
                added ??= AddedLinks(watch.Paths, parents, budget);
                if (added == null || !added.IsSupersetOf(links))
                {
                    LateWriteFailure = added == null ? GapDetailCode.LateWriteCapture :
                        GapDetailCode.LateLinkNotifications;
                    return false;
                }
            }
        }
        if (prefix != null)
        {
            LateWriteFailure = GapDetailCode.LateLinkHistory;
            if (budget.Expired || checks.Watch?.VerifyHistory is not { } verify || !verify(prefix, budget))
                return false;
        }
        return !budget.Expired;
    }

    private static HashSet<string>? AddedLinks(List<PathChange> paths, HashSet<string> parents,
        ReadBudget budget)
    {
        if (!ReadBudget.CanGrow((long)paths.Count * 64)) return null;
        var folders = parents.GetAlternateLookup<ReadOnlySpan<char>>();
        var added = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (path, kind) in paths)
        {
            if (budget.Expired) return null;
            if (kind == ChangeKind.Modified) continue;
            int slash = path.LastIndexOf('/');
            if (slash <= 0 || !folders.Contains(path.AsSpan(0, slash))) continue;
            if (kind == ChangeKind.Added) added.Add(path);
            else added.Remove(path);
        }
        return added;
    }
}
