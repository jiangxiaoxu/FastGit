using System.ComponentModel;
using static System.Buffers.Binary.BinaryPrimitives;

namespace FastGit;

// NTFS can move an unlinked file into a protected directory until its
// last handle closes. An ordinary rename followed by deletion can produce
// the same records. Keep evidence for individual files, never a list of
// denied directories to ignore.
internal sealed class NtfsDeletes(UInt128 parentId)
{
    internal const int Limit = 128;
    private const uint OldName = 0x1000, NewName = 0x2000;
    private const uint FinalDelete = 0x80002200;
    private readonly Dictionary<UInt128, long> files = [];
    private readonly UInt128 parent = parentId;

    internal long First => files.Values.Min();

    // Called even on pages where the protected parent never appears.
    // An ID reused in a different role invalidates the saved evidence.
    internal bool Conflicts(UInt128 directory, UInt128 child, long usn, uint reason) =>
        child == parent || files.ContainsKey(directory) ||
        files.TryGetValue(child, out long seen) && usn > seen &&
        (directory != parent || reason != FinalDelete);

    internal static bool Verify(UInt128 target, JournalFence.Watermark start,
        JournalFence.Watermark end, JournalFence.ReadBudget budget,
        NtfsDeletes? prior, bool probe, Func<long, ReadOnlyMemory<byte>> read,
        Func<UInt128, long, bool> confirm, Func<UInt128, bool> outside,
        Func<JournalFence.Watermark?> query,
        out NtfsDeletes? pending, out int unlinks)
    {
        pending = null;
        unlinks = 0;
        if (target == 0 || start.Next < 0 || !end.Covers(start) ||
            prior != null && prior.parent != target) return false;
        var result = new NtfsDeletes(target);
        if (prior?.First < end.First) prior = null;
        // Moves seen only by a scan preview must still occur at
        // the same USN in the original, unconsumed range.
        if (prior != null)
            foreach (var (id, stamp) in prior.files)
                if (stamp < start.Next) result.files.Add(id, stamp);

        // Never use the new location to clear activity in a worktree,
        // Git directory or the parent of a configured input.
        var sources = new HashSet<UInt128>();
        var closed = new Dictionary<UInt128, long>();
        UInt128 oldName = 0, oldParent = 0;
        int moves = 0;
        long position = start.Next;
        budget.Extend();
        var history = new JournalFence.HistoryReader(budget, read);
        if (!history.Replay(ref position, end.Next, Record) ||
            moves + closed.Count == 0) return false;
        foreach (var source in sources)
            if (budget.Expired || !outside(source)) return false;
        if (budget.Expired ||
            query() is not { } latest || !latest.Covers(end) || latest.First > start.Next)
            return false;

        // A close in the suffix belongs to the next drain. Check it for
        // conflicts without consuming it or advancing the main cursor.
        if (latest.Next > end.Next && (!history.Replay(ref position, latest.Next, Record) ||
            query() is not { } final || !final.Covers(latest) ||
            final.First > start.Next)) return false;
        if (budget.Expired) return false;
        // A preview never consumes a close. The foreground drain must
        // still be able to replay that record from its original cursor.
        if (!probe)
            foreach (var (id, stamp) in closed)
                if (stamp < end.Next) result.files.Remove(id);
        if (result.files.Count != 0) pending = result;
        unlinks = moves;
        return true;

        bool Record(long usn, UInt128 child, UInt128 directory, uint reason,
            uint source, FileAttributes attributes)
        {
            const uint create = 0x100, delete = 0x200, security = 0x800,
                rename = 0x3000, link = 0x10000, reparse = 0x100000;
            bool folder = (attributes & FileAttributes.Directory) != 0;
            if (folder && (reason & (rename | reparse)) != 0 ||
                sources.Contains(child) &&
                    (!folder || (reason & (create | delete | security | link)) != 0) ||
                result.Conflicts(directory, child, usn, reason)) return false;
            bool file = attributes == FileAttributes.Archive && source == 0 &&
                child != 0 && directory != 0 && directory != child;
            if (directory != target)
            {
                oldName = file && reason == OldName ? child : 0;
                oldParent = directory;
                return true;
            }
            if (!file) return false;
            bool paired = oldName == child;
            oldName = 0;
            if (reason == FinalDelete)
                return result.files.TryGetValue(child, out long move) &&
                    move < usn && closed.TryAdd(child, usn);
            if (!paired || reason != NewName || usn >= end.Next ||
                result.files.Count >= Limit || budget.Expired) return false;
            if (prior != null && prior.files.TryGetValue(child, out long seen))
            {
                if (seen != usn) return false;
            }
            else if (!confirm(child, usn)) return false;
            if (!result.files.TryAdd(child, usn)) return false;
            sources.Add(oldParent);
            moves++;
            return true;
        }
    }
}

