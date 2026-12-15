using static System.Buffers.Binary.BinaryPrimitives;

namespace FastGit;

// ReFS can remove the name of an open file long before the final handle
// closes. The latter record has no parent. A link change alone cannot tell
// us whether the last name was removed or another name was added. Require
// the complete history of a new, single-directory file, including its birth.
internal sealed class DeferredDeletes
{
    internal const int Limit = 32;
    internal static bool IsDetail(string? detail) => detail is
        "parentless directory" or "parentless data change" or
        "parentless link change" or "unclassified parentless record" or
        "delete in Git metadata" or "delete history limit" or
        "delete history incomplete" or "delete history window exhausted" or
        "delete history mismatch" or
        "delete history changed" or "delete parent in scope" or
        "delete parent unavailable";

    private const uint Create = 0x100, Extend = 2, Delete = 0x200;
    private const uint OldName = 0x1000, NewName = 0x2000;
    private const uint Link = 0x10000, Close = 0x80000000;
    private static ReadOnlySpan<uint> Sequence =>
    [
        Create, Create | Extend, Create | Extend | Close,
        OldName, NewName, NewName | Close, Link | Close, Delete | Close
    ];

    private sealed class History(long terminal)
    {
        internal UInt128 Parent;
        internal int Step;

        internal bool Record(long usn, UInt128 parent, uint reason)
        {
            if (Step == 0) Parent = parent;
            // A temporary file need not have been renamed.
            if (Step == 3 && reason == (Link | Close)) Step = 6;
            if (Step >= Sequence.Length || reason != Sequence[Step])
                return false;
            return ++Step == Sequence.Length
                ? parent == 0 && usn == terminal
                : parent != 0 && parent == Parent && usn < terminal;
        }
    }

    private readonly Dictionary<UInt128, History> files = [];
    private readonly HashSet<UInt128> parents = [];
    internal long First { get; private set; } = long.MaxValue;
    internal int Count => files.Count;
    internal bool MissingStart { get; private set; }

    internal bool Add(UInt128 child, long usn)
    {
        if (child == 0 || usn < 0 || files.Count >= Limit ||
            !files.TryAdd(child, new History(usn))) return false;
        First = Math.Min(First, usn);
        return true;
    }

    internal void Rewind()
    {
        parents.Clear();
        MissingStart = false;
        foreach (var file in files.Values) file.Step = 0;
    }

    // This is a separate, bounded read. Never deliver a historical event
    // to the active worktree, index or LFS observers a second time.
    internal bool Replay(ReadOnlySpan<byte> page, ref long position, long end)
    {
        if (page.Length <= 8 || position < 0) return false;
        long next = ReadInt64LittleEndian(page);
        long minimum = position;
        page = page[8..];
        while (!page.IsEmpty)
        {
            int size = JournalFence.RecordSize(page, minimum, next,
                out long usn, out bool extended);
            if (size == 0 || !extended || ReadUInt16LittleEndian(page[6..]) != 0)
                return false;
            if (usn >= end) break;
            minimum = usn + 1;
            var child = ReadUInt128LittleEndian(page[8..]);
            var parent = ReadUInt128LittleEndian(page[24..]);
            uint reason = ReadUInt32LittleEndian(page[56..]);
            var attrs = (FileAttributes)ReadUInt32LittleEndian(page[68..]);
            if (files.ContainsKey(parent)) return false;
            if (files.TryGetValue(child, out var file))
            {
                if (file.Step == 0 && reason != Create)
                {
                    MissingStart = true;
                    return false;
                }
                if (attrs != FileAttributes.Archive ||
                    ReadUInt32LittleEndian(page[60..]) != 0 ||
                    !file.Record(usn, parent, reason)) return false;
                parents.Add(file.Parent);
            }
            // A directory or one of its ancestors could have moved out
            // of the worktree. Its present location would be misleading.
            if (parents.Count != 0)
            {
                bool directory = (attrs & FileAttributes.Directory) != 0;
                if (directory && (reason & (OldName | NewName | 0x100000)) != 0 ||
                    parents.Contains(child) &&
                    (!directory || (reason & (Create | Delete | Link)) != 0))
                    return false;
            }
            page = page[size..];
        }
        position = Math.Min(next, end);
        return true;
    }

    internal bool Confirm(Func<UInt128, bool> outside) =>
        files.Count != 0 && files.Values.All(file => file.Step == Sequence.Length) &&
        parents.All(outside);
}

