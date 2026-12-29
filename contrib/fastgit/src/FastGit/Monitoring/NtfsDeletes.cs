using System.Buffers;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using static System.Buffers.Binary.BinaryPrimitives;

namespace FastGit;

// NTFS can move an unlinked file into a protected directory until its
// last handle closes. An ordinary rename followed by deletion can produce
// the same records. Only a live, unlinked file can identify the target.
internal sealed class NtfsDeletes(UInt128 parentId)
{
    private const uint OldName = 0x1000, NewName = 0x2000;
    private const uint FinalDelete = 0x80002200;
    private readonly Dictionary<UInt128, (long Usn, int Bytes)> files = [];
    private readonly UInt128 parent = parentId;

    internal enum FileState { Invalid, Verified, Gone, Unavailable }
    internal readonly record struct Recovery(NtfsDeletes? Pending,
        Destination? Verified, int Unlinks, int FromHistory);

    internal readonly record struct Destination(ulong Volume, ulong Journal,
        UInt128 Parent, UInt128 File, long Usn)
    {
        internal bool CoveredBy(JournalFence.Watermark mark) =>
            Journal == mark.Journal && Usn >= mark.First && Usn < mark.Next;

        // The verified child can close once. Neither ID may be reused,
        // and a directory change must not invalidate its canonical path.
        internal bool Allows(UInt128 directory, UInt128 child, uint reason,
            uint source, FileAttributes attributes)
        {
            const uint security = 0x800, rename = 0x3000, link = 0x10000, reparse = 0x100000;
            return child != Parent && directory != File &&
                (child != File || directory == Parent && reason == FinalDelete &&
                    source == 0 && attributes == FileAttributes.Archive) &&
                ((attributes & FileAttributes.Directory) == 0 ||
                    (reason & (security | rename | link | reparse)) == 0);
        }
    }

    internal long First { get; private set; } = long.MaxValue;

    // Called even on pages where the protected parent never appears.
    // An ID reused in a different role invalidates the saved evidence.
    internal bool Conflicts(UInt128 directory, UInt128 child, long usn, uint reason) =>
        child == parent || files.ContainsKey(directory) ||
        files.TryGetValue(child, out var seen) && usn > seen.Usn &&
        (directory != parent || reason != FinalDelete);

    // An earlier refresh and status can both leave files in the NTFS
    // deletion area. Their names are gone before we start watching,
    // yet their final closes can arrive after the first cold read.
    internal static NtfsDeletes? CaptureLfs(LfsSnapshots snapshots,
        JournalFence.Watermark start, JournalFence.ReadBudget budget,
        Func<long, ReadOnlyMemory<byte>> read,
        Func<UInt128, UInt128, long, FileState> confirm,
        Func<JournalFence.Watermark?> query)
    {
        var tmp = snapshots.TemporaryDirectory;
        if (tmp.Id == 0 || start.First < 0 || start.Next <= start.First) return null;
        budget.Extend();
        long first = Math.Max(start.First, (start.Next - JournalFence.PageSize) & ~4095L);
        long position = first, oldUsn = 0;
        UInt128 oldFile = 0;
        Dictionary<UInt128, (long From, long Moved, UInt128 Target)>? moves = null;
        Dictionary<UInt128, (long Moved, long Closed, UInt128 Target)>? finished = null;
        if (!new JournalFence.HistoryReader(budget, read).Replay(ref position, start.Next, Find) ||
            moves is not { Count: > 0 } || budget.Expired)
            return null;

        // Check the full history of each candidate without importing
        // earlier temporary files into the current notification batch.
        var proof = snapshots.ForProbe();
        var target = moves.Values.First().Target;
        position = first;
        if (!new JournalFence.HistoryReader(budget, read).Replay(ref position, start.Next,
            (usn, child, parent, reason, source, attributes) =>
            {
                if (moves.ContainsKey(child)) proof.Observe(parent, child, reason, attributes, source);
                return !moves.ContainsKey(parent);
            }) || budget.Expired || proof.PendingUnlinks != moves.Count ||
            !proof.IsUnlinkSource(tmp.Id, target))
            return null;

        // Reopen every file by ID and verify the original moves and any
        // concurrent suffix. Only retain proof for these exact closes.
        long from = moves.Values.Min(move => move.From);
        return Verify(target, tmp.Volume, start with { Next = from }, start, budget,
            prior: null, known: null, probe: true, closedBeforeWatch: Finished, read,
            (child, usn) => moves.TryGetValue(child, out var move) &&
                move.Target == target && usn == move.Moved
                ? confirm(target, child, usn) : FileState.Invalid,
            (source, allowLfs) => allowLfs && proof.IsUnlinkSource(source, target),
            () => query() is { } mark && mark.First <= first ? mark : null,
            out var result, out _) && result.Unlinks == moves.Count ? result.Pending : null;

        // A can close between B's move and startup. Its original move
        // may precede the replay for B. Match only the exact records
        // already seen for A, and never supply a pending close for it.
        bool Finished(UInt128 id, long usn, uint reason) =>
            finished != null && finished.TryGetValue(id, out var past) &&
            past.Target == target && (reason == NewName && usn == past.Moved ||
                reason == FinalDelete && usn == past.Closed);

        bool Find(long usn, UInt128 child, UInt128 parent, uint reason,
            uint source, FileAttributes attributes)
        {
            // Keep only adjacent OLD/NEW pairs with no later event for
            // that child. The directory ID alone cannot prove an unlink.
            bool file = source == 0 && attributes == FileAttributes.Archive && child != 0;
            if (moves != null && moves.Remove(child, out var move) && file &&
                reason == FinalDelete && parent == move.Target)
            {
                if (moves.Count == 0) finished = null;
                else (finished ??= [])[child] = (move.Moved, usn, parent);
            }
            if (child == oldFile && file && reason == NewName &&
                parent != 0 && parent != tmp.Id && parent != child)
            {
                (moves ??= []).Add(child, (oldUsn, usn, parent));
            }
            oldFile = file && parent == tmp.Id && reason == OldName ? child : 0;
            oldUsn = usn;
            return true;
        }
    }

