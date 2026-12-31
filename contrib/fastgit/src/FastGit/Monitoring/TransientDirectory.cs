using System.Runtime.InteropServices;

namespace FastGit;

internal sealed unsafe partial class JournalFence
{
    // ReFS can stop opening a directory after LINK | CLOSE without
    // reporting a directory delete. Prove where its children lived.
    // Never deliver replayed events to the active observers.
    private bool ConfirmTransientDirectories(IReadOnlyList<ParentId> candidates,
        Watermark start, Watermark end, byte[] buffer, ReadBudget budget,
        TransientScope? scope, out ParentId failed)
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
        bool CheckParent(UInt128 parent)
        {
            var batch = new List<(string Location, FileIdentity Id)>(1);
            return ResolveDeleteParent(parent, batch) && batch[0].Id.Volume == root.Volume &&
                CheckDeleteScope(CollectionsMarshal.AsSpan(batch), null, scope);
        }
        GapDetail = null;
        bool verified = VerifyTransientDirectories(candidates, start, end, budget, anchors,
            position => ReadPage(_volume, start.Journal, position,
                buffer.AsSpan(0, PageSize), out int size)
                ? buffer.AsMemory(0, size) : default,
            CheckParent, scope == null ? null :
                moves => CheckTransientMoves(moves, anchors, root.Volume, budget),
            () => Query(_volume), out failed, out var detail, scope);
        // The physical lookup can identify a protected parent or Git metadata.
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
    private sealed class TransientFile(UInt128 origin = default, long birth = 0)
    {
        private const uint OldName = 0x1000, NewName = 0x2000, Close = 0x80000000;
        private enum Phase : byte { Writing, Old, New, Returning, Returned, Clearing, Cleared, Deleted }
        private RefsWrites writes;
        private Phase phase;
        internal readonly UInt128 Origin = origin;
        internal bool Deleted => phase == Phase.Deleted;

        // An unclaimed source is only a possibility. The destination's
        // NEW_NAME must follow a complete write and OLD_NAME on this ID.
        internal bool Source(UInt128 parent, uint reason, uint source, FileAttributes attributes)
        {
            if (parent != Origin || source != 0 || attributes != FileAttributes.Archive ||
                phase != Phase.Writing) return false;
            if (reason != OldName) return writes.Accept(reason, attributes);
            phase = Phase.Old;
            return writes.IsClosed && writes.HasData;
        }

        internal bool Arrives(long opened, uint reason) =>
            birth > opened && phase == Phase.Old && reason == NewName;

        // A replacement may move the first file back to its original
        // parent, clear Archive and then delete it. No other destination,
        // attribute change or intermediate write is covered.
        internal bool Return(UInt128 parent, uint reason, FileAttributes attributes, bool current)
        {
            const uint basic = 0x8000, removed = 0x80000200;
            const uint renamed = NewName | Close, cleared = basic | Close;
            if (Origin == 0 || parent != Origin) return false;
            phase = (phase, reason, attributes) switch
            {
                (Phase.Old, NewName, FileAttributes.Archive) => Phase.Returning,
                (Phase.Returning, renamed, FileAttributes.Archive) => Phase.Returned,
                (Phase.Returned, basic, FileAttributes.Normal) => Phase.Clearing,
                (Phase.Clearing, cleared, FileAttributes.Normal) => Phase.Cleared,
                (Phase.Cleared, removed, FileAttributes.Normal) when current => Phase.Deleted,
                _ => Phase.Writing
            };
            return phase != Phase.Writing;
        }

        internal bool Record(uint reason, bool current)
        {
            const uint create = 0x100, delete = 0x200;
            if (phase is Phase.Old or Phase.New)
            {
                if (reason != (phase == Phase.Old ? NewName : NewName | Close)) return false;
                phase = phase == Phase.Old ? Phase.New : Phase.Writing;
                return true;
            }
            if (phase != Phase.Writing) return false;
            if (reason == OldName)
            {
                phase = Phase.Old;
                return writes.IsClosed;
            }
            // A read-only handle can close after the move. It cannot
            // stand in for a missing accumulated write or rename close.
            if (Origin != 0 && reason == Close) return writes.IsClosed;
            if ((reason & delete) != 0)
            {
                if (!current || (reason & Close) == 0) return false;
                // ReFS can delete on the creating handle's first close.
                // Apart from DELETE, the close must repeat its exact writes.
                if (reason != (delete | Close) && ((reason & create) == 0 ||
                    !writes.Accept(reason & ~delete, FileAttributes.Archive))) return false;
                if (!writes.IsClosed || !writes.HasData) return false;
                phase = Phase.Deleted;
                return true;
            }
            return writes.Accept(reason, FileAttributes.Archive);
        }
    }

