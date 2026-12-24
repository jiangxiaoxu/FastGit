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

    internal bool ConfirmLateBatch(Watermark start, IReadOnlySet<UInt128> members, ReadBudget budget,
        FileIdentity? watchedRoot = null, IReadOnlyDictionary<UInt128, UInt128>? closed = null)
    {
        if (_cursor is not { } end || FileIdentity.At(_root) is not { } root ||
            _layout?.InputAnchors(root.Volume) is not { } anchors) return false;
        // Only the reverified watch root may also be an input anchor.
        // Keep it in the suffix set so any new child still vetoes this read.
        if (watchedRoot != null && (root != watchedRoot || !members.Contains(root.Id) ||
            !anchors.Remove(root.Id))) return false;
        if (members.Overlaps(anchors)) return false;
        byte[]? buffer = null;
        try
        {
            return CheckRotationSuffix(start, end, budget, members,
                position => ReadPage(_volume, start.Journal, position,
                    (buffer ??= ArrayPool<byte>.Shared.Rent(PageSize)).AsSpan(0, PageSize),
                    out int size) ? buffer.AsMemory(0, size) : default, () => Query(_volume), closed);
        }
        finally
        {
            if (buffer != null) ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }
}
