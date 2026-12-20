namespace FastGit;

internal sealed unsafe partial class JournalFence
{
    // ReFS can stop opening a directory after LINK | CLOSE without
    // reporting a directory delete. Prove where its children lived.
    // Never deliver replayed events to the active observers.
    private bool ConfirmTransientDirectories(IReadOnlyList<ParentId> candidates,
        Watermark start, Watermark end, byte[] buffer, ReadBudget budget,
        out ParentId failed)
    {
        failed = candidates[0];
        GapDetail = GapDetailCode.TransientInputUnavailable;
        if (_layout == null || VolumeFormat != "ReFS") return false;
        if (budget.Expired)
        {
            GapDetail = GapDetailCode.TransientTimeLimit;
            return false;
        }
        if (FileIdentity.At(_root) is not { } root ||
            _layout.InputAnchors(root.Volume) is not { } anchors) return false;
        GapDetail = null;
        bool verified = VerifyTransientDirectories(candidates, start, end, budget, anchors,
            position => ReadPage(_volume, start.Journal, position,
                buffer.AsSpan(0, PageSize), out int size)
                ? buffer.AsMemory(0, size) : default,
            OutsideWatch, () => Query(_volume), out failed, out var detail);
        // OutsideWatch can identify an in-scope parent or Git metadata.
        GapDetail ??= detail;
        return verified;
    }

    private sealed class TransientHistory(ParentId id)
    {
        internal readonly ParentId Id = id;
        internal UInt128 Outer;
        internal int Step;

        internal bool Record(UInt128 child, UInt128 parent, uint reason,
            FileAttributes attributes, bool current)
        {
            const uint create = 0x100, extend = 2, delete = 0x200;
            const uint link = 0x10000, close = 0x80000000;
            bool directory = child == Id.Value && parent == Outer &&
                attributes == FileAttributes.Directory;
            bool file = child == Id.FirstChild && parent == Id.Value &&
                attributes == FileAttributes.Archive;
            return Step++ switch
            {
                0 => directory && reason == create,
                1 => directory && reason == (create | close),
                2 => file && reason == create,
                3 => file && reason == (create | extend),
                4 => file && reason == (create | extend | close),
                5 => current && file && reason == (delete | close),
                6 => current && directory && reason == (link | close),
                _ => false
            };
        }
    }