    private sealed class TransientHistory(ParentId id, TransientHistory? owner = null)
    {
        internal readonly ParentId Id = id;
        internal ParentId Root => owner?.Id ?? Id;
        internal UInt128 Outer;
        private readonly Dictionary<UInt128, TransientFile> files = [];
        private int pending;
        private int step;
        private bool nested, first;
        private long opened;
        internal bool Started => step != 0;
        internal bool Complete => step == 3;

        internal TransientHistory? Nest(UInt128 child)
        {
            if (owner != null || !Id.DeletedSubtree || step != 2) return null;
            nested = true;
            first |= child == Id.FirstChild;
            pending++;
            return new(new(child, true), this) { Outer = Id.Value };
        }

        internal bool Record(long usn, UInt128 child, UInt128 parent, uint reason,
            FileAttributes attributes, bool current, TransientFile? incoming)
        {
            const uint create = 0x100, link = 0x10000, delete = 0x200, close = 0x80000000;
            if (child == Id.Value)
            {
                if (parent != Outer || attributes != FileAttributes.Directory) return false;
                if (step++ == 0) return reason == create;
                if (step == 2)
                {
                    opened = usn;
                    return reason == (create | close);
                }
                if (step != 3 || !current || pending != 0) return false;
                if (owner == null)
                    return reason == (link | close) && first && nested == Id.DeletedSubtree;
                owner.pending--;
                return reason == (delete | close) && files.Count != 0;
            }
            if (step != 2) return false;
            if (!files.TryGetValue(child, out var file))
            {
                if (parent != Id.Value ||
                    !(incoming?.Arrives(opened, reason) ?? (reason == create))) return false;
                files.Add(child, file = incoming ?? new());
                first |= child == Id.FirstChild;
                pending++;
            }
            if (parent == Id.Value
                ? attributes != FileAttributes.Archive || !file.Record(reason, current)
                : !file.Return(parent, reason, attributes, current)) return false;
            if (file.Deleted) pending--;
            return true;
        }
    }

