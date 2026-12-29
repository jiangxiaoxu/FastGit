using System.Numerics;
using static FastGit.JournalFence;

namespace FastGit;

internal sealed partial class ImportedDirectories
{
    // Reopening the children of a large directory move can race further
    // writes in a sibling tree. Only extend a scope we already retired.
    // The original drain must stand on its own except for files born in
    // that drain whose final deletion can now be physically confirmed.
    private bool ContinueBoundary(HistoryReader history, long from, long through,
        Dictionary<UInt128, string> roots, Dictionary<UInt128, BoundaryNode> nodes,
        HashSet<string> moved, HashSet<UInt128> members, HashSet<string> names,
        HashSet<UInt128>? unresolved, List<UInt128> unseen,
        Func<FileWrite, bool, string?> resolve, LateWriteChecks checks, ReadBudget budget)
    {
        if (!ReadBudget.CanGrow((through - from) * 6)) return false;
        var outside = new HashSet<UInt128>();
        var fresh = new HashSet<UInt128>();
        var parents = new Dictionary<UInt128, uint>();
        var touched = new Dictionary<UInt128, BoundaryNode>();
        var tail = new List<Entry>();
        if (!history.Replay(ref from, through, Record, int.MaxValue) || touched.Count == 0)
            return false;

        // Check every use, including records under unrelated parents
        // before the first local appearance. An existing participant
        // needs its entire single-parent lifetime, starting at CREATE.
        foreach (var entry in records)
        {
            if (budget.Expired || fresh.Contains(entry.Child) || fresh.Contains(entry.Parent) ||
                !CheckCreatedParent(parents, entry) ||
                touched.TryGetValue(entry.Child, out var file) && !ContinueFile(file, entry))
                return false;
        }
        foreach (var entry in tail)
        {
            if (budget.Expired || touched.TryGetValue(entry.Parent, out var owner) &&
                (!owner.Directory || owner.Last != (Create | Close)) ||
                !ContinueFile(touched[entry.Child], entry)) return false;
        }

        // A replacement can reuse its predecessor's name. Verify every
        // retirement before inserting any new spelling in the shared set.
        foreach (var (id, node) in touched)
        {
            if (budget.Expired) return false;
            // ParsePage and the original plan already cover every earlier ID.
            if (!node.Directory && fresh.Contains(id)) unseen.Add(id);
            if (node.Last != ClosedDelete) continue;
            if (!checks.Gone(id)) return false;
            unresolved?.Remove(id);
            if (nodes.TryGetValue(id, out var old) && old.LiveName != null)
                names.Remove(old.LiveName);
        }
        // The creation order puts a new directory before its first child.
        // Never promote a parent solely because it was in the veto set.
        foreach (var entry in tail)
        {
            if (budget.Expired) return false;
            var node = touched[entry.Child];
            if (node.LiveName != null || node.Last == ClosedDelete) continue;
            if (!node.Closed && (!node.OpenWrite || node.Directory)) return false;
            string? parent = roots.GetValueOrDefault(entry.Parent) ??
                touched.GetValueOrDefault(entry.Parent)?.LiveName;
            if (parent == null ||
                resolve(new(parent, entry.Child, entry.Parent, true), node.Directory) is not { } name ||
                !DirectoryAncestry.Direct(parent, name) ||
                (nodes.TryGetValue(entry.Child, out var old) ? name != old.LiveName : !names.Add(name)))
                return false;
            node.LiveName = name;
        }
        return !budget.Expired;

        bool Record(long _, UInt128 child, UInt128 parent, uint reason, uint source, FileAttributes attributes)
        {
            if (budget.Expired || !SafeSuffixRecord(child, parent, reason, source, attributes))
                return false;
            if (!members.Contains(parent))
            {
                if (members.Contains(child)) return false;
                outside.Add(child);
                outside.Add(parent);
                return true;
            }
            if (roots.TryGetValue(parent, out var path))
            {
                if (moved.Contains(path) || Below(path, moved)) return false;
                if (nodes.TryGetValue(parent, out var folder))
                {
                    if (!folder.Directory || !folder.Born || folder.Moved || folder.Last != (Create | Close))
                        return false;
                    parents.TryAdd(parent, 0);
                }
            }
            else if (!fresh.Contains(parent) || !touched[parent].Directory) return false;
            if (!touched.ContainsKey(child))
            {
                if (members.Add(child))
                {
                    if (outside.Contains(child) || reason != Create) return false;
                    fresh.Add(child);
                }
                else if (!nodes.TryGetValue(child, out var file) || file.Directory || !file.Born ||
                    file.Parent != parent || file.Last == ClosedDelete) return false;
                touched.Add(child, new(parent, attributes == FileAttributes.Directory));
            }
            tail.Add(new(parent, child, true, reason, attributes));
            return true;
        }
    }

    // Only a closed creation can introduce a new directory. A file may
    // keep accumulating data one bit at a time or complete a same-parent
    // rename. The original move proof already rejected incomplete renames.
    private static bool ContinueFile(BoundaryNode node, Entry entry)
    {
        uint reason = entry.Reason;
        bool allowed = node.Last switch
        {
            0 => reason == Create,
            _ when node.Directory => node.Last == Create && reason == (Create | Close),
            OldName => reason == NewName,
            NewName => reason == (NewName | Close),
            _ when node.Closed => reason is ClosedDelete or OldName ||
                (reason & ~Data) == 0 && BitOperations.IsPow2(reason),
            _ => reason == (node.Last | Close) || reason == (node.Last | ClosedDelete) ||
                (reason & ~(Create | Data)) == 0 && (reason & node.Last) == node.Last &&
                BitOperations.IsPow2(reason ^ node.Last)
        };
        return allowed && node.Add(entry, local: true);
    }
}
