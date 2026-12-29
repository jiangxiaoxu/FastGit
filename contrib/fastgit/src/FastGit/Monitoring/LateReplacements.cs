using System.Buffers;
using System.Runtime.InteropServices;
using static FastGit.JournalFence;

namespace FastGit;

internal sealed partial class ImportedDirectories
{
    private const uint ClosedDelete = 0x80000200;
    internal readonly record struct LateWriteChecks(Func<UInt128, bool> Gone,
        Func<FileWrite, bool> Parent, Func<UInt128, bool> Outside,
        Func<IReadOnlySet<UInt128>, ReadBudget, bool> Confirm, LinkWatch? Watch = null);

    private readonly record struct Temporary(int First, int Last)
    {
        internal bool Includes(int index) => index >= First && index < First + 3 || index == Last;
    }

    private bool CreatedFile(int first, Entry file) =>
        records[first] == (file with { Reason = Create }) &&
        records[first + 1] == (file with { Reason = 0x102 }) &&
        records[first + 2] == (file with { Reason = 0x80000102 });

    // ReFS can deliver the watch names in the previous drain. The journal
    // has no names, so even a proven replacement retires the whole parent.
    private bool IsReplacement(int index, Dictionary<UInt128, LateChild> children)
    {
        if (records.Count - index < 4) return false;
        var old = records[index];
        var next = records[index + 1];
        if (old.Child == next.Child ||
            next != (old with { Child = next.Child, Reason = OldName }) ||
            records[index + 2] != (next with { Reason = NewName }) ||
            records[index + 3] != (next with { Reason = NewName | Close })) return false;
        // An editor may have staged the new file just before the swap.
        return !children.TryGetValue(next.Child, out var staged) ||
            staged.First == index - 3 && CreatedFile(staged.First, next);
    }

    // ParsePage folds deleted directories into surviving ancestors.
    // Rebuild only complete, exterior chains in reverse order. An ID
    // appearing after its deletion or under a different anchor is unsafe.
    private HashSet<UInt128>? DeletedOutside(Func<UInt128, bool> outside, ReadBudget budget,
        IReadOnlySet<UInt128>? covered = null)
    {
        if (collapsed is not { Count: > 0 }) return null;
        var exterior = new HashSet<UInt128>();
        foreach (var ((id, extended), name) in collapsed)
        {
            if (name != null && covered?.Contains(id) == true) continue;
            if (budget.Expired || !extended || name != null || !outside(id) ||
                !exterior.Add(id)) return null;
        }

        var removed = new Dictionary<UInt128, (UInt128 Parent, uint Last)>();
        for (int i = records.Count - 1; i >= 0; i--)
        {
            var entry = records[i];
            if (budget.Expired) return null;
            bool folded = exterior.Contains(entry.Parent);
            if (!folded && !locations.ContainsKey((entry.Parent, true)) &&
                covered?.Contains(entry.Parent) != true) return null;
            if (folded && entry.Reason == ClosedDelete &&
                entry.Attributes == FileAttributes.Directory)
            {
                if (locations.ContainsKey((entry.Child, true)) ||
                    !exterior.Add(entry.Child)) return null;
                removed.Add(entry.Child, (entry.Parent, 0));
            }
        }
        if (removed.Count == 0) return null;

        // A later reuse of a deleted ID as a child was not visible when
        // walking backwards. Check each directory's original parent and
        // accept at most one complete creation before its final removal.
        const uint created = Create | Close;
        foreach (var entry in records)
        {
            if (budget.Expired) return null;
            if (removed.TryGetValue(entry.Parent, out var owner) && owner.Last == 0)
                removed[entry.Parent] = (owner.Parent, created);
            if (!exterior.Contains(entry.Child)) continue;
            if (!removed.TryGetValue(entry.Child, out var prior) || prior.Parent != entry.Parent ||
                entry.Attributes != FileAttributes.Directory) return null;
            if (entry.Reason == ClosedDelete && prior.Last != Create)
                removed.Remove(entry.Child);
            else if (entry.Reason == Create && prior.Last == 0 ||
                entry.Reason == created && prior.Last == Create)
                removed[entry.Child] = (entry.Parent, entry.Reason);
            else return null;
        }
        return removed.Count == 0 ? exterior : null;
    }

    private bool ConfirmLateBatch(IReadOnlySet<UInt128> members, ReadBudget budget) =>
        source is { LinksChanged: false } && ConfirmPhysicalBatch(members, budget);

    private bool ConfirmPhysicalBatch(IReadOnlySet<UInt128> members, ReadBudget budget) =>
        source != null && batch == source.Batch && source.ConfirmLateBatch(start, members, budget);
}

internal sealed unsafe partial class JournalFence
{
    internal bool CheckExterior(UInt128 id) => OutsideWatch(id);

    // A temporary file has no surviving sibling to confirm its parent.
    // Verify that directory by ID, canonical path and current name.
    internal bool ConfirmLateParent(FileWrite file)
    {
        int slash = file.Parent.LastIndexOf('/');
        string parent = slash < 0 ? "" : file.Parent[..slash];
        return FileIdentity.At(Path.Combine(_root, parent.Replace('/', '\\'))) is { } ancestor &&
            ResolveChild(new(parent, file.ParentId, ancestor.Id, true), true) == file.Parent;
    }

