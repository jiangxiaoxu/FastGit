using System.Buffers;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using static System.Buffers.Binary.BinaryPrimitives;

namespace FastGit;

// USN 只补充 DirectoryWatch. NTFS 可能合并同一文件在关闭前的多次写入.
internal sealed unsafe partial class JournalFence : IDisposable
{
    private const uint QueryJournal = 0x900f4;
    private const uint ReadUnprivilegedJournal = 0x903ab;
    private const int BackupSemantics = 0x02000000;
    private const FileShare ShareAll = FileShare.ReadWrite | FileShare.Delete;
    private const int PageSize = 64 * 1024;
    private const int BasePages = 4;
    private const int InlineParents = 128;

    private readonly SafeFileHandle _volume;
    private readonly string _root;
    private Watermark? _cursor;

    public bool RetryLater { get; private set; }

    public const string DeletedDirectory =
        "USN ambiguous or deleted worktree directory";
    internal readonly record struct DeletedTree(string Parent, int Count);

    // Keep the original small batch even on slow volumes. Extra pages,
    // parents and a deletion race share one deadline to leave room for
    // the rest of a 50 ms writer probe.
    internal struct ReadBudget(TimeProvider clock)
    {
        private readonly long started = clock.GetTimestamp();
        private int pages;

        public bool Extended { get; private set; }
        public readonly bool Expired => Extended &&
            clock.GetElapsedTime(started) >= TimeSpan.FromMilliseconds(12);

        public bool TryBeginPage()
        {
            if (++pages > BasePages) Extend();
            return !Expired;
        }

        public void Extend() => Extended = true;
    }

    internal readonly record struct Watermark(ulong Journal, long First, long Next)
    {
        public bool Covers(Watermark previous) =>
            Journal == previous.Journal && First <= previous.Next && previous.Next <= Next;

        // A read can return records appended after the first query.
        // Confirm coverage, but never skip unread records from the
        // second query.
        public Watermark? ReadThrough(long position, Watermark? current) =>
            current is { } latest && latest.Covers(this) &&
            Next <= position && position <= latest.Next
                ? latest with { Next = position } : null;
    }

    internal readonly record struct ParentId(UInt128 Value, bool Extended)
    {
        public bool DeletedSubtree { get; init; }
        // Zero once any record in the chain is not a plain deletion.
        public int PureDeletes { get; init; }
        public UInt128 FirstChild { get; init; }
        public bool Ambiguous { get; init; }

        // Metadata has its own rules for maintenance and cookie traffic.
        public bool BlocksRenewal(string parent) =>
            (FirstChild == 0 || Ambiguous) && parent != ".git" &&
            !parent.StartsWith(".git/", StringComparison.Ordinal);
    }

    // Keep one complete batch, including deletion chains spanning pages.
    // The shortest aligned V2 record is 64 bytes. Reserve for the whole
    // page before parsing so that no partial page has to be replayed.
    internal ref struct ParentBatch(Span<ParentId> initial)
    {
        private const int ShortestRecord = 64;
        internal const int Limit = BasePages * PageSize / ShortestRecord;
        private Span<ParentId> storage = initial;
        private ParentId[]? rented;
        private int count;
        private ParentId? missing;

        public readonly ReadOnlySpan<ParentId> Items => storage[..count];

        // Only an explicit directory deletion can remove the failed ID
        // from this batch. A later successful open is not sufficient.
        public readonly bool CanResolve => missing is not { } id ||
            FindId(Items, id) < 0;

        public bool TryFollowDeletion(ParentId id, ref ReadBudget budget)
        {
            if (missing != null || FindId(Items, id) < 0) return false;
            missing = id;
            budget.Extend();
            return true;
        }

        public bool Append(scoped ReadOnlySpan<byte> page, ref long position,
            ref ReadBudget budget, out bool full)
        {
            int possible = count + (page.Length - 8) / ShortestRecord;
            int capacity = Math.Min(possible, Limit);
            if (capacity > storage.Length)
            {
                var next = ArrayPool<ParentId>.Shared.Rent(capacity);
                Items.CopyTo(next);
                ReleaseStorage();
                rented = next;
                storage = next.AsSpan(0, Math.Min(next.Length, Limit));
            }
            return ParsePage(page, ref position, storage, ref count,
                ref budget, out full);
        }

        private void ReleaseStorage()
        {
            if (rented == null) storage.Clear();
            else ArrayPool<ParentId>.Shared.Return(rented, clearArray: true);
            storage = default;
            rented = null;
        }

        public void Dispose()
        {
            ReleaseStorage();
            count = 0;
            missing = null;
        }
    }