internal sealed unsafe partial class JournalFence
{
    // Only take this path for parentless final closes. The original
    // cursor can be newer than both creation and unlink. Start with a
    // short interval, then try a wider one only if creation was missing.
    private bool ConfirmDeletes(DeferredDeletes deletes, long start,
        Watermark end, byte[] buffer, ReadBudget budget)
    {
        GapDetail = "delete history incomplete";
        if (_layout == null || !IsReFS()) return false;
        int maxHistory = budget.BeginHistory();
        ReadOnlySpan<int> distances = [512 * 1024, 4 * 1024 * 1024, maxHistory];
        foreach (int distance in distances)
        {
            // Never cut off an earlier conflicting event in this drain.
            long first = Math.Max(end.First, Math.Min(start,
                (deletes.First - distance) & ~4095L));
            deletes.Rewind();
            if (!Replay(first, end.Next))
            {
                if (deletes.MissingStart && first != end.First) continue;
                return false;
            }
            if (!deletes.Confirm(id => InBudget() && OutsideWatch(id))) return false;

            // The name returned by OpenFileById must still be covered
            // by the history, including ancestor renames. Check records
            // appended during resolution without advancing the real cursor.
            if (Query(_volume) is not { } mark || !mark.Covers(end) ||
                mark.First > first || mark.Next != end.Next &&
                (!Replay(end.Next, mark.Next) ||
                 Query(_volume) is not { } latest || !latest.Covers(mark) ||
                 latest.First > first))
            {
                if (GapDetail != "delete history limit") GapDetail = "delete history changed";
                return false;
            }
            if (!InBudget()) return false;
            GapDetail = null;
            return true;
        }
        // The journal still has older records. A foreground read may
        // reach them even if the shorter scan probe could not.
        GapDetail = "delete history window exhausted";
        return false;

        bool InBudget()
        {
            if (!budget.Expired) return true;
            GapDetail = "delete history limit";
            return false;
        }

        bool Replay(long position, long through)
        {
            // Leave room for the current drain and page alignment.
            if (through - position > maxHistory + 1024 * 1024)
            {
                GapDetail = "delete history limit";
                return false;
            }
            while (position < through)
            {
                if (!InBudget() || !ReadPage(_volume, end.Journal, position,
                    buffer.AsSpan(0, PageSize), out int size)) return false;
                if (!deletes.Replay(buffer.AsSpan(0, size), ref position, through))
                {
                    if (!deletes.MissingStart) GapDetail = "delete history mismatch";
                    return false;
                }
            }
            return true;
        }
    }

    private bool IsReFS()
    {
        try { return new DriveInfo(_layout!.Root).DriveFormat == "ReFS"; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private bool OutsideWatch(UInt128 parent)
    {
        using var directory = OpenById(parent, true);
        Span<char> buffer = stackalloc char[4096];
        int length = ReadPath(directory, buffer);
        var path = buffer[..length].TrimEnd('\\');
        if (path.Length < 7 || !path.StartsWith(_root.AsSpan(0, 6),
            StringComparison.OrdinalIgnoreCase))
        {
            GapDetail = "delete parent unavailable";
            return false;
        }
        string location = path.ToString();
        if (FileIdentity.At(location) is not { } identity || identity.Id != parent)
        {
            GapDetail = "delete parent unavailable";
            return false;
        }
        if (!OutsideMetadata(_layout!.GitDir) ||
            _layout.CommonDir != _layout.GitDir && !OutsideMetadata(_layout.CommonDir))
            return false;
        if (Inside(location, _root) || _layout.HasInputIn(location[4..], identity))
        {
            GapDetail = "delete parent in scope";
            return false;
        }
        return true;

        // A linked worktree can refer to a Git directory via another
        // drive letter. Compare the same canonical paths as the watch.
        bool OutsideMetadata(string root)
        {
            using var folder = CreateFileW(root, 0, ShareAll, 0,
                FileMode.Open, BackupSemantics, 0);
            Span<char> name = stackalloc char[4096];
            int size = ReadPath(folder, name);
            if (size > 0 && !Inside(location, name[..size].TrimEnd('\\'))) return true;
            GapDetail = size == 0 ? "delete parent unavailable" : "delete in Git metadata";
            return false;
        }

        static bool Inside(ReadOnlySpan<char> path, ReadOnlySpan<char> root) =>
            path.StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
            (path.Length == root.Length || path[root.Length] == '\\');
    }
}