    internal static bool Verify(UInt128 target, ulong volume, JournalFence.Watermark start,
        JournalFence.Watermark end, JournalFence.ReadBudget budget,
        NtfsDeletes? prior, Destination? known, bool probe,
        Func<UInt128, long, uint, bool>? closedBeforeWatch,
        Func<long, ReadOnlyMemory<byte>> read, Func<UInt128, long, FileState> confirm,
        Func<UInt128, bool, bool> outside, Func<JournalFence.Watermark?> query,
        out Recovery recovery, out bool timedOut)
    {
        recovery = default;
        timedOut = false;
        if (target == 0 || start.Next < 0 || !end.Covers(start) ||
            prior != null && prior.parent != target) return false;
        budget.Extend();
        if (!InTime(out timedOut)) return false;
        var result = new NtfsDeletes(target);
        if (prior?.First < end.First) prior = null;
        // A move captured at startup may still be in the unconsumed
        // range. Require it to occur at the same USN.
        if (prior != null)
            foreach (var (id, stamp) in prior.files)
                if (stamp.Usn < start.Next) result.files.Add(id, stamp);

        // Never use the new location to clear activity in a worktree,
        // Git directory or the parent of a configured input.
        var sources = new Dictionary<UInt128, bool>();
        var closed = new Dictionary<UInt128, long>();
        HashSet<UInt128>? inferred = null;
        Destination? verified = null;
        var seed = known.GetValueOrDefault();
        bool valid = known.HasValue && seed.Parent == target && seed.Volume == volume &&
            seed.File != 0 && seed.File != target && seed.Usn >= 0 &&
            seed.CoveredBy(start) && seed.CoveredBy(end);
        bool anchored = false, seedClosed = false;
        UInt128 oldName = 0, oldParent = 0;
        int moves = 0, oldBytes = 0;
        long position = start.Next;
        var history = new JournalFence.HistoryReader(budget, read);
        // Only a check stopped by its deadline may defer a short probe.
        // A conflict or failed lookup can finish at that same deadline.
        bool moveTimedOut = false;
        if (!history.Replay(ref position, end.Next, Record, budget.ReplayPages))
        {
            timedOut = history.TimedOut || moveTimedOut;
            return false;
        }
        if (moves + closed.Count == 0) return false;
        long first = start.Next;
        if (inferred != null)
        {
            // The main range must already contain every final close.
            // Only now can we reuse its scratch buffer for the prefix.
            foreach (var id in inferred)
                if (!closed.ContainsKey(id)) return false;
            first = seed.Usn;
            long prefix = first;
            var priorHistory = new JournalFence.HistoryReader(budget, read);
            if (!valid || !priorHistory.Replay(ref prefix, start.Next, Prefix) || !anchored)
            {
                timedOut = priorHistory.TimedOut;
                return false;
            }
        }
        foreach (var (source, allowLfs) in sources)
            if (!InTime(out timedOut) || !outside(source, allowLfs)) return false;
        if (!InTime(out timedOut) ||
            query() is not { } latest || !latest.Covers(end) || latest.First > first)
            return false;

        // A close in the suffix belongs to the next drain. Check only
        // the sampled range, bounded by its span and the same deadline.
        // The main replay may already have used every page it read.
        if (latest.Next > end.Next &&
            (latest.Next - end.Next > budget.BeginHistory() ||
             !history.Replay(ref position, latest.Next, Record, int.MaxValue) ||
             query() is not { } final || !final.Covers(latest) ||
             final.First > first))
        {
            timedOut = history.TimedOut;
            return false;
        }
        if (!InTime(out timedOut)) return false;
        // A preview never consumes a close. The foreground drain must
        // still be able to replay that record from its original cursor.
        foreach (var (id, stamp) in closed)
            if (stamp < end.Next && (!probe || inferred?.Contains(id) == true))
                result.files.Remove(id);
        // Only live pairs need storage beyond this drain. Account for
        // their original journal records, including variable-length names.
        long bytes = 0;
        foreach (var move in result.files.Values)
        {
            bytes += move.Bytes;
            result.First = Math.Min(result.First, move.Usn);
        }
        if (!JournalFence.ReadBudget.CanGrow(bytes) || !InTime(out timedOut)) return false;
        recovery = new(result.files.Count == 0 ? null : result, verified,
            moves, inferred?.Count ?? 0);
        return true;

        bool InTime(out bool expired)
        {
            expired = budget.Expired;
            return !expired;
        }

        bool Continues(UInt128 directory, UInt128 child, uint reason, uint source,
            FileAttributes attributes)
        {
            if (!seed.Allows(directory, child, reason, source, attributes)) return false;
            if (child != seed.File) return true;
            if (seedClosed) return false;
            seedClosed = true;
            return true;
        }

        bool Prefix(long usn, UInt128 child, UInt128 directory, uint reason,
            uint source, FileAttributes attributes)
        {
            if (anchored) return Continues(directory, child, reason, source, attributes);
            anchored = usn == seed.Usn && child == seed.File && directory == target &&
                reason == NewName && source == 0 && attributes == FileAttributes.Archive;
            return anchored;
        }

        bool Record(long usn, UInt128 child, UInt128 directory, uint reason,
            uint source, FileAttributes attributes)
        {
            const uint create = 0x100, delete = 0x200, security = 0x800,
                rename = 0x3000, link = 0x10000, reparse = 0x100000;
            // A conflict may precede the first missing child in this read.
            if (valid) valid = Continues(directory, child, reason, source, attributes);
            if (inferred != null && !valid) return false;
            bool folder = (attributes & FileAttributes.Directory) != 0;
            if (folder && (reason & (rename | reparse)) != 0 ||
                sources.ContainsKey(child) &&
                    (!folder || (reason & (create | delete | security | link)) != 0) ||
                result.Conflicts(directory, child, usn, reason)) return false;
            bool file = attributes == FileAttributes.Archive && source == 0 &&
                child != 0 && directory != 0 && directory != child;
            if (directory != target)
            {
                oldName = file && reason == OldName ? child : 0;
                oldParent = directory;
                oldBytes = history.RecordBytes;
                return true;
            }
            if (!file) return false;
            bool paired = oldName == child;
            oldName = 0;
            // Only the startup lookback can contain an already finished
            // sibling. The live range, including the suffix, stays strict.
            if (usn < end.Next && closedBeforeWatch?.Invoke(child, usn, reason) == true)
                return true;
            if (reason == FinalDelete)
                return result.files.TryGetValue(child, out var move) &&
                    move.Usn < usn && closed.TryAdd(child, usn);
            if (!paired || reason != NewName || usn >= end.Next) return false;
            if (prior != null && prior.files.TryGetValue(child, out var seen))
            {
                if (seen.Usn != usn) return false;
            }
            else
            {
                if (!InTime(out moveTimedOut)) return false;
                switch (confirm(child, usn))
                {
                    case FileState.Verified:
                        if (!probe) verified = new(volume, start.Journal, target, child, usn);
                        break;
                    case FileState.Gone when valid:
                        (inferred ??= []).Add(child);
                        sources[oldParent] = false;
                        break;
                    default:
                        return false;
                }
            }
            if (!result.files.TryAdd(child, (usn, oldBytes + history.RecordBytes))) return false;
            sources.TryAdd(oldParent, true);
            moves++;
            return true;
        }
    }
}

