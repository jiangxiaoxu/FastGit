using System.Runtime.InteropServices;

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
            OutsideWatch, moves => CheckTransientMoves(moves, anchors, root.Volume, budget),
            () => Query(_volume), out failed, out var detail);
        // OutsideWatch can identify an in-scope parent or Git metadata.
        GapDetail ??= detail;
        return verified;
    }

    // A renamed directory can have vanished by the time we look. Its
    // surviving parent must be disjoint from every watched directory,
    // and neither side may have moved into or out of the other.
    private bool CheckTransientMoves(TransientMoves moves, HashSet<UInt128> anchors,
        ulong volume, ReadBudget budget)
    {
        var batch = new List<(string Location, FileIdentity Id)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        FileIdentity? Identify(string path) => budget.Expired ? null : FileIdentity.At(path);
        bool Stable(UInt128 id) => !budget.Expired && ResolveDeleteParent(id, batch) &&
            batch[^1].Id.Volume == volume &&
            DirectoryAncestry.Unmoved(batch[^1].Location, batch[^1].Id, moves.Changed, Identify, seen);

        foreach (var (outer, parent) in moves.Outers)
            if (budget.Expired || !ResolveDeleteParent(outer, batch) ||
                batch[^1].Id.Volume != volume ||
                Path.GetDirectoryName(batch[^1].Location) is not { } direct ||
                Identify(direct) != new FileIdentity(volume, parent)) return false;
        foreach (var parent in moves.Parents)
            if (!Stable(parent)) return false;
        if (!CheckDeleteScope(CollectionsMarshal.AsSpan(batch), null)) return false;

        var watched = new HashSet<UInt128>(anchors);
        foreach (string path in new[] { _root, _layout!.GitDir, _layout.CommonDir })
        {
            if (Identify(path) is not { } id) return false;
            if (id.Volume == volume) watched.Add(id.Id);
        }
        // Check the inverse containment as well, including physical
        // ancestors of an input that currently has no file.
        moves.Changed.UnionWith(moves.Parents);
        seen.Clear();
        foreach (var id in watched)
            if (!Stable(id)) return false;
        return true;
    }

    internal sealed class TransientMoves
    {
        internal readonly HashSet<UInt128> Changed = [], Parents = [];
        internal readonly Dictionary<UInt128, UInt128> Outers = [];
        private readonly Dictionary<UInt128, UInt128> births = [];
        private UInt128 last, owner;
        private uint next;
        internal bool Pending => next != 0;
        internal bool Required { get; private set; }

        // Only an unused ID born after the final earlier move can be
        // bound to an exterior parent. Require adjacent CREATE and CLOSE.
        internal void Before(UInt128 child, UInt128 parent, uint reason, uint source,
            FileAttributes attributes, HashSet<UInt128> seen)
        {
            births.Remove(child);
            bool directory = source == 0 && child != 0 && child != parent &&
                parent != 0 && attributes == FileAttributes.Directory;
            if (directory && reason == 0x80000100 && child == last && parent == owner)
                births.Add(child, parent);
            last = directory && reason == 0x100 && !seen.Contains(child) ? child : 0;
            owner = parent;
        }

        internal void Invalidate(UInt128 child) => births.Remove(child);

        internal bool Bind(UInt128 outer)
        {
            if (!births.TryGetValue(outer, out var parent)) return false;
            Outers.Add(outer, parent);
            Parents.Add(parent);
            return true;
        }

        // Before any birth even a cross-parent move must finish. After
        // all lifetimes finish, only a complete in-place rename qualifies.
        internal bool Move(UInt128 child, UInt128 parent, uint reason, uint source,
            FileAttributes attributes, bool earlier, bool outer)
        {
            const uint old = 0x1000, renamed = 0x2000, reparse = 0x100000, close = 0x80000000;
            if (source != 0 || parent == 0 || child == 0 || parent == child ||
                outer && births.GetValueOrDefault(child) != parent) return false;
            Required = true;
            if (earlier) births.Clear();
            else Parents.Add(parent);
            if (Pending && (last != child || next != reason ||
                owner != parent && !(earlier && reason == renamed))) return false;
            if (attributes == FileAttributes.Directory &&
                (Pending ? (reason & reparse) == 0 : reason == old))
                next = reason == old ? renamed : reason == renamed ? renamed | close : 0;
            else if (earlier && attributes == (FileAttributes.Directory | FileAttributes.ReparsePoint) &&
                (Pending || (reason & close) == 0) &&
                ((reason & ~close) == reparse || (reason & ~close) == (reparse | 0x100)))
                next = Pending ? 0 : reason | close;
            else return false;
            last = Pending ? child : 0;
            owner = parent;
            return true;
        }
    }

    // A file can be reopened or renamed any number of times, but every
    // handle and rename must finish before the next operation on its ID.
    private sealed class TransientFile
    {
        private RefsWrites writes;
        private uint rename;
        internal bool Deleted { get; private set; }

        internal bool Record(uint reason, bool current)
        {
            const uint create = 0x100, delete = 0x200;
            const uint oldName = 0x1000, newName = 0x2000, close = 0x80000000;
            if (Deleted) return false;
            if (rename != 0)
            {
                if (reason != (rename == oldName ? newName : newName | close)) return false;
                rename = rename == oldName ? newName : 0;
                return true;
            }
            if (reason == oldName)
            {
                rename = oldName;
                return writes.IsClosed;
            }
            if ((reason & delete) != 0)
            {
                if (!current || (reason & close) == 0) return false;
                // ReFS can delete on the creating handle's first close.
                // Apart from DELETE, the close must repeat its exact writes.
                if (reason != (delete | close) && ((reason & create) == 0 ||
                    !writes.Accept(reason & ~delete, FileAttributes.Archive))) return false;
                Deleted = writes.IsClosed && writes.HasData;
                return Deleted;
            }
            return writes.Accept(reason, FileAttributes.Archive);
        }
    }

    private sealed class TransientHistory(ParentId id)
    {
        internal readonly ParentId Id = id;
        internal UInt128 Outer;
        private readonly Dictionary<UInt128, TransientFile> files = [];
        private int pending;
        private int step;
        internal bool Started => step != 0;
        internal bool Complete => step == 3;

        internal bool Record(UInt128 child, UInt128 parent, uint reason,
            FileAttributes attributes, bool current)
        {
            const uint create = 0x100, link = 0x10000, close = 0x80000000;
            if (child == Id.Value)
            {
                if (parent != Outer || attributes != FileAttributes.Directory) return false;
                return step++ switch
                {
                    0 => reason == create,
                    1 => reason == (create | close),
                    2 => current && reason == (link | close) && pending == 0 &&
                        files.ContainsKey(Id.FirstChild),
                    _ => false
                };
            }
            if (step != 2 || parent != Id.Value || attributes != FileAttributes.Archive)
                return false;
            if (!files.TryGetValue(child, out var file))
            {
                if (reason != create) return false;
                files.Add(child, file = new());
                pending++;
            }
            if (!file.Record(reason, current)) return false;
            if (file.Deleted) pending--;
            return true;
        }
    }

    internal static bool VerifyTransientDirectories(IReadOnlyList<ParentId> candidates,
        Watermark start, Watermark end, ReadBudget budget, HashSet<UInt128> anchors,
        Func<long, ReadOnlyMemory<byte>> read, Func<UInt128, bool> outside,
        Func<TransientMoves, bool>? confirmMoves, Func<Watermark?> query,
        out ParentId failed, out GapDetailCode? detail)
    {
        failed = default;
        detail = GapDetailCode.TransientInputUnavailable;
        if (candidates.Count == 0 || start.Next < 0 || !end.Covers(start) ||
            !ReadBudget.CanGrow((long)budget.Records * 256)) return false;
        detail = GapDetailCode.TransientHistoryMismatch;
        var members = new Dictionary<UInt128, TransientHistory>();
        var outers = new Dictionary<UInt128, ParentId>();
        var moves = new TransientMoves();
        int completed = 0;
        // Discover other children as their CREATE arrives. An earlier
        // appearance in either role elsewhere disqualifies the whole ID.
        var unrelated = new HashSet<UInt128>();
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
            unrelated.Clear();
            members.Clear();
            moves = new();
            completed = 0;
            foreach (var id in candidates)
                members[id.Value] = members[id.FirstChild] = new(id);
            if (!Replay(end.Next, out failed, out detail)) return false;
        }
        // A suffix can disprove a lifetime, never complete it. Return the
        // actual unresolved ID for an ordinary directory deletion race.
        foreach (var id in candidates)
            if (!members[id.Value].Complete)
            {
                failed = id;
                detail = GapDetailCode.TransientHistoryMismatch;
                return false;
            }
        foreach (var (outer, id) in outers)
        {
            if (moves.Required && !moves.Bind(outer))
            {
                failed = id;
                detail = GapDetailCode.TransientHistoryMismatch;
                return false;
            }
            if (!InTime(out detail) || !outside(outer))
            {
                failed = id;
                detail ??= GapDetailCode.DeleteParentUnavailable;
                return false;
            }
        }
        if (moves.Required)
        {
            detail = GapDetailCode.TransientHistoryMismatch;
            if (moves.Pending || moves.Parents.Overlaps(moves.Changed) ||
                moves.Parents.Overlaps(anchors) || confirmMoves == null ||
                !InTime(out detail) || !confirmMoves(moves))
            {
                detail ??= GapDetailCode.TransientHistoryMismatch;
                return false;
            }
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
            bool known = members.TryGetValue(child, out var history);
            bool folder = (attributes & FileAttributes.Directory) != 0;
            bool current = usn >= start.Next && usn < end.Next;
            if (moves.Required && usn >= end.Next && (folder || moves.Parents.Contains(child)))
                return false;
            if (current && first == start.Next)
            {
                moves.Changed.Add(child);
                bool earlier = outers.Count == 0;
                if (moves.Pending || folder && (reason & (rename | reparse)) != 0)
                {
                    if (known || members.ContainsKey(parent) || anchors.Contains(child) ||
                        anchors.Contains(parent) || !earlier && completed != candidates.Count ||
                        !moves.Move(child, parent, reason, source, attributes, earlier,
                            outers.ContainsKey(child))) return false;
                    unrelated.Add(child);
                    unrelated.Add(parent);
                    return true;
                }
                if (earlier) moves.Before(child, parent, reason, source, attributes, unrelated);
                else if (!outers.ContainsKey(child)) moves.Invalidate(child);
            }
            if (known || members.TryGetValue(parent, out history))
            {
                problem = history!.Id;
                if (source != 0 || child == 0 || child == parent) return false;
                if (!history.Started)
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
                if (!known)
                {
                    if (parent != history.Id.Value || anchors.Contains(child) ||
                        unrelated.Contains(child) || outers.ContainsKey(child)) return false;
                    members.Add(child, history);
                }
                if (!history.Record(child, parent, reason, attributes, current)) return false;
                if (history.Complete) completed++;
                return true;
            }
            if (usn < end.Next)
            {
                unrelated.Add(child);
                unrelated.Add(parent);
            }
            // A suffix or a read that needed a lookback cannot use
            // the fresh-parent proof for a directory move.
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
