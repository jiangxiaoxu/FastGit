namespace FastGit;

internal sealed partial class DeferredDeletes
{
    private sealed class DirectoryHistory(UInt128 parent)
    {
        internal UInt128 Parent = parent;
        internal int Step;
    }

    // During the file replay, every removed parent adds its own parent
    // to the search. Directory deletions proceed from the leaves up, so
    // one pass discovers every edge, even across pages and shared paths.
    private Dictionary<UInt128, DirectoryHistory>? removed;

    // Check all lifetimes in a second pass, with the complete forest in
    // hand. A file may have a surviving parent of its own, or share one
    // with any number of vanished trees. Every survivor must be exterior.
    internal bool VerifyRemovedParents(long first, long start, JournalFence.Watermark end,
        JournalFence.ReadBudget budget, int maxHistory, HashSet<UInt128> anchors,
        Func<long, ReadOnlyMemory<byte>> read, Func<HashSet<UInt128>, bool> outside,
        Func<JournalFence.Watermark?> query, out bool timedOut)
    {
        timedOut = false;
        int limit = maxHistory + 1024 * 1024;
        if (first < end.First || !WithinHistory(first, start, end.Next, maxHistory) ||
            CheckMoves || removed is not { Count: > 0 } directories ||
            files.Values.Any(file => !file.Complete) || anchors.Overlaps(files.Keys) ||
            anchors.Overlaps(parents)) return false;

        parents.ExceptWith(directories.Keys);
        if (parents.Count == 0) return false;
        foreach (var id in parents) directories.Add(id, new(0));

        bool started = false;
        var reader = new JournalFence.HistoryReader(budget, read);
        long position = first;
        if (!Replay(end.Next, out timedOut)) return false;
        foreach (var (id, directory) in directories)
            if (directory.Step != (parents.Contains(id) ? 2 : 3)) return false;
        if (!InTime(out timedOut) || !outside(parents)) return false;

        // A new record can only disprove the sampled history. Never finish
        // a partial lifetime from the suffix or advance the real cursor.
        if (!InTime(out timedOut) || query() is not { } mark ||
            !mark.Covers(end) || mark.First > first) return false;
        if (mark.Next > end.Next &&
            (mark.Next - end.Next > limit ||
             !Replay(mark.Next, out timedOut) ||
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

        bool Replay(long through, out bool expired)
        {
            bool ok = reader.Replay(ref position, through, Check, int.MaxValue);
            expired = reader.TimedOut;
            return ok;
        }

        bool Check(long usn, UInt128 child, UInt128 parent, uint reason,
            uint source, FileAttributes attributes)
        {
            bool suffix = usn >= end.Next;
            bool folder = (attributes & FileAttributes.Directory) != 0;
            bool file = files.ContainsKey(child);
            if (file && suffix || files.ContainsKey(parent)) return false;
            if (directories.TryGetValue(parent, out var directory))
            {
                // An exterior survivor may predate the read. Once used as
                // a parent, even a later CREATE for the same ID is a veto.
                if (parents.Contains(parent))
                {
                    if (directory.Step == 0) directory.Step = 2;
                    if (suffix && folder && (reason & Create) != 0) return false;
                }
                else if (source != 0 || !file &&
                    (reason & (Link | OldName | NewName | Security | Reparse)) != 0)
                    return false;
                if (directory.Step != 2)
                {
                    MissingStart = directory.Step == 0;
                    return false;
                }
            }
            if (directories.TryGetValue(child, out var current))
            {
                started = true;
                if (suffix || source != 0 || attributes != FileAttributes.Directory ||
                    parent == 0 || parent == child || anchors.Contains(parent)) return false;
                if (current.Parent == 0)
                {
                    if (directory != null && !parents.Contains(parent)) return false;
                    current.Parent = parent;
                }
                if (parent != current.Parent) return false;
                if (current.Step == 0 && reason != Create)
                {
                    MissingStart = reason == (Create | Close) ||
                        reason == (Delete | Close) && !parents.Contains(child);
                    return false;
                }
                return current.Step++ switch
                {
                    0 => reason == Create,
                    1 => reason == (Create | Close),
                    2 => reason == (Delete | Close) && !parents.Contains(child),
                    _ => false
                };
            }
            started |= file;
            if (usn < start && !started) return true;
            return !anchors.Contains(child) &&
                !(folder && (reason & (OldName | NewName | Reparse)) != 0);
        }
    }
}
