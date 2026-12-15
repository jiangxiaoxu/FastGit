using static System.Buffers.Binary.BinaryPrimitives;

namespace FastGit;

internal sealed unsafe partial class JournalFence
{
    // ReFS can stop opening a directory after LINK | CLOSE without
    // reporting a directory delete. Prove where its children lived.
    // The main reader has already delivered every event to its observers.
    private bool ConfirmTransientDirectory(ParentId id, Watermark start,
        Watermark end, byte[] buffer, ReadBudget budget)
    {
        if (_layout == null || !IsReFS()) return false;
        string? detail = GapDetail;
        try
        {
            return VerifyTransientDirectory(id, start, end, budget,
                position => ReadPage(_volume, start.Journal, position,
                    buffer.AsSpan(0, PageSize), out int size)
                    ? buffer.AsMemory(0, size) : default,
                parent => OutsideWatch(parent, true), () => Query(_volume));
        }
        finally { GapDetail = detail; }
    }

    internal static bool VerifyTransientDirectory(ParentId id, Watermark start,
        Watermark end, ReadBudget budget, Func<long, ReadOnlyMemory<byte>> read,
        Func<UInt128, bool> outside, Func<Watermark?> query)
    {
        UInt128 directory = id.Value, file = id.FirstChild, outer = 0;
        if (!id.Extended || directory == 0 || file == 0 || directory == file ||
            start.Next < 0 || !end.Covers(start)) return false;

        // Keep only three IDs and reread at most one small batch, including
        // the suffix that protects the lookup against ancestor moves.
        budget.Extend();
        int pages = 0, step = 0;
        long position = start.Next;
        if (!Replay(end.Next) || step != 7 || budget.Expired || !outside(outer) ||
            budget.Expired || query() is not { } mark || !mark.Covers(end) ||
            mark.First > start.Next) return false;
        if (mark.Next > end.Next && (!Replay(mark.Next) ||
            query() is not { } latest || !latest.Covers(mark) ||
            latest.First > start.Next)) return false;
        return !budget.Expired;

        bool Replay(long through)
        {
            while (position < through)
            {
                if (++pages > BasePages || budget.Expired) return false;
                var page = read(position).Span;
                if (page.Length is <= 8 or > PageSize) return false;
                long next = ReadInt64LittleEndian(page);
                long minimum = position;
                for (var data = page[8..]; !data.IsEmpty;)
                {
                    int size = RecordSize(data, minimum, next,
                        out long usn, out bool extended);
                    if (size == 0 || !extended ||
                        ReadUInt16LittleEndian(data[6..]) != 0) return false;
                    if (usn >= through) break;
                    if (!Record(ReadUInt128LittleEndian(data[8..]),
                        ReadUInt128LittleEndian(data[24..]),
                        ReadUInt32LittleEndian(data[56..]),
                        ReadUInt32LittleEndian(data[60..]),
                        (FileAttributes)ReadUInt32LittleEndian(data[68..])))
                        return false;
                    minimum = usn + 1;
                    data = data[size..];
                }
                position = Math.Min(next, through);
            }
            return true;
        }

        bool Record(UInt128 child, UInt128 parent, uint reason, uint source,
            FileAttributes attributes)
        {
            const uint create = 0x100, extend = 2, delete = 0x200;
            const uint rename = 0x3000, link = 0x10000, reparse = 0x100000;
            const uint close = 0x80000000;
            if (child != directory && child != file &&
                parent != directory && parent != file)
            {
                bool folder = (attributes & FileAttributes.Directory) != 0;
                if (folder && (reason & (rename | reparse)) != 0) return false;
                // The journal omits names. A new sibling could replace
                // the directory of a configured input before we check it.
                if (outer != 0 && parent == outer && folder &&
                    (reason & create) != 0) return false;
                return outer == 0 || child != outer ||
                    folder && (reason & (create | delete | link)) == 0;
            }

            // Reject any other use of either ID before, during or after
            // these events, including in the verification-only suffix.
            if (source != 0) return false;
            if (step == 0) outer = parent;
            bool directoryEvent = child == directory && parent == outer &&
                outer != 0 && outer != directory && outer != file &&
                attributes == FileAttributes.Directory;
            bool fileEvent = child == file && parent == directory &&
                attributes == FileAttributes.Archive;
            return step++ switch
            {
                0 => directoryEvent && reason == create,
                1 => directoryEvent && reason == (create | close),
                2 => fileEvent && reason == create,
                3 => fileEvent && reason == (create | extend),
                4 => fileEvent && reason == (create | extend | close),
                5 => fileEvent && reason == (delete | close),
                6 => directoryEvent && reason == (link | close),
                _ => false
            };
        }
    }
}