    // Only after an explicit FILE_DELETE | CLOSE in this ReFS batch.
    internal bool ConfirmedGone(UInt128 id)
    {
        using var file = OpenById(id, true);
        return file.IsInvalid && Marshal.GetLastPInvokeError() == 87;
    }

    internal delegate bool BoundaryReplay(HistoryReader history, long from, long through);

    internal bool ConfirmLateBatch(Watermark start, IReadOnlySet<UInt128> members, ReadBudget budget,
        FileIdentity? watchedRoot = null, IReadOnlyDictionary<UInt128, UInt128>? closed = null,
        BoundaryReplay? extend = null)
    {
        if (_cursor is not { } end || FileIdentity.At(_root) is not { } root ||
            _layout?.InputAnchors(root.Volume) is not { } anchors) return false;
        // Only the reverified watch root may also be an input anchor.
        // Keep it in the suffix set so any new child still vetoes this read.
        if (watchedRoot != null && (root != watchedRoot || !members.Contains(root.Id) ||
            !anchors.Remove(root.Id))) return false;
        if (members.Overlaps(anchors)) return false;
        // A continuation can add children to the set. Check all anchors
        // again before taking a fresh watermark.
        bool Recheck(HistoryReader history, long from, long through) =>
            extend!(history, from, through) && !members.Overlaps(anchors) &&
            FileIdentity.At(_root) == root && _layout.InputAnchors(root.Volume) is { } current &&
            current.SetEquals(anchors);
        byte[]? buffer = null;
        try
        {
            return CheckRotationSuffix(start, end, budget, members,
                position => ReadPage(_volume, start.Journal, position,
                    (buffer ??= ArrayPool<byte>.Shared.Rent(PageSize)).AsSpan(0, PageSize),
                    out int size) ? buffer.AsMemory(0, size) : default, () => Query(_volume), closed,
                    extend == null ? null : Recheck);
        }
        finally
        {
            if (buffer != null) ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    // Never complete an unfinished move from the suffix. A fully scoped
    // boundary can independently verify a later batch once. The live
    // cursor stays at the end of the original read in either case.
    internal static bool CheckRotationSuffix(Watermark start, Watermark end,
        ReadBudget budget, IReadOnlySet<UInt128> members,
        Func<long, ReadOnlyMemory<byte>> read, Func<Watermark?> query,
        IReadOnlyDictionary<UInt128, UInt128>? closed = null, BoundaryReplay? extend = null)
    {
        budget.Extend(busy: true);
        if (start.Next < 0 || start.Next >= end.Next || !end.Covers(start) ||
            budget.Expired || query() is not { } mark || !mark.Covers(end) ||
            mark.First > start.Next) return false;
        if (mark.Next == end.Next) return !budget.Expired;
        int limit = budget.BeginHistory();
        if (mark.Next - end.Next > limit) return false;
        long position = end.Next, cached = -1;
        ReadOnlyMemory<byte> page = default;
        var reader = new HistoryReader(budget, extend == null ? read : Read);
        bool conflict = false;
        if (!reader.Replay(ref position, mark.Next, Accept, int.MaxValue))
        {
            // Recheck the entire interval for earlier uses of new IDs.
            // Both reads share the original byte and time limits.
            if (!conflict || extend == null || budget.Expired ||
                !extend(reader, end.Next, mark.Next) || budget.Expired ||
                query() is not { } after || !after.Covers(mark) || after.First > start.Next ||
                after.Next - end.Next > limit) return false;
            if (after.Next == mark.Next) return !budget.Expired;
            position = mark.Next;
            mark = after;
            closed = null;
            if (!reader.Replay(ref position, mark.Next, Accept, int.MaxValue)) return false;
        }
        return query() is { } final && final.Covers(mark) &&
            final.First <= start.Next && !budget.Expired;

        // The volume reader borrows one buffer. A conflict on the first
        // page can replay that same page without another device call.
        ReadOnlyMemory<byte> Read(long at)
        {
            if (at != cached)
            {
                page = read(at);
                cached = at;
            }
            return page;
        }

        bool Accept(long _, UInt128 child, UInt128 parent, uint reason, uint source, FileAttributes attributes)
        {
            if (!SafeSuffixRecord(child, parent, reason, source, attributes)) return false;
            if (!members.Contains(child) && !members.Contains(parent)) return true;
            // A repeated read handle close must match the identical file.
            if (reason == 0x80000000 && attributes == FileAttributes.Archive &&
                closed != null && closed.TryGetValue(child, out var owner) && owner == parent)
                return true;
            conflict = true;
            return false;
        }
    }

    internal static bool SafeSuffixRecord(UInt128 child, UInt128 parent, uint reason, uint source,
        FileAttributes attributes) =>
        child != 0 && parent != 0 && child != parent && reason != 0 && source == 0 &&
        ((attributes & FileAttributes.Directory) == 0 || (reason & (0x800 | 0x3000 | 0x10000 | 0x100000)) == 0);
}