    internal static bool VerifyTransientDirectories(IReadOnlyList<ParentId> candidates,
        Watermark start, Watermark end, ReadBudget budget, HashSet<UInt128> anchors,
        Func<long, ReadOnlyMemory<byte>> read, Func<UInt128, bool> outside,
        Func<Watermark?> query, out ParentId failed, out GapDetailCode? detail)
    {
        failed = default;
        detail = GapDetailCode.TransientInputUnavailable;
        if (candidates.Count == 0 || start.Next < 0 ||
            !end.Covers(start)) return false;
        detail = GapDetailCode.TransientHistoryMismatch;
        var members = new Dictionary<UInt128, TransientHistory>();
        var outers = new Dictionary<UInt128, ParentId>();
        foreach (var id in candidates)
        {
            failed = id;
            var history = new TransientHistory(id);
            if (!id.Extended || id.Value == 0 || id.FirstChild == 0 ||
                anchors.Contains(id.Value) || anchors.Contains(id.FirstChild) ||
                !members.TryAdd(id.Value, history) ||
                !members.TryAdd(id.FirstChild, history)) return false;
        }

        // All candidates share one replay of the pages already drained.
        // Only a missing birth can widen it, once, on the original deadline.
        budget.Extend();
        var historyReader = new HistoryReader(budget, read);
        int limit = budget.ReplayPages;
        ParentId problem = candidates[0];
        bool missingBirth = false;
        GapDetailCode? conflict = null;
        long first = start.Next, position = first;
        if (!Replay(end.Next, out failed, out detail))
        {
            if (!missingBirth || first <= end.First || !InTime(out detail))
                return false;
            // The first attempt can reach the last page before discovering
            // a missing birth. Allow one reread plus the bounded prefix.
            const int lookback = 512 * 1024;
            first = position = Math.Max(end.First, (first - lookback) & ~4095L);
            // Keep one spare page for the USN headers and unused space
            // when the next whole record does not fit.
            int prefixPages = (int)((start.Next - first + PageSize - 1) / PageSize);
            limit = 2 * limit + Math.Max(lookback / PageSize, prefixPages + 1);
            outers.Clear();
            foreach (var id in candidates) members[id.Value].Step = 0;
            if (!Replay(end.Next, out failed, out detail)) return false;
        }
        // A suffix can disprove a lifetime, never complete it. Return the
        // actual unresolved ID for an ordinary directory deletion race.
        foreach (var id in candidates)
            if (members[id.Value].Step != 7)
            {
                failed = id;
                detail = GapDetailCode.TransientHistoryMismatch;
                return false;
            }
        foreach (var (outer, id) in outers)
            if (!InTime(out detail) || !outside(outer))
            {
                failed = id;
                detail ??= GapDetailCode.DeleteParentUnavailable;
                return false;
            }
        if (!InTime(out detail) || Recheck(end, out detail) is not { } mark) return false;
        if (mark.Next > end.Next)
        {
            // The suffix was not part of the original drain. Bound this
            // one additional range by its span and the original deadline.
            if (mark.Next - end.Next > budget.BeginHistory())
            {
                detail = GapDetailCode.TransientHistoryWindow;
                return false;
            }
            limit = int.MaxValue;
            if (!Replay(mark.Next, out failed, out detail) ||
                Recheck(mark, out detail) == null) return false;
        }
        return InTime(out detail);

        bool InTime(out GapDetailCode? reason)
        {
            bool expired = budget.Expired;
            reason = expired ? GapDetailCode.TransientTimeLimit : null;
            return !expired;
        }

        Watermark? Recheck(Watermark previous, out GapDetailCode? reason)
        {
            reason = GapDetailCode.TransientInputUnavailable;
            if (query() is not { } current) return null;
            reason = GapDetailCode.TransientSuffixChanged;
            if (!current.Covers(previous) || current.First > first) return null;
            reason = null;
            return current;
        }

        bool Replay(long through, out ParentId unresolved, out GapDetailCode? reason)
        {
            problem = candidates[0];
            missingBirth = false;
            conflict = null;
            bool ok = historyReader.Replay(ref position, through, Check, limit);
            unresolved = problem;
            if (ok) reason = null;
            else if (historyReader.TimedOut) reason = GapDetailCode.TransientTimeLimit;
            else if (missingBirth || historyReader.Exceeded(limit))
                reason = GapDetailCode.TransientHistoryWindow;
            else reason = conflict ?? GapDetailCode.TransientInputUnavailable;
            return ok;
        }

        // A malformed or unreadable page can fail before Record sees a conflict.
        bool Check(long usn, UInt128 child, UInt128 parent, uint reason,
            uint source, FileAttributes attributes)
        {
            if (Record(usn, child, parent, reason, source, attributes)) return true;
            conflict ??= usn >= end.Next
                ? GapDetailCode.TransientSuffixChanged : GapDetailCode.TransientHistoryMismatch;
            return false;
        }

        bool Record(long usn, UInt128 child, UInt128 parent, uint reason,
            uint source, FileAttributes attributes)
        {
            const uint create = 0x100, delete = 0x200, security = 0x800;
            const uint rename = 0x3000, link = 0x10000, reparse = 0x100000;
            if (members.TryGetValue(child, out var history))
            {
                problem = history.Id;
                if (source != 0) return false;
                if (history.Step == 0)
                {
                    if (child != history.Id.Value || reason != create)
                    {
                        missingBirth = true;
                        return false;
                    }
                    if (parent == 0 || members.ContainsKey(parent)) return false;
                    if (anchors.Contains(parent))
                    {
                        conflict = GapDetailCode.DeleteParentInScope;
                        return false;
                    }
                    history.Outer = parent;
                    outers.TryAdd(parent, history.Id);
                }
                return history.Record(child, parent, reason, attributes,
                    usn >= start.Next && usn < end.Next);
            }
            if (members.TryGetValue(parent, out history))
            {
                problem = history.Id;
                return false;
            }
            bool folder = (attributes & FileAttributes.Directory) != 0;
            // An older, unrelated move before the first birth cannot
            // move any member. Keep the veto for the entire active read.
            if (folder && (reason & (rename | reparse)) != 0 &&
                (usn >= start.Next || outers.Count != 0)) return false;
            // A replacement of a missing input directory would leave a
            // newly created anchor, even if it also created descendants.
            // During the lookup itself reject any new sibling as well.
            if (usn >= end.Next && folder && (reason & create) != 0 &&
                outers.ContainsKey(parent)) return false;
            if (outers.TryGetValue(child, out var owner)) problem = owner;
            else if (usn < start.Next || !anchors.Contains(child)) return true;
            return folder && (reason & (create | delete | security | link)) == 0;
        }
    }
}