    private JournalFence(SafeFileHandle volume, string root, Watermark cursor)
    {
        _volume = volume;
        _root = root;
        _cursor = cursor;
    }

    public static JournalFence? TryOpen(string root)
    {
        if (!OperatingSystem.IsWindows() || Path.GetPathRoot(root) is not { Length: 3 } drive ||
            GetDriveTypeW(drive) != DriveType.Fixed)
            return null;

        // 两端均按句柄取得规范路径, 避免盘符别名或不同卷导致漏报.
        using var directory = CreateFileW(root, 0, ShareAll, 0, FileMode.Open, BackupSemantics, 0);
        Span<char> path = stackalloc char[4096];
        int length = ReadPath(directory, path);
        if (!path[..length].StartsWith(@"\\?\" + drive, StringComparison.OrdinalIgnoreCase))
            return null;
        string canonical = path[..length].TrimEnd('\\').ToString();

        // 打开卷根目录, 不需要管理员权限. 能查询水位不代表支持无特权读取.
        var volume = CreateFileW(drive, 0, ShareAll, 0, FileMode.Open, BackupSemantics, 0);
        if (!volume.IsInvalid && Query(volume) is { } mark &&
            ReadPage(volume, mark.Journal, mark.Next, stackalloc byte[1024], out _))
            return new JournalFence(volume, canonical, mark);
        volume.Dispose();
        return null;
    }

    public void Dispose() => _volume.Dispose();

    // A non-null result requires a fresh baseline. Do not report the
    // names or file IDs of other directories on the volume.
    public string? Drain(HashSet<string> directories, out bool ambiguous,
        out DeletedTree? deleted)
    {
        ambiguous = false;
        deleted = null;
        var previous = _cursor;
        _cursor = Query(_volume);
        if (previous is not { } start || _cursor is not { } end ||
            !end.Covers(start))
            return "USN journal discontinuity";
        if (start.Next == end.Next)
            return null;

        var parents = new ParentBatch(stackalloc ParentId[InlineParents]);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(PageSize);
        try
        {
            var budget = new ReadBudget(TimeProvider.System);
            var changed = new List<string>();
            long position = start.Next;
            while (true)
            {
                while (position < end.Next)
                {
                    if (!budget.TryBeginPage()) return TimeLimit();
                    if (!ReadPage(_volume, start.Journal, position,
                        buffer.AsSpan(0, PageSize), out int size))
                        return "USN read failed";
                    if (!parents.Append(buffer.AsSpan(0, size), ref position,
                        ref budget, out bool full))
                    {
                        if (budget.Expired) return TimeLimit();
                        RetryLater = full;
                        return full ? "USN parent limit" : "USN invalid page";
                    }
                }

                // Recheck extended reads even on an exact page boundary.
                if (budget.Expired) return TimeLimit();
                var consumed = end;
                if (budget.Extended || position > end.Next)
                {
                    if (start.ReadThrough(position, Query(_volume))
                        is not { } confirmed)
                        return "USN journal discontinuity";
                    consumed = confirmed;
                }

                if (!parents.CanResolve)
                    return "USN parent open failed: 87";

                var error = Resolve(parents.Items, buffer, budget, changed,
                    out var uncertain, out var candidate, out var vanished);
                if (error == null)
                {
                    _cursor = consumed;
                    ambiguous = uncertain;
                    deleted = candidate;
                    directories.UnionWith(changed);
                    return null;
                }
                // ReFS can report ERROR_INVALID_PARAMETER for a parent
                // deleted between the read and OpenFileById. Follow one
                // continuous suffix, then resolve all parents again.
                if (vanished is not { } id ||
                    !parents.TryFollowDeletion(id, ref budget))
                    return error;
                if (budget.Expired) return TimeLimit();
                if (Query(_volume) is not { } latest ||
                    !latest.Covers(start) || latest.Next < position)
                    return "USN journal discontinuity";
                if (latest.Next == position) return error;
                end = latest;
                changed.Clear();
            }
        }
        finally
        {
            parents.Dispose();
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private string? Resolve(ReadOnlySpan<ParentId> parents, byte[] buffer,
        ReadBudget budget, List<string> changed, out bool ambiguous,
        out DeletedTree? candidate, out ParentId? vanished)
    {
        ambiguous = false;
        candidate = null;
        vanished = null;
        var path = MemoryMarshal.Cast<byte, char>(buffer.AsSpan(0, PageSize));
        foreach (ParentId id in parents)
        {
            if (budget.Expired) return TimeLimit();
            using var directory = OpenParent(id);
            if (directory.IsInvalid)
            {
                const int accessDenied = 5, invalidParameter = 87;
                int error = Marshal.GetLastPInvokeError();
                RetryLater = error == accessDenied;
                if (error == invalidParameter) vanished = id;
                return $"USN parent open failed: {error}";
            }
            int length = ReadPath(directory, path);
            if (length == 0) return "USN parent path unavailable";
            int before = changed.Count;
            if (!CollectDirectory(_root, path[..length], changed,
                id, ref candidate))
                return DeletedDirectory;
            if (changed.Count != before && id.BlocksRenewal(changed[^1]))
                ambiguous = true;
        }
        return budget.Expired ? TimeLimit() : null;
    }

    private string TimeLimit()
    {
        RetryLater = true;
        return "USN time limit";
    }

    private static Watermark? Query(SafeFileHandle volume)
    {
        Span<byte> data = stackalloc byte[128];
        fixed (byte* output = data)
        {
            if (DeviceIoControl(volume, QueryJournal, null, 0, output, data.Length, out int size, 0) == 0 ||
                size < 60 || ReadUInt16LittleEndian(data[56..]) > 3 || ReadUInt16LittleEndian(data[58..]) < 2)
                return null;
        }
        long first = Math.Max(ReadInt64LittleEndian(data[8..]), ReadInt64LittleEndian(data[24..]));
        long next = ReadInt64LittleEndian(data[16..]);
        return first >= 0 && next >= first ? new Watermark(ReadUInt64LittleEndian(data), first, next) : null;
    }

    private static bool ReadPage(SafeFileHandle volume, ulong journal, long start, Span<byte> buffer, out int size)
    {
        // READ_USN_JOURNAL_DATA_V1. 全部原因, 不等待关闭或更多记录.
        Span<byte> request = stackalloc byte[48];
        request.Clear();
        WriteInt64LittleEndian(request, start);
        WriteUInt32LittleEndian(request[8..], uint.MaxValue);
        WriteUInt64LittleEndian(request[32..], journal);
        WriteUInt16LittleEndian(request[40..], 2);
        WriteUInt16LittleEndian(request[42..], 3);
        fixed (byte* input = request, output = buffer)
            return DeviceIoControl(volume, ReadUnprivilegedJournal, input, request.Length, output,
                buffer.Length, out size, 0) != 0 && size >= 8 && size <= buffer.Length;
    }

    internal static bool ParsePage(ReadOnlySpan<byte> data, ref long position,
        Span<ParentId> parents, ref int count, ref ReadBudget budget,
        out bool full)
    {
        full = false;
        if (data.Length <= 8)
            return false;
        long next = ReadInt64LittleEndian(data);
        data = data[8..];
        long previous = position;
        while (!data.IsEmpty)
        {
            if (budget.Expired || data.Length < 8)
                return false;
            int size = ReadInt32LittleEndian(data);
            int version = ReadUInt16LittleEndian(data[4..]);
            bool extended = version == 3;
            if (version is not (2 or 3) || size < (extended ? 76 : 60) ||
                (size & 7) != 0 || size > data.Length)
                return false;

            long usn = ReadInt64LittleEndian(data[(extended ? 40 : 24)..]);
            if (usn < previous || usn >= next)
                return false;
            previous = usn;
            var id = ReadId(data[(extended ? 24 : 16)..], extended);
            var child = ReadId(data[8..], extended);
            int parent = FindId(parents[..count], id);
            bool first = parent < 0;
            if (first)
            {
                if (id.Value == 0) return false;
                if (count == InlineParents)
                {
                    budget.Extend();
                    if (budget.Expired) return false;
                }
                if (count == parents.Length)
                {
                    full = true;
                    return false;
                }
                parent = count++;
                parents[parent] = id with { FirstChild = child.Value };
            }

            // One notification can cover repeated writes to one file.
            // It cannot account for a sibling, an ACL change or a
            // directory swap. Keep that uncertainty across page breaks.
            const uint create = 0x100, delete = 0x200, security = 0x800;
            const uint rename = 0x3000, hardLink = 0x10000;
            const uint reparse = 0x100000;
            int offset = extended ? 56 : 40;
            uint reason = ReadUInt32LittleEndian(data[offset..]);
            var attrs = (FileAttributes)ReadUInt32LittleEndian(
                data[(offset + 12)..]);
            bool directory = (attrs & FileAttributes.Directory) != 0;
            int deletes = parents[parent].PureDeletes;
            if (first || deletes > 0)
            {
                const uint close = 0x80000000;
                bool plain = child.Value != 0 && reason == (delete | close)
                    && (attrs & FileAttributes.ReparsePoint) == 0;
                parents[parent] = parents[parent] with
                {
                    PureDeletes = plain ? deletes + 1 : 0
                };
            }
            if (parents[parent].FirstChild != child.Value ||
                (reason & (security | hardLink | reparse)) != 0 ||
                directory && (reason & (create | delete | rename)) != 0)
                parents[parent] = parents[parent] with { Ambiguous = true };

            // A directory removed in this batch cannot be opened by ID.
            // Roll up the entire chain. A prior rename, link or other
            // edit must still disqualify the surviving parent.
            if (directory && (reason & delete) != 0)
            {
                int old = FindId(parents[..count], child);
                if (old == parent) return false;
                if (old >= 0)
                {
                    int descendants = parents[old].PureDeletes;
                    deletes = parents[parent].PureDeletes;
                    parents[parent] = parents[parent] with
                    {
                        DeletedSubtree = true,
                        PureDeletes = deletes > 0 && descendants > 0
                            ? deletes + descendants : 0
                    };
                    parents[old] = parents[--count];
                }
            }
            data = data[size..];
        }
        position = next;
        return true;
    }

    private static ParentId ReadId(ReadOnlySpan<byte> data, bool extended) =>
        new(extended ? ReadUInt128LittleEndian(data) :
            ReadUInt64LittleEndian(data), extended);

    private static int FindId(ReadOnlySpan<ParentId> parents, ParentId id)
    {
        for (int i = 0; i < parents.Length; i++)
            if (parents[i].Extended == id.Extended &&
                parents[i].Value == id.Value)
                return i;
        return -1;
    }

    private SafeFileHandle OpenParent(ParentId id)
    {
        // FILE_ID_DESCRIPTOR. ReFS 目录 ID 低 64 位可能全为零.
        Span<byte> descriptor = stackalloc byte[24];
        WriteInt32LittleEndian(descriptor, descriptor.Length);
        WriteInt32LittleEndian(descriptor[4..], id.Extended ? 2 : 0);
        WriteUInt128LittleEndian(descriptor[8..], id.Value);
        fixed (byte* data = descriptor)
            return OpenFileById(_volume, data, 0, ShareAll, 0, BackupSemantics);
    }

    private static int ReadPath(SafeFileHandle handle, Span<char> path)
    {
        if (handle.IsInvalid)
            return 0;
        fixed (char* output = path)
        {
            int size = GetFinalPathNameByHandleW(handle, output, path.Length, 0);
            return size > 0 && size < path.Length ? size : 0;
        }
    }

    internal static bool CollectDirectory(string root, ReadOnlySpan<char> path,
        List<string> changed, ParentId id, ref DeletedTree? candidate)
    {
        path = path.TrimEnd('\\');
        if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase) ||
            (path.Length > root.Length && path[root.Length] != '\\'))
            return true;
        // 无法区分根目录大小写变化和同名的大小写敏感目录时, 不发布路径.
        if (!path.StartsWith(root, StringComparison.Ordinal)) return false;
        string parent = path.Length == root.Length ? "" :
            path[(root.Length + 1)..].ToString().Replace('\\', '/');
        // Rebase removes its own progress directories. A surviving
        // parent strictly inside .git can only cover Git metadata.
        // Observation still checks those events and repository stamps.
        if (id.DeletedSubtree && parent != ".git" &&
            !parent.StartsWith(".git/", StringComparison.Ordinal))
        {
            // Observation must still prove the boundary and match the
            // whole deletion to notifications before allowing a relist.
            if (parent.Length == 0 || id.PureDeletes < 2 ||
                candidate != null) return false;
            candidate = new(parent, id.PureDeletes);
        }
        changed.Add(parent);
        return true;
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial DriveType GetDriveTypeW(string root);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string path, int access, FileShare share, nint security,
        FileMode mode, int flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial SafeFileHandle OpenFileById(SafeFileHandle volume, byte* id, int access, FileShare share,
        nint security, int flags);

    [LibraryImport("kernel32.dll")]
    private static partial int GetFinalPathNameByHandleW(SafeFileHandle handle, char* path, int capacity, int flags);

    [LibraryImport("kernel32.dll")]
    private static partial int DeviceIoControl(SafeFileHandle handle, uint code, byte* input, int inputLength,
        byte* output, int outputLength, out int size, nint overlapped);
}
