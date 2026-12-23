using static FastGit.JournalFence;

namespace FastGit;

internal sealed partial class ImportedDirectories
{
    // A file can lose a name under a deleted directory and gain another
    // under a new one. Check every use of that ID, including those before
    // its first LINK and those under already matched watch parents.
    private bool CheckExteriorLinks(Dictionary<UInt128, Entry> files,
        IReadOnlySet<UInt128>? folded, HashSet<UInt128> members,
        LateWriteChecks checks, ReadBudget budget)
    {
        if (checks.Watch?.Outside is not { } verify ||
            !ReadBudget.CanGrow((long)records.Count * 320)) return false;
        var live = new HashSet<UInt128>();
        foreach (var entry in records)
        {
            if (budget.Expired || files.ContainsKey(entry.Parent)) return false;
            // A moved ancestor could have carried an entire subtree
            // across the watch boundary before its current ID lookup.
            if ((entry.Attributes & FileAttributes.Directory) != 0 &&
                (entry.Attributes != FileAttributes.Directory || entry.Reason == 0 ||
                entry.Reason != ClosedDelete && (entry.Reason & ~(Create | Basic | Close)) != 0))
                return false;
            if (!files.TryGetValue(entry.Child, out var prior)) continue;
            if (!ContinuesLink(prior, entry)) return false;
            files[entry.Child] = entry;
            if (folded?.Contains(entry.Parent) == true) continue;
            if (!locations.TryGetValue((entry.Parent, true), out var path) || path != null)
                return false;
            live.Add(entry.Parent);
        }

        LateWriteFailure = GapDetailCode.LateLinkIdentity;
        foreach (var (id, last) in files)
        {
            if (budget.Expired || !members.Add(id) || locations.ContainsKey((id, true)) ||
                folded?.Contains(id) == true || (last.Reason & Close) == 0) return false;
            // The original name may never have appeared in this journal
            // interval. Include every surviving alias's parent in the proof.
            if (last.Reason == ClosedDelete ? !checks.Gone(id) : !verify(id, live, budget))
                return false;
        }

        LateWriteFailure = GapDetailCode.LateLinkParent;
        // Follow creations back to stable exterior anchors. A surviving
        // child cannot outlive a deleted parent without a move. A folded
        // anchor itself has already been verified by DeletedOutside.
        for (int i = records.Count - 1; i >= 0; i--)
        {
            if (budget.Expired) return false;
            var entry = records[i];
            if (!live.Contains(entry.Child)) continue;
            if (entry.Attributes != FileAttributes.Directory || (entry.Reason & Create) == 0)
                return false;
            if (folded?.Contains(entry.Parent) == true)
            {
                if (collapsed?.ContainsKey((entry.Parent, true)) != true) return false;
            }
            else live.Add(entry.Parent);
        }

        // A pre-existing directory may have no creation in the batch.
        // Once used as a parent, it cannot subsequently be created.
        var created = new Dictionary<UInt128, BoundaryNode?>();
        foreach (var entry in records)
        {
            if (budget.Expired) return false;
            if (live.Contains(entry.Parent) && !created.TryAdd(entry.Parent, null) &&
                created[entry.Parent] is { Closed: false }) return false;
            if (!live.Contains(entry.Child)) continue;
            if (!live.Contains(entry.Parent) && folded?.Contains(entry.Parent) != true)
                return false;
            if (!created.TryGetValue(entry.Child, out var node))
            {
                if (entry.Reason != Create) return false;
                created.Add(entry.Child, node = new(entry.Parent, true));
            }
            if (node == null || node.Closed || node.Last == entry.Reason || !node.Add(entry))
                return false;
        }
        foreach (var id in live)
        {
            if (budget.Expired || created.GetValueOrDefault(id) is { Closed: false })
                return false;
            if (folded?.Contains(id) == true)
            {
                if (collapsed?.ContainsKey((id, true)) != true) return false;
                continue;
            }
            if (!members.Add(id) || locations.GetValueOrDefault((id, true)) != null ||
                !checks.Outside(id)) return false;
        }
        return !budget.Expired;
    }

    // USN accumulates data and attribute reasons while a handle is open.
    // A link can switch parents only between closed operations. Reusing
    // an ID after its final delete or creating it twice is ambiguous.
    private static bool ContinuesLink(Entry previous, Entry entry)
    {
        uint prior = previous.Reason, reason = entry.Reason;
        if (entry.Attributes != FileAttributes.Archive || prior == ClosedDelete) return false;
        bool pending = prior != 0 && (prior & Close) == 0;
        if (reason is ClosedLink or ClosedDelete) return !pending;
        if (reason == 0 || (reason & ~(Create | Data | Basic | Close)) != 0) return false;
        return pending ? previous.Parent == entry.Parent && (reason & prior) == prior &&
            (reason & Create) == (prior & Create) : prior == 0 || (reason & Create) == 0;
    }
}

internal sealed partial class JournalFence
{
    internal bool CheckExteriorFile(UInt128 id, HashSet<UInt128> parents, ReadBudget budget)
    {
        const int openReparsePoint = 0x00200000;
        using var file = OpenById(id, true, BackupSemantics | openReparsePoint);
        return WorktreeLinks.Outside(_root[4..], id, file, parents, budget);
    }
}
