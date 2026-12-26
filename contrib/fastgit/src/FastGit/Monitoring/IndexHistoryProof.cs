using System.Runtime.InteropServices;
using static System.Buffers.Binary.BinaryPrimitives;

namespace FastGit;

internal readonly record struct ReFSIndexHistoryRequest(
    Guid VolumeGuid, ulong VolumeSerial, ulong Journal, long First, long End,
    UInt128 Parent, UInt128 OldIndex, UInt128 NewIndex,
    long Born, long Placed, long Unlink, long Terminal, int BudgetMs)
{
    internal const int MaxBytes = 1 << 20, MaxBudgetMs = 12;

    internal bool Valid => VolumeGuid != Guid.Empty && VolumeSerial != 0 && Journal != 0 &&
        Parent != 0 && OldIndex != 0 && NewIndex != 0 &&
        Parent != OldIndex && Parent != NewIndex && OldIndex != NewIndex &&
        First >= 0 && First <= Born && Born < Placed && Placed < Unlink &&
        Unlink < Terminal && Terminal < End && End - First <= MaxBytes &&
        ((First | Born | Placed | Unlink | Terminal | End) & 7) == 0 &&
        BudgetMs is > 0 and <= MaxBudgetMs;
}

// The caller binds the volume and journal on both sides of this replay.
// Only the sequence position survives a read. The next page can overwrite
// every byte of the previous one, including the names.
internal static class IndexHistoryProof
{
    private const int Header = 76, MaxPages = 18, PageSize = 64 * 1024;
    private const uint Create = 0x100, Delete = 0x200, OldName = 0x1000, NewName = 0x2000;
    private const uint Link = 0x10000, Reparse = 0x100000, Close = 0x80000000;

    internal static bool Verify(ReFSIndexHistoryRequest request,
        Func<long, ReadOnlyMemory<byte>> read, Func<bool> expired)
    {
        if (!request.Valid) return false;
        var history = new History();
        int pages = 0;
        long position = request.First;
        while (position < request.End)
        {
            if (++pages > MaxPages || expired()) return false;
            ReadOnlyMemory<byte> page;
            try { page = read(position); }
            catch (Exception) { return false; }
            if (page.Length is <= 8 or > PageSize || expired()) return false;
            long next = ReadInt64LittleEndian(page.Span);
            if (next <= position || next > request.End || (next & 7) != 0) return false;

            for (var data = page.Span[8..]; !data.IsEmpty;)
            {
                if (data.Length < Header || ReadUInt32LittleEndian(data[4..]) != 3) return false;
                int size = ReadInt32LittleEndian(data);
                long usn = ReadInt64LittleEndian(data[40..]);
                if (size < Header || size > data.Length || (size & 7) != 0 ||
                    usn < position || (usn & 7) != 0 || usn > next - size) return false;
                if (!history.Accept(in request, data[..size], usn)) return false;
                // Padding between records is allowed. Overlap is not.
                position = usn + size;
                data = data[size..];
            }
            position = next;
        }
        return history.Complete && !expired();
    }

    private struct History
    {
        private int step;
        private bool previousDeleted;
        internal readonly bool Complete => step == 14;

        internal bool Accept(in ReFSIndexHistoryRequest request, ReadOnlySpan<byte> record, long usn)
        {
            int length = ReadUInt16LittleEndian(record[72..]);
            int offset = ReadUInt16LittleEndian(record[74..]);
            if (((length | offset) & 1) != 0 || offset + length > record.Length ||
                offset < Header && (length != 0 || offset != 0)) return false;
            var name = MemoryMarshal.Cast<byte, char>(record.Slice(offset, length));
            if (name.Contains('\0')) return false;

            UInt128 child = ReadUInt128LittleEndian(record[8..]);
            UInt128 parent = ReadUInt128LittleEndian(record[24..]);
            if (child == 0 || parent == request.OldIndex || parent == request.NewIndex) return false;
            uint reason = ReadUInt32LittleEndian(record[56..]);
            uint source = ReadUInt32LittleEndian(record[60..]);
            var attributes = (FileAttributes)ReadUInt32LittleEndian(record[68..]);
            bool ordinary = source == 0 && attributes == FileAttributes.Archive;
            bool old = child == request.OldIndex;
            if (old || child == request.NewIndex)
            {
                if (!ordinary || parent != (step == 13 ? 0 : request.Parent)) return false;
                // A is replaced by B. Both start as new locks, written
                // and closed before their respective same-parent rename.
                return step++ switch
                {
                    0 => old && usn == request.Born && reason == Create && name is "index.lock",
                    1 => old && reason == 0x102 && name is "index.lock",
                    2 => old && reason == (Close | 0x102) && name is "index.lock",
                    3 => old && reason == OldName && name is "index.lock",
                    4 => old && reason == NewName && name is "index",
                    5 => old && usn == request.Placed && reason == (Close | NewName) && name is "index",
                    6 => !old && reason == Create && name is "index.lock",
                    7 => !old && reason == 0x102 && name is "index.lock",
                    8 => !old && reason == (Close | 0x102) && name is "index.lock",
                    9 => old && usn == request.Unlink && reason == (Close | Link) && name is "index",
                    10 => !old && reason == OldName && name is "index.lock",
                    11 => !old && reason == NewName && name is "index",
                    12 => !old && reason == (Close | NewName) && name is "index",
                    13 => old && usn == request.Terminal && reason == (Close | Delete) && name.IsEmpty,
                    _ => false
                };
            }

            if (name.IsEmpty || parent == 0) return false;
            bool directory = (attributes & FileAttributes.Directory) != 0;
            if (directory && (reason & (OldName | NewName | Reparse)) != 0 ||
                child == request.Parent && (!directory || (reason & (Create | Delete | Link)) != 0))
                return false;
            if (usn < request.Born || parent != request.Parent) return true;
            if ((reason & Link) != 0) return false;

            // The generation before A may have had no open handles.
            // Its ordinary named delete can occur just before A's rename.
            if (step == 3 && !previousDeleted && ordinary &&
                reason == (Close | Delete) && name is "index")
            {
                previousDeleted = true;
                return true;
            }
            var leaf = name.TrimEnd(" .");
            return !leaf.Equals("index", StringComparison.OrdinalIgnoreCase) &&
                !leaf.Equals("index.lock", StringComparison.OrdinalIgnoreCase);
        }
    }
}