internal sealed unsafe partial class JournalFence
{
    internal void CheckInitialLfsUnlink(LfsSnapshots snapshots)
    {
        if (_cursor is not { } start || VolumeFormat != "NTFS") return;
        try
        {
            var volume = FileIdentity.Read(_volume).Volume;
            if (volume != snapshots.TemporaryDirectory.Volume) return;
            byte[] buffer = ArrayPool<byte>.Shared.Rent(PageSize);
            try
            {
                pendingNtfs = NtfsDeletes.CaptureLfs(snapshots, start, new(TimeProvider.System),
                    position => ReadPage(_volume, start.Journal, position,
                        buffer.AsSpan(0, PageSize), out int size)
                        ? buffer.AsMemory(0, size) : default,
                    (target, child, usn) => ConfirmNtfsFile(volume, target, child, usn),
                    () => Query(_volume));
            }
            finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception)
        {
            // Optional proof only. A later unknown close must still invalidate.
        }
    }

    private bool ConfirmNtfsDeletes(UInt128 parent, Watermark start, Watermark end,
        byte[] buffer, ReadBudget budget, out NtfsDeletes.Recovery recovery, out bool timedOut)
    {
        recovery = default;
        timedOut = false;
        try
        {
            if (VolumeFormat != "NTFS") return false;
            var volume = FileIdentity.Read(_volume).Volume;
            bool unavailable = false;
            bool success = NtfsDeletes.Verify(parent, volume, start, end, budget,
                pendingNtfs, ntfsDestination, probe: false, closedBeforeWatch: null,
                position => ReadPage(_volume, start.Journal, position,
                    buffer.AsSpan(0, PageSize), out int size)
                    ? buffer.AsMemory(0, size) : default,
                (id, usn) =>
                {
                    var state = ConfirmNtfsFile(volume, parent, id, usn);
                    unavailable |= state is NtfsDeletes.FileState.Gone or NtfsDeletes.FileState.Unavailable;
                    return state;
                },
                (source, allowLfs) => allowLfs && snapshots?.IsUnlinkSource(source, parent) == true ||
                    OutsideWatch(source),
                () => Query(_volume), out recovery, out timedOut);
            if (!success && !timedOut && unavailable)
                GapDetail ??= GapDetailCode.NtfsUnlinkUnavailable;
            return success;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return false;
        }
    }