    internal static bool VerifyTransientDirectories(IReadOnlyList<ParentId> candidates,
        Watermark start, Watermark end, ReadBudget budget, HashSet<UInt128> anchors,
        Func<long, ReadOnlyMemory<byte>> read, Func<UInt128, bool> outside,
        Func<TransientMoves, bool>? confirmMoves, Func<Watermark?> query,
        out ParentId failed, out GapDetailCode? detail, TransientScope? scope = null)
    {
        failed = default;
        detail = GapDetailCode.TransientInputUnavailable;
        if (candidates.Count == 0 || start.Next < 0 || !end.Covers(start) ||
            !ReadBudget.CanGrow((long)budget.Records * 256)) return false;
        detail = GapDetailCode.TransientHistoryMismatch;
        var members = new Dictionary<UInt128, TransientHistory>();
        var reserved = new HashSet<UInt128>();
        var outers = new Dictionary<UInt128, ParentId>();
        var origins = new Dictionary<UInt128, ParentId>();
        var incoming = new Dictionary<UInt128, TransientFile>();
        var moves = new TransientMoves();
        int completed = 0;
        // The first child in the drained interval can have been born in
        // another parent. Reserve its ID, then bind it on arrival.
        var unrelated = new HashSet<UInt128>();
        foreach (var id in candidates)
        {
            failed = id;
            if (!id.Extended || id.Value == 0 || id.FirstChild == 0 ||
                anchors.Contains(id.Value) || anchors.Contains(id.FirstChild) ||
                !reserved.Add(id.Value) || !reserved.Add(id.FirstChild)) return false;
            members.Add(id.Value, new(id));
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
            origins.Clear();
            incoming.Clear();
            unrelated.Clear();
            members.Clear();
            moves = new();
            completed = 0;
            foreach (var id in candidates) members[id.Value] = new(id);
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
        if (origins.Count != 0 || candidates.Any(id => id.DeletedSubtree))
        {
            // Both endpoints must have existed unchanged throughout.
            // The older fresh-parent move proof cannot establish this.
            detail = GapDetailCode.TransientHistoryMismatch;
            if (scope == null || moves.Required || moves.Changed.Overlaps(outers.Keys) ||
                moves.Changed.Overlaps(origins.Keys)) return false;
            foreach (var (id, history) in members)
            {
                failed = history.Root;
                if (!InTime(out detail) || !scope.ConfirmGone(id))
                {
                    detail ??= GapDetailCode.TransientHistoryMismatch;
                    return false;
                }
            }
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
        foreach (var (parent, id) in origins)
        {
            failed = id;
            if (outers.ContainsKey(parent))
            {
                detail = GapDetailCode.TransientHistoryMismatch;
                return false;
            }
            if (!InTime(out detail) || !outside(parent))
            {
                detail ??= GapDetailCode.DeleteParentUnavailable;
                return false;
            }
        }
        // Local and exterior scopes may not be mixed. A local transfer
        // must revoke both parents, even if one watch event matched.
        if (scope is { Parents.Count: > 0 } &&
            (origins.Count == 0 || scope.Parents.Count != outers.Count + origins.Count))
        {
            detail = GapDetailCode.DeleteParentInScope;
            return false;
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
            if (usn < end.Next)
            {
                moves.Changed.Add(child);
                incoming.Remove(parent);
            }
            else if (scope is { Gone.Count: > 0 } &&
                (origins.ContainsKey(child) || origins.ContainsKey(parent) ||
                outers.ContainsKey(child) || outers.ContainsKey(parent) ||
                folder && (reason & (security | link)) != 0)) return false;
            if (moves.Required && usn >= end.Next && (folder || moves.Parents.Contains(child)))
                return false;
            if (current && first == start.Next)
            {
                bool earlier = outers.Count == 0;
                if (moves.Pending || folder && (reason & (rename | reparse)) != 0)
                {
                    if (known || reserved.Contains(child) || reserved.Contains(parent) ||
                        members.ContainsKey(parent) || anchors.Contains(child) ||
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
                problem = history!.Root;
                if (source != 0 || child == 0 || child == parent) return false;
                if (!history.Started)
                {
                    if (child != history.Id.Value || reason != create)
                    {
                        missingBirth = true;
                        return false;
                    }
                    if (parent == 0 || members.ContainsKey(parent) || reserved.Contains(parent))
                        return false;
                    if (anchors.Contains(parent))
                    {
                        conflict = GapDetailCode.DeleteParentInScope;
                        return false;
                    }
                    history.Outer = parent;
                    outers.TryAdd(parent, history.Id);
                }
                TransientFile? arrival = null;
                if (!known)
                {
                    if (parent != history.Id.Value || anchors.Contains(child) ||
                        outers.ContainsKey(child)) return false;
                    if (incoming.Remove(child, out arrival))
                    {
                        if (folder) return false;
                        origins.TryAdd(arrival.Origin, history.Root);
                    }
                    else if (unrelated.Contains(child)) return false;
                    if (folder)
                    {
                        if (history.Nest(child) is not { } nested) return false;
                        history = nested;
                    }
                    members.Add(child, history);
                }
                if (!history.Record(usn, child, parent, reason, attributes, current, arrival))
                    return false;
                if (history.Complete && history.Root == history.Id) completed++;
                return true;
            }
            if (usn < end.Next)
            {
                // Remember only unused IDs born while a destination is
                // open. Any unsupported record permanently disqualifies
                // this source, even if it later repeats CREATE.
                if (unrelated.Add(child) && scope != null && outers.Count != 0 &&
                    completed < candidates.Count && reason == create &&
                    child != 0 && parent != 0 && child != parent &&
                    !anchors.Contains(parent) && !anchors.Contains(child) &&
                    !folder && !moves.Required)
                    incoming.Add(child, new(parent, usn));
                if (incoming.TryGetValue(child, out var file) &&
                    !file.Source(parent, reason, source, attributes)) incoming.Remove(child);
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
