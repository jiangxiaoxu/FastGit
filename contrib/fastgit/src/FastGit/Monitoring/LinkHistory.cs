using System.Buffers;
using System.ComponentModel;
using static FastGit.ImportedDirectories;
using static FastGit.JournalFence;

namespace FastGit;

internal sealed partial class DeferredDeletes
{
    // A batch can start at the write close of a new name or at the LINK
    // of a file placed in an earlier batch. Recover all such IDs together.
    // A history is only a candidate until the caller checks the parents,
    // every remaining name, input anchors and a suffix covering this read.
    internal static DeferredDeletes? ReadLinkedFiles(Watermark start, Watermark end,
        IReadOnlyDictionary<UInt128, LinkPrefix> targets, ReadBudget budget, DeleteRead read,
        Func<long, ReadOnlyMemory<byte>> page, Func<UInt128, UInt128, long, bool> unlinked)
    {
        read.Stage = "link mismatch";
        if (targets.Count == 0 || !end.Covers(start) || start.Next >= end.Next ||
            !ReadBudget.CanGrow((long)targets.Count * 256)) return null;
        int limit = budget.BeginHistory();
        long previous = -1;
        foreach (int distance in (ReadOnlySpan<int>)[Recent, Earlier, limit])
        {
            long first = Math.Max(end.First, (start.Next - distance) & ~4095L);
            if (first == previous) continue;
            previous = first;
            read.Begin(first);
            var result = new DeferredDeletes { First = first, through = end.Next };
            foreach (var (id, target) in targets)
            {
                if (id == 0 || id == target.Parent || target.Parent == 0) return null;
                result.files.Add(id, new History(long.MaxValue, first));
            }

            long position = first;
            while (position < end.Next)
            {
                if (budget.Expired)
                {
                    read.Stage = "link timeout";
                    return null;
                }
                var bytes = page(position);
                if (bytes.Length is <= 8 or > PageSize)
                {
                    read.Stage = "link read";
                    return null;
                }
                read.Bytes += bytes.Length - 8;
                if (!result.Replay(bytes.Span, ref position, end.Next))
                {
                    if (!result.MissingStart) return null;
                    break;
                }
            }
            if (result.MissingStart)
            {
                if (first != end.First) continue;
                read.Stage = "link missing";
                return null;
            }

            foreach (var (id, target) in targets)
            {
                var file = result.files[id];
                if (file.Parent != target.Parent || !file.Direct ||
                    (target.Unlinked ? !file.AwaitingClose || file.Unlink < start.Next :
                        !file.Renamed || file.Placed < start.Next)) return null;
            }
            read.Stage = "link identity";
            foreach (var (id, file) in result.files)
            {
                if (budget.Expired)
                {
                    read.Stage = "link timeout";
                    return null;
                }
                if (!file.AwaitingClose) continue;
                if (!unlinked(id, file.Parent, file.Unlink)) return null;
                file.VerifiedUnlink = true;
            }
            read.Stage = "link replay";
            return result;
        }
        read.Stage = "link window";
        return null;
    }

    // New live files only needed a prefix for the name proof. Retain
    // the unlinked files through their own independent final closes.
    internal DeferredDeletes? RememberLinked(DeferredDeletes? pending, Watermark start, Watermark end)
    {
        if (!Publish(start, end) ||
            pending != null && (!pending.Covers(end, end) ||
                !ReadBudget.CanGrow(pending.prefixBytes + prefixBytes))) return pending;
        foreach (var (id, file) in files)
        {
            if (!file.AwaitingClose) continue;
            pending ??= new DeferredDeletes
                { through = through, published = published, retainedFrom = retainedFrom };
            if (pending.files.TryGetValue(id, out var prior))
            {
                if (!prior.AwaitingClose || prior.Parent != file.Parent ||
                    prior.Unlink != file.Unlink) continue;
                prior.VerifiedUnlink = true;
                if (prior.From <= file.From) continue;
                pending.prefixBytes -= prior.PrefixBytes;
            }
            pending.files[id] = file.Copy();
            pending.prefixBytes += file.PrefixBytes;
            pending.First = Math.Min(pending.First, file.From);
            pending.parents.Add(file.Parent);
        }
        return pending;
    }
}

internal sealed partial class JournalFence
{
    internal DeferredDeletes? LinkHistory(Watermark start,
        IReadOnlyDictionary<UInt128, LinkPrefix> targets, ReadBudget budget)
    {
        if (_cursor is not { } end || FileIdentity.At(_root) is not { } root) return null;
        var read = new DeleteRead(targets.Count, pendingDeletes?.Count ?? 0, start.Next, end);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(PageSize);
        try
        {
            return DeferredDeletes.ReadLinkedFiles(start, end, targets, budget, read,
                position => ReadPage(_volume, end.Journal, position, buffer.AsSpan(0, PageSize),
                    out int size) ? buffer.AsMemory(0, size) : default,
                (id, parent, usn) =>
                {
                    using var file = OpenById(id, true);
                    return !file.IsInvalid && FileIdentity.Read(file) == new FileIdentity(root.Volume, id) &&
                        FileIdentity.IsUnlinkedFile(file) && HasFileUsn(file, id, parent, usn);
                });
        }
        catch (Win32Exception) { return null; }
        finally
        {
            LastDeletes = read.Result;
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    internal void RememberLinks(DeferredDeletes history, Watermark start)
    {
        if (_cursor is not { } end || LastDeletes is not { } read) return;
        LastDeletes = read with { Stage = "link verified" };
        pendingDeletes = history.RememberLinked(pendingDeletes, start, end);
    }
}
