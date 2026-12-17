using System.Buffers;
using System.ComponentModel;
using System.Runtime.InteropServices;
using static System.Buffers.Binary.BinaryPrimitives;

namespace FastGit;

internal sealed unsafe partial record TreeScan(IndexEntry[] Candidates,
    string[] Others, int Directories, int OtherCount)
{
    internal UInt128[] FileIds { get; private init; } = [];
    public static TreeScan Read(string root, GitIndex index, bool trustCTime,
        long indexSeconds, CancellationToken stop = default)
    {
        if (!OperatingSystem.IsWindows()) throw new NotSupportedException("Windows directory enumeration is required.");
        stop.ThrowIfCancellationRequested();
        return new Walker(root, index, trustCTime, indexSeconds, stop).Read();
    }

    // Git supplies the status for small indexes, but a write through
    // an external link can have both its watch event and USN parent
    // outside the tree. Read just the IDs from tracked directories.
    internal static TrackedFileIds Track(string root, GitIndex index)
    {
        try { return new Walker(root, index, false, 0, default).Track(); }
        catch (Exception e) when (e is IOException or NotSupportedException)
        {
            // A wide directory or an unusual index can make enumeration
            // more expensive than looking up the tracked names directly.
            var ids = new UInt128[index.Entries.Length];
            for (int i = 0; i < ids.Length; i++)
                if (index.Entries[i].Mode is 0x81a4 or 0x81ed)
                    ids[i] = FileIdentity.At(Path.Combine(root, index.Entries[i].Path))?.Id ?? 0;
            return new(index, ids);
        }
    }

    // Parallel.For can combine an interrupted reader with a sibling
    // that failed to open a directory removed during the same scan.
    internal static bool CanDiscard(AggregateException error, CancellationToken stop) =>
        error.InnerExceptions.Count != 0 && error.InnerExceptions.All(e =>
            e is IOException or NotSupportedException or UnauthorizedAccessException ||
            e is OperationCanceledException cancelled && stop.IsCancellationRequested &&
                cancelled.CancellationToken == stop);

    // 文件 ID 直接使用索引下标. 目录 ID 取反, 路径借用第一条子项的前缀.
    // 查询直接使用 Win32 文件名组成的 span, 不给每个目录和文件分配字符串.
    private sealed class Walker(string root, GitIndex index, bool trustCTime,
        long indexSeconds, CancellationToken stop) :
        IEqualityComparer<int>, IAlternateEqualityComparer<ReadOnlySpan<char>, int>
    {
        private readonly List<(int First, int Length)> directories = [default];
        private HashSet<int> names = null!;
        private int[] queue = null!;
        private int queued = 1;
        private bool[] visited = null!;
        private readonly StatMatch[] state = new StatMatch[index.Entries.Length];
        private readonly UInt128[] ids = new UInt128[index.Entries.Length];
        private readonly StatScan.CandidateBudget candidates = new(index.Entries.Length);
        private readonly List<string> others = [];
        private readonly List<string> folders = [];
        private readonly PathBudget budget = new();
        private int otherCount;

        private ReadOnlySpan<char> Name(int id)
        {
            if (id >= 0) return index.Entries[id].Path;
            if (id == -1) return [];
            var (first, length) = directories[~id];
            return index.Entries[first].Path.AsSpan(0, length);
        }

        public bool Equals(int left, int right) => Equals(Name(left), right);
        public bool Equals(ReadOnlySpan<char> left, int right) => left.Equals(Name(right), StringComparison.OrdinalIgnoreCase);
        public int GetHashCode(int id) => GetHashCode(Name(id));
        public int GetHashCode(ReadOnlySpan<char> path) => string.GetHashCode(path, StringComparison.OrdinalIgnoreCase);
        public int Create(ReadOnlySpan<char> path) => throw new NotSupportedException("Index lookup is read-only.");

        private int identityPages;

        public TrackedFileIds Track()
        {
            Walk(idsOnly: true);
            return new(index, ids);
        }

        private void Walk(bool idsOnly)
        {
            // 同一目录的全部条目在 Git 的字节序中连续, 只需检查相邻路径未共享的部分.
            ReadOnlySpan<char> previous = default;
            for (int i = 0; i < index.Entries.Length; i++)
            {
                ref readonly var entry = ref index.Entries[i];
                if (!idsOnly && (entry.Stage != 0 || entry.Mode == 0xe000 ||
                    entry.SkipWorktree || entry.IntentToAdd || entry.AssumeValid))
                    throw new NotSupportedException("Unsupported index entry in tree scan.");
                var path = entry.Path.AsSpan();
                int start = previous.CommonPrefixLength(path);
                int slash;
                while ((slash = path[start..].IndexOf('/')) >= 0)
                {
                    directories.Add((i, start + slash));
                    start += slash + 1;
                }
                previous = path;
            }
            names = new HashSet<int>(index.Entries.Length + directories.Count, this);
            for (int i = -directories.Count; i < index.Entries.Length; i++)
                if (i != -1 && !names.Add(i))
                    throw new NotSupportedException("Ambiguous index paths in tree scan.");

            string prefix = Path.GetFullPath(root).Replace('/', '\\').TrimEnd('\\') + "\\";
            if (!prefix.StartsWith(@"\\?\", StringComparison.Ordinal))
                prefix = prefix.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + prefix[2..] : @"\\?\" + prefix;
            if (prefix.Length >= 32767) throw new NotSupportedException("Worktree path exceeds the Windows path limit.");

            // 每层结束才读取下层队列. 同一路径只由其父目录的枚举线程处理.
            queue = new int[directories.Count];
            visited = new bool[directories.Count];
            visited[0] = true;
            var options = StatScan.Options(root, stop);
            try
            {
                int start = 0;
                while (start < queued)
                {
                    int end = queued;
                    Parallel.For(start, end, options, () =>
                    {
                        var buffer = ArrayPool<char>.Shared.Rent(65536);
                        prefix.AsSpan().CopyTo(buffer);
                        return buffer;
                    }, (i, loop, buffer) =>
                    {
                        Visit(queue[i], buffer.AsSpan(0, 32768),
                            buffer.AsSpan(32768, 32768), prefix.Length, idsOnly, loop);
                        return buffer;
                    }, buffer => ArrayPool<char>.Shared.Return(buffer));
                    start = end;
                }
            }
            catch (AggregateException error) when (CanDiscard(error, stop))
            {
                stop.ThrowIfCancellationRequested();
                throw new NotSupportedException(error.InnerExceptions[0].Message, error);
            }
        }

        public TreeScan Read()
        {
            Walk(idsOnly: false);
            // 先限制候选量, 批量删除无需为每项单独打开父目录后才回退.
            var selected = new int[candidates.Capacity];
            int count = 0;
            for (int i = 0; i < state.Length; ++i)
            {
                if (state[i] == StatMatch.Clean) continue;
                if (state[i] == StatMatch.Missing && candidates.Reserve(state[i]) < 0)
                    throw new NotSupportedException("Too many tracked changes for tree scan.");
                selected[count++] = i;
            }
            var entries = new IndexEntry[count];
            for (int i = 0; i < count; i++)
            {
                stop.ThrowIfCancellationRequested();
                int id = selected[i];
                entries[i] = index.Entries[id];
                if (state[id] == StatMatch.Missing) PathProbe.RequireMissing(Path.Combine(root, entries[i].Path));
            }
            if (queued != directories.Count)
            {
                for (int i = 1; i < directories.Count; ++i)
                {
                    if (visited[i]) continue;
                    stop.ThrowIfCancellationRequested();
                    try { _ = File.GetAttributes(Path.Combine(root, Name(~i).ToString())); }
                    catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { continue; }
                    throw new IOException("Directory enumeration omitted an existing tracked directory.");
                }
            }
            // A wide untracked set can be enumerated by Git separately.
            // Keep the tracked scan and never expose a partial path list.
            if (otherCount != others.Count)
                return new(entries, [], queued, otherCount)
                {
                    FileIds = ids
                };
            var paths = others.ToArray();
            if (new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase).Count != paths.Length)
                throw new NotSupportedException("Ambiguous untracked paths in tree scan.");
            Array.Sort(paths, GitPath.Compare);
            return new(entries, paths, queued, otherCount)
            {
                Root = root,
                FileIds = ids,
                Folders = folders
            };
        }

        private void Visit(int directory, Span<char> buffer,
            Span<char> namesBuffer, int rootLength, bool idsOnly, ParallelLoopState loop)
        {
            var parent = Name(~directory);
            var disk = buffer[rootLength..];
            var path = namesBuffer[..disk.Length];
            int offset = parent.IsEmpty ? 0 : parent.Length + 1;
            if (offset + 2 > path.Length) throw new NotSupportedException("Directory path exceeds the Windows path limit.");
            parent.Replace(disk, '/', '\\');
            disk[parent.Length] = '\0';
            const int listDirectory = 1, backupSemantics = 0x02000000;
            const FileShare share = FileShare.ReadWrite | FileShare.Delete;
            nint handle;
            fixed (char* pattern = buffer)
                handle = CreateFileW(pattern, listDirectory, share, 0,
                    FileMode.Open, backupSemantics, 0);
            if (handle == -1)
            {
                int error = Marshal.GetLastPInvokeError();
                throw new IOException("Cannot enumerate worktree directory.", new Win32Exception(error));
            }
            try
            {
                parent.CopyTo(path);
                if (offset > 0)
                {
                    path[offset - 1] = '/';
                    disk[offset - 1] = '\\';
                }
                var lookup = names.GetAlternateLookup<ReadOnlySpan<char>>();
                Span<byte> page = stackalloc byte[4096];
                int cursor = 0;
                while (true)
                {
                    if (cursor == 0)
                    {
                        // A sibling may have exhausted the scan budget.
                        stop.ThrowIfCancellationRequested();
                        if (loop.IsExceptional || !ReadDirectory(handle, page)) break;
                        if (idsOnly && Interlocked.Increment(ref identityPages) > 1024)
                            throw new NotSupportedException("File ID scan limit.");
                    }
                    var name = ReadName(page[cursor..], out int step,
                        out var flags, out var fileId);
                    cursor = step == 0 ? 0 : cursor + step;
                    if (name is "." or ".." || (directory == 0 && name is ".git")) continue;
                    if (name.IsEmpty || name.Length >= path.Length - offset || name[^1] is ' ' or '.' ||
                        (directory == 0 && name.Equals(".git", StringComparison.OrdinalIgnoreCase)))
                        throw new NotSupportedException("Invalid worktree path.");
                    name.CopyTo(path[offset..]);
                    var relative = path[..(offset + name.Length)];
                    if (!lookup.TryGetValue(relative, out int id))
                    {
                        if (idsOnly) continue;
                        Interlocked.Increment(ref otherCount);
                        if (!budget.Include(relative)) continue;
                        string other = relative.ToString();
                        lock (others)
                        {
                            others.Add(other);
                            if (CanDescend(name, flags))
                                folders.Add(other);
                        }
                        continue;
                    }
                    if (!relative.SequenceEqual(Name(id)))
                        throw new NotSupportedException("Index and worktree path casing differ.");
                    bool folder = (flags & FileAttributes.Directory) != 0;
                    bool link = (flags & FileAttributes.ReparsePoint) != 0;
                    if (id < 0)
                    {
                        if (visited[~id] || !folder || link)
                            throw new NotSupportedException("Ambiguous tracked directory.");
                        visited[~id] = true;
                        queue[Interlocked.Increment(ref queued) - 1] = ~id;
                        continue;
                    }
                    if (idsOnly)
                    {
                        if (!folder && !link && index.Entries[id].Mode is 0x81a4 or 0x81ed)
                            ids[id] = fileId;
                        continue;
                    }
                    if (state[id] != StatMatch.Missing || (folder && !link))
                        throw new NotSupportedException("Ambiguous tracked file.");
                    // Directory entries can retain the old size and
                    // timestamps after a write through another hard link.
                    // Confirm tracked names at the file, even on ReFS.
                    ids[id] = fileId;
                    name.CopyTo(disk[offset..]);
                    disk[relative.Length] = '\0';
                    ref readonly var entry = ref index.Entries[id];
                    fixed (char* file = buffer)
                        state[id] = !link && entry.Mode is 0x81a4 or 0x81ed
                            ? StatScan.CompareFile(index, entry, trustCTime, file, indexSeconds)
                            : StatMatch.Recheck;
                    // Count missing names after the walk. Stop early if
                    // known mismatches alone already exceed the limit.
                    if (state[id] != StatMatch.Clean && candidates.Reserve(state[id]) < 0)
                        throw new NotSupportedException("Too many tracked changes for tree scan.");
                }
            }
            finally { CloseHandle(handle); }
        }
    }

    private static bool ReadDirectory(nint handle, Span<byte> page)
    {
        const int extendedDirectoryInfo = 19, noMoreFiles = 18;
        fixed (byte* data = page)
            if (GetFileInformationByHandleEx(handle, extendedDirectoryInfo,
                data, page.Length) != 0) return true;
        int error = Marshal.GetLastPInvokeError();
        if (error == noMoreFiles) return false;
        throw new IOException("Incomplete worktree enumeration.",
            new Win32Exception(error));
    }

    // FILE_ID_EXTD_DIR_INFO has a byte-counted UTF-16 name, a full
    // file ID and a byte offset to the next entry in this page.
    internal static ReadOnlySpan<char> ReadName(ReadOnlySpan<byte> item,
        out int next, out FileAttributes flags, out UInt128 id)
    {
        const int header = 88;
        if (item.Length < header)
            throw new IOException("Short directory entry");
        next = ReadInt32LittleEndian(item);
        flags = (FileAttributes)ReadUInt32LittleEndian(item[56..]);
        int bytes = ReadInt32LittleEndian(item[60..]);
        id = ReadUInt128LittleEndian(item[72..]);
        if (bytes <= 0 || (bytes & 1) != 0 || bytes > item.Length - header ||
            next != 0 && ((next & 7) != 0 || next < header + bytes ||
                next > item.Length - header))
            throw new IOException("Invalid directory entry");
        var name = MemoryMarshal.Cast<byte, char>(item.Slice(header, bytes));
        if (name.ContainsAny('\0', '/', '\\'))
            throw new IOException("Invalid directory name");
        return name;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint CreateFileW(char* path, int access,
        FileShare share, nint security, FileMode mode, int flags,
        nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int GetFileInformationByHandleEx(nint handle,
        int kind, byte* buffer, int length);

    [LibraryImport("kernel32.dll")]
    private static partial int CloseHandle(nint handle);
}
