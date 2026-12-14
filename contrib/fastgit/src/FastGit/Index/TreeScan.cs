using System.Buffers;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace FastGit;

internal sealed unsafe partial record TreeScan(IndexEntry[] Candidates,
    string[] Others, int Directories, int OtherCount)
{
    public static TreeScan Read(string root, GitIndex index, bool trustCTime, long indexSeconds)
    {
        if (!OperatingSystem.IsWindows()) throw new NotSupportedException("Windows directory enumeration is required.");
        return new Walker(root, index, trustCTime, indexSeconds).Read();
    }

    // 文件 ID 直接使用索引下标. 目录 ID 取反, 路径借用第一条子项的前缀.
    // 查询直接使用 Win32 文件名组成的 span, 不给每个目录和文件分配字符串.
    private sealed class Walker(string root, GitIndex index, bool trustCTime, long indexSeconds) :
        IEqualityComparer<int>, IAlternateEqualityComparer<ReadOnlySpan<char>, int>
    {
        private readonly List<(int First, int Length)> directories = [default];
        private HashSet<int> names = null!;
        private int[] queue = null!;
        private int queued = 1;
        private bool[] visited = null!;
        private readonly byte[] state = new byte[index.Entries.Length];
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

        public TreeScan Read()
        {
            // 同一目录的全部条目在 Git 的字节序中连续, 只需检查相邻路径未共享的部分.
            ReadOnlySpan<char> previous = default;
            for (int i = 0; i < index.Entries.Length; i++)
            {
                ref readonly var entry = ref index.Entries[i];
                if (entry.Stage != 0 || entry.Mode == 0xe000 || entry.SkipWorktree || entry.IntentToAdd || entry.AssumeValid)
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
            var options = ScanOptions;
            try
            {
                int start = 0;
                while (start < queued)
                {
                    int end = queued;
                    Parallel.For(start, end, options, () =>
                    {
                        var buffer = ArrayPool<char>.Shared.Rent(32768);
                        prefix.AsSpan().CopyTo(buffer);
                        return buffer;
                    }, (i, _, buffer) =>
                    {
                        Visit(queue[i], buffer.AsSpan(0, 32768), prefix.Length);
                        return buffer;
                    }, buffer => ArrayPool<char>.Shared.Return(buffer));
                    start = end;
                }
            }
            catch (AggregateException error) when (error.InnerExceptions.All(e => e is IOException or NotSupportedException or UnauthorizedAccessException))
            {
                throw new NotSupportedException(error.InnerExceptions[0].Message, error);
            }

            // 先限制候选量, 批量删除无需为每项单独打开父目录后才回退.
            Span<int> selected = stackalloc int[256];
            int count = 0;
            for (int i = 0; i < state.Length; ++i)
            {
                if (state[i] == 1) continue;
                if (count == selected.Length) throw new NotSupportedException("Too many tracked changes for tree scan.");
                selected[count++] = i;
            }
            var candidates = new IndexEntry[count];
            for (int i = 0; i < count; i++)
            {
                int id = selected[i];
                candidates[i] = index.Entries[id];
                if (state[id] == 0) PathProbe.RequireMissing(Path.Combine(root, candidates[i].Path));
            }
            if (queued != directories.Count)
            {
                for (int i = 1; i < directories.Count; ++i)
                {
                    if (visited[i]) continue;
                    try { _ = File.GetAttributes(Path.Combine(root, Name(~i).ToString())); }
                    catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { continue; }
                    throw new IOException("Directory enumeration omitted an existing tracked directory.");
                }
            }
            // A wide untracked set can be enumerated by Git separately.
            // Keep the tracked scan and never expose a partial path list.
            if (otherCount != others.Count)
                return new(candidates, [], queued, otherCount);
            var paths = others.ToArray();
            if (new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase).Count != paths.Length)
                throw new NotSupportedException("Ambiguous untracked paths in tree scan.");
            Array.Sort(paths, GitPath.Compare);
            return new(candidates, paths, queued, otherCount)
            {
                Root = root,
                Folders = folders
            };
        }

        private void Visit(int directory, Span<char> buffer, int rootLength)
        {
            var parent = Name(~directory);
            var path = buffer[rootLength..];
            int offset = parent.IsEmpty ? 0 : parent.Length + 1;
            if (offset + 2 > path.Length) throw new NotSupportedException("Directory path exceeds the Windows path limit.");
            parent.Replace(path, '/', '\\');
            if (offset > 0) path[offset - 1] = '\\';
            path[offset] = '*';
            path[offset + 1] = '\0';
            FindData data;
            nint handle;
            fixed (char* pattern = buffer)
                handle = FindFirstFileExW(pattern, 1, &data, 0, 0, 0);
            if (handle == -1)
            {
                int error = Marshal.GetLastPInvokeError();
                if (error == 2 && (File.GetAttributes(Path.Combine(root, parent.ToString())) & FileAttributes.Directory) != 0)
                    return;
                throw new IOException("Cannot enumerate worktree directory.", new Win32Exception(error));
            }
            try
            {
                parent.CopyTo(path);
                if (offset > 0) path[offset - 1] = '/';
                var lookup = names.GetAlternateLookup<ReadOnlySpan<char>>();
                do
                {
                    var name = MemoryMarshal.CreateReadOnlySpanFromNullTerminated(data.Name);
                    if (name is "." or ".." || (directory == 0 && name is ".git")) continue;
                    if (name.IsEmpty || name.Length >= path.Length - offset || name[^1] is ' ' or '.' ||
                        (directory == 0 && name.Equals(".git", StringComparison.OrdinalIgnoreCase)))
                        throw new NotSupportedException("Invalid worktree path.");
                    name.CopyTo(path[offset..]);
                    var relative = path[..(offset + name.Length)];
                    if (!lookup.TryGetValue(relative, out int id))
                    {
                        Interlocked.Increment(ref otherCount);
                        if (!budget.Include(relative)) continue;
                        string other = relative.ToString();
                        lock (others)
                        {
                            others.Add(other);
                            if (CanDescend(name, data.Attributes))
                                folders.Add(other);
                        }
                        continue;
                    }
                    if (!relative.SequenceEqual(Name(id)))
                        throw new NotSupportedException("Index and worktree path casing differ.");
                    bool folder = (data.Attributes & FileAttributes.Directory) != 0;
                    bool link = (data.Attributes & FileAttributes.ReparsePoint) != 0;
                    if (id < 0)
                    {
                        if (visited[~id] || !folder || link)
                            throw new NotSupportedException("Ambiguous tracked directory.");
                        visited[~id] = true;
                        queue[Interlocked.Increment(ref queued) - 1] = ~id;
                        continue;
                    }
                    if (state[id] != 0 || (folder && !link))
                        throw new NotSupportedException("Ambiguous tracked file.");
                    ref readonly var entry = ref index.Entries[id];
                    var actual = StatScan.Current(entry, ((long)data.SizeHigh << 32) | data.SizeLow,
                        ((long)data.CreatedHigh << 32) | data.CreatedLow, ((long)data.ModifiedHigh << 32) | data.ModifiedLow);
                    state[id] = link || entry.Mode == 0xa000 ||
                        WorktreeFiles.IsSmudged(index, entry) ||
                        actual.MTimeSeconds >= indexSeconds ||
                        !StatScan.Matches(index, actual, trustCTime)
                        ? (byte)2 : (byte)1;
                } while (FindNextFileW(handle, &data) != 0);
                int error = Marshal.GetLastPInvokeError();
                if (error != 18) throw new IOException("Incomplete worktree enumeration.", new Win32Exception(error));
            }
            finally { FindClose(handle); }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FindData
    {
        public FileAttributes Attributes;
        public uint CreatedLow, CreatedHigh;
        public uint AccessedLow, AccessedHigh;
        public uint ModifiedLow, ModifiedHigh;
        public uint SizeHigh, SizeLow;
        public uint Reserved0, Reserved1;
        public fixed char Name[260];
        public fixed char AlternateName[14];
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint FindFirstFileExW(char* path, int level, FindData* data, int search, nint filter, uint flags);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int FindNextFileW(nint handle, FindData* data);

    [LibraryImport("kernel32.dll")]
    private static partial int FindClose(nint handle);
}
