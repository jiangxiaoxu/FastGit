namespace FastGit;

internal sealed partial class DeferredDeletes
{
    private sealed class RemovedDirectory(UInt128 parent)
    {
        internal readonly UInt128 Parent = parent;
        internal int Step;
    }

    // A final close can outlive the whole directory tree. Trace its parents
    // up to a surviving directory, then replay their exact lifetimes. Only
    // the active journal reader delivers file IDs, links and notifications.
    internal bool VerifyRemovedParents(long first, long start, JournalFence.Watermark end,
        JournalFence.ReadBudget budget, HashSet<UInt128> anchors,
        Func<long, ReadOnlyMemory<byte>> read, Func<UInt128, bool> outside,
        Func<JournalFence.Watermark?> query, out bool timedOut)
    {
        timedOut = false;
        int limit = budget.BeginHistory() + 1024 * 1024;
        if (first < end.First || first > start || start >= end.Next ||
            end.Next - first > limit || Count == 0) return false;
        Rewind();
        var removed = new Dictionary<UInt128, RemovedDirectory>();
        var reader = new JournalFence.HistoryReader(budget, read);
        long position = first;
        if (!Replay(end.Next, Collect, out timedOut) ||
            files.Values.Any(file => !file.Complete || !removed.ContainsKey(file.Parent) ||
                file.Kind is not (WriteKind.Direct or WriteKind.SparseCopy or
                    WriteKind.Overwritten or WriteKind.Timestamped))) return false;

        bool started = false;
        position = first;
        if (!Replay(end.Next, Check, out timedOut) ||
            removed.Values.Any(directory => directory.Step != 3)) return false;
        parents.ExceptWith(removed.Keys);
        if (parents.Count == 0) return false;
        foreach (var parent in parents)
            if (!InTime(out timedOut) || !outside(parent)) return false;

        // A new record can only disprove the sampled history. Never finish
        // a partial lifetime from the suffix or advance the real cursor.
        if (!InTime(out timedOut) || query() is not { } mark ||
            !mark.Covers(end) || mark.First > first) return false;
        if (mark.Next > end.Next &&
            (mark.Next - end.Next > limit ||
             !Replay(mark.Next, Check, out timedOut) ||
             query() is not { } latest || !latest.Covers(mark) || latest.First > first))
            return false;
        return InTime(out timedOut);

        // Never turn contradictory evidence into a deferred probe just
        // because a lookup or a record check finished at the deadline.
        bool InTime(out bool expired)
        {
            expired = budget.Expired;
            return !expired;
        }

        bool Replay(long through, JournalFence.HistoryReader.Accept check, out bool expired)
        {
            bool ok = reader.Replay(ref position, through, check, int.MaxValue);
            expired = reader.TimedOut;
            return ok;
        }

        bool Collect(long usn, UInt128 child, UInt128 parent, uint reason,
            uint source, FileAttributes attributes)
        {
            if (files.ContainsKey(parent)) return false;
            if (files.TryGetValue(child, out var file))
            {
                if (source != 0 || anchors.Contains(child) ||
                    !file.Record(usn, parent, reason, attributes)) return false;
                parents.Add(file.Parent);
            }
            if (!parents.Contains(child)) return true;
            if (source != 0 || attributes != FileAttributes.Directory ||
                reason != (Delete | Close) || parent == 0 ||
                !removed.TryAdd(child, new(parent))) return false;
            parents.Add(parent);
            return true;
        }

        bool Check(long usn, UInt128 child, UInt128 parent, uint reason,
            uint source, FileAttributes attributes)
        {
            if (removed.TryGetValue(parent, out var directory))
            {
                // Every named event must be inside its parent's lifetime,
                // including the unlink that preceded a parentless close.
                if (directory.Step != 2 || source != 0 ||
                    !files.ContainsKey(child) &&
                    (reason & (Link | OldName | NewName | Security | Reparse)) != 0)
                    return false;
            }
            if (removed.TryGetValue(child, out var current))
            {
                started = true;
                if (source != 0 || attributes != FileAttributes.Directory ||
                    parent != current.Parent || anchors.Contains(child) ||
                    anchors.Contains(parent)) return false;
                return current.Step++ switch
                {
                    0 => reason == Create,
                    1 => reason == (Create | Close),
                    2 => reason == (Delete | Close),
                    _ => false
                };
            }
            if (usn < start && !started) return true;
            bool folder = (attributes & FileAttributes.Directory) != 0;
            if (parents.Contains(child) || anchors.Contains(child) ||
                folder && (reason & (OldName | NewName | Reparse)) != 0) return false;
            return usn < end.Next ||
                !files.ContainsKey(child) && !files.ContainsKey(parent) &&
                !(folder && (reason & Create) != 0 && parents.Contains(parent));
        }
    }
}