internal sealed unsafe partial class JournalFence
{
    private bool ConfirmNtfsDeletes(UInt128 parent, Watermark start, Watermark end,
        byte[] buffer, ReadBudget budget, out NtfsDeletes? verified, out int unlinks)
    {
        verified = null;
        unlinks = 0;
        try
        {
            if (_layout == null || budget.Expired ||
                new DriveInfo(_layout.Root).DriveFormat != "NTFS") return false;
            var volume = FileIdentity.Read(_volume).Volume;
            return NtfsDeletes.Verify(parent, start, end, budget, pendingNtfs, scanProbe,
                position => ReadPage(_volume, start.Journal, position,
                    buffer.AsSpan(0, PageSize), out int size)
                    ? buffer.AsMemory(0, size) : default,
                (id, usn) => ConfirmNtfsFile(volume, parent, id, usn),
                source => snapshots?.IsUnlinkSource(source, parent) == true ||
                    OutsideWatch(source),
                () => Query(_volume), out verified, out unlinks);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return false;
        }
    }

    // Check the ID, link count, final path and USN on the same handle.
    // FSCTL_READ_FILE_USN_DATA returns the latest USN, but its Reason
    // field is not valid. Use the reason from the volume journal only.
    private bool ConfirmNtfsFile(ulong volume, UInt128 parent, UInt128 child, long usn)
    {
        const uint readFileUsn = 0x900eb;
        using var file = OpenById(child, true);
        if (file.IsInvalid)
        {
            GapDetail = "NTFS unlink unavailable";
            return false;
        }
        if (FileIdentity.Read(file) != new FileIdentity(volume, child) ||
            !FileIdentity.IsUnlinkedFile(file)) return false;
        Span<char> path = stackalloc char[512];
        if (!IsNtfsDeletePath(_root, path[..ReadPath(file, path)])) return false;
        Span<byte> request = stackalloc byte[4];
        WriteUInt16LittleEndian(request, 3);
        WriteUInt16LittleEndian(request[2..], 3);
        Span<byte> data = stackalloc byte[1024];
        fixed (byte* input = request, output = data)
            return DeviceIoControl(file, readFileUsn, input, request.Length,
                output, data.Length, out int size, 0) != 0 && size >= 76 &&
                size <= data.Length && ReadInt32LittleEndian(data) == size &&
                ReadUInt32LittleEndian(data[4..]) == 3 &&
                ReadUInt128LittleEndian(data[8..]) == child &&
                ReadUInt128LittleEndian(data[24..]) == parent &&
                ReadInt64LittleEndian(data[40..]) == usn;
    }

    internal static bool IsNtfsDeletePath(string root, ReadOnlySpan<char> path)
    {
        const string deleted = @"\$Extend\$Deleted\";
        if (root.Length <= 6 || !path.StartsWith(root.AsSpan(0, 6), StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(root, StringComparison.OrdinalIgnoreCase) ||
            !path[6..].StartsWith(deleted, StringComparison.Ordinal)) return false;
        var leaf = path[(6 + deleted.Length)..];
        return !leaf.IsEmpty && leaf is not ("." or "..") && !leaf.ContainsAny('\\', '/', ':');
    }
}