    // Check the ID, link count, final path and USN on the same handle.
    // FSCTL_READ_FILE_USN_DATA returns the latest USN, but its Reason
    // field is not valid. Use the reason from the volume journal only.
    private NtfsDeletes.FileState ConfirmNtfsFile(ulong volume, UInt128 parent, UInt128 child, long usn)
    {
        using var file = OpenById(child, true);
        if (file.IsInvalid)
            return Marshal.GetLastPInvokeError() == 87
                ? NtfsDeletes.FileState.Gone : NtfsDeletes.FileState.Unavailable;
        if (FileIdentity.Read(file) != new FileIdentity(volume, child) ||
            !FileIdentity.IsUnlinkedFile(file)) return NtfsDeletes.FileState.Invalid;
        Span<char> path = stackalloc char[512];
        if (!IsNtfsDeletePath(_root, path[..ReadPath(file, path)]))
            return NtfsDeletes.FileState.Invalid;
        return HasFileUsn(file, child, parent, usn)
            ? NtfsDeletes.FileState.Verified : NtfsDeletes.FileState.Invalid;
    }

    private static bool HasFileUsn(SafeFileHandle file, UInt128 child, UInt128 parent, long usn) =>
        FileUsn(file, child, parent) == usn;

    private static long? FileUsn(SafeFileHandle file, UInt128 child, UInt128 parent)
    {
        const uint readFileUsn = 0x900eb;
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
                ReadUInt128LittleEndian(data[24..]) == parent ?
                ReadInt64LittleEndian(data[40..]) : null;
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
