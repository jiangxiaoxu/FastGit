using System.Buffers;
using System.Runtime.InteropServices;
using static System.Buffers.Binary.BinaryPrimitives;

namespace FastGit;

internal static unsafe partial class StatScan
{
    private const int BlockSize = 512;
    // Keep at least 1% of the index eligible, including a partial hundred.
    // This bounds the paths to recheck, not the size of the index scan.
    internal static int CandidateLimit(int entries) => Math.Max(512, (int)((entries + 99L) / 100));
    private const int PathCapacity = 32768;
    private const long UnixEpochSeconds = 11_644_473_600L;

    // Limit concurrent metadata requests on ReFS across both kinds of
    // baseline and the traversal of untracked directories.
    internal static int WorkerLimit(string? format, int processors) =>
        Math.Min(format == "ReFS" ? 4 : 16, processors);

    internal static bool SkipOptionalPass(string? format, int entries) =>
        format == "ReFS" && entries > 4096;

    internal static ParallelOptions Options(string root, CancellationToken stop = default) => new()
    {
        MaxDegreeOfParallelism = WorkerLimit(JournalFence.GetVolumeFormat(root), Environment.ProcessorCount),
        CancellationToken = stop
    };

    // 仅筛选需重新核实的条目. 读取失败和缺失都交给调用方区分, 不在此判定删除或读取内容.
    public static IndexEntry[] Candidates(string root, GitIndex index, bool trustCTime,
        UInt128[]? fileIds = null, CancellationToken stop = default)
    {
        if (!OperatingSystem.IsWindows())
            throw new NotSupportedException("Windows file attributes are required.");
        stop.ThrowIfCancellationRequested();
        if (index.Entries.Length == 0) return [];

        string prefix = Path.GetFullPath(root).Replace('/', '\\').TrimEnd('\\') + "\\";
        if (!prefix.StartsWith(@"\\?\", StringComparison.Ordinal))
            prefix = prefix.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + prefix[2..] : @"\\?\" + prefix;
        if (prefix.Length >= PathCapacity)
            throw new NotSupportedException("Worktree path exceeds the Windows path limit.");

        int[] positions = new int[CandidateLimit(index.Entries.Length)];
        int count = 0;
        int blocks = (index.Entries.Length + BlockSize - 1) / BlockSize;
        Parallel.For(0, blocks, Options(root, stop), (block, loop) =>
        {
            // 同一块内复用 UTF-16 缓冲区, 避免给每个文件创建绝对路径和 FileInfo.
            char[] buffer = ArrayPool<char>.Shared.Rent(PathCapacity);
            try
            {
                prefix.AsSpan().CopyTo(buffer);
                Span<char> relative = buffer.AsSpan(prefix.Length, PathCapacity - prefix.Length);
                int start = block * BlockSize;
                int end = Math.Min(start + BlockSize, index.Entries.Length);
                fixed (char* fullPath = buffer)
                {
                    for (int i = start; i < end; i++)
                    {
                        if ((i & 31) == 0)
                        {
                            stop.ThrowIfCancellationRequested();
                            if (loop.IsStopped) return;
                        }
                        if (Unchanged(index, i, trustCTime, fullPath, relative, fileIds)) continue;
                        int slot = Interlocked.Increment(ref count) - 1;
                        if (slot >= positions.Length)
                        {
                            loop.Stop();
                            return;
                        }
                        positions[slot] = i;
                    }
                }
            }
            finally
            {
                ArrayPool<char>.Shared.Return(buffer);
            }
        });

        if (count > positions.Length)
            throw new NotSupportedException("Too many stat candidates for an incremental refresh.");
        Array.Sort(positions, 0, count);
        var result = new IndexEntry[count];
        for (int i = 0; i < count; i++) result[i] = index.Entries[positions[i]];
        return result;
    }

    private static bool Unchanged(GitIndex index, int position,
        bool trustCTime, char* fullPath, Span<char> relative, UInt128[]? fileIds)
    {
        ref readonly var entry = ref index.Entries[position];
        if (entry.Mode is not (0x81a4 or 0x81ed) || entry.Stage != 0 || entry.IntentToAdd ||
            entry.AssumeValid || entry.SkipWorktree ||
            entry.Path.Length >= relative.Length)
            return false;

        // 长路径前缀下 Win32 不会自动把斜杠转换为反斜杠.
        entry.Path.AsSpan().Replace(relative, '/', '\\');
        relative[entry.Path.Length] = '\0';
        if (fileIds == null)
            return MatchesFile(index, entry, trustCTime, fullPath, long.MaxValue);

        // Get both the stat and the full ReFS identity in one path lookup.
        // A missing name still goes through the usual deletion checks.
        FileStat stat;
        if (!ReadStat(fullPath, &stat) ||
            (stat.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            return false;
        fileIds[position] = stat.Id;
        return stat.Id != 0 && stat.Created >= 0 && stat.Modified >= 0 &&
            stat.Length >= 0 && !WorktreeFiles.IsSmudged(index, entry) &&
            Matches(index, Current(entry, stat.Length, stat.Created, stat.Modified), trustCTime);
    }

    // Older Windows builds and some volumes lack this information
    // class. Verify the root against the watch's open handle first.
    internal static bool SupportsFileIds(string root, FileIdentity directory)
    {
        try
        {
            FileStat stat;
            fixed (char* path = root)
                return ReadStat(path, &stat) && stat.Volume == directory.Volume &&
                    stat.Id != 0 && stat.Id == directory.Id;
        }
        catch (EntryPointNotFoundException) { return false; }
    }

    private static bool ReadStat(char* path, FileStat* stat) =>
        GetFileInformationByName(path, 3 /* FileStatBasicByNameInfo */, stat, sizeof(FileStat)) != 0;

    internal static bool MatchesFile(GitIndex index, in IndexEntry entry,
        bool trustCTime, char* fullPath, long indexSeconds)
    {
        if (WorktreeFiles.IsSmudged(index, entry)) return false;
        FileData data;
        if (GetFileAttributesExW(fullPath, 0, &data) == 0 ||
            (data.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            return false;

        long created = ((long)data.CreatedHigh << 32) | data.CreatedLow;
        long modified = ((long)data.ModifiedHigh << 32) | data.ModifiedLow;
        long length = ((long)data.SizeHigh << 32) | data.SizeLow;
        if (created < 0 || modified < 0 || length < 0) return false;
        var actual = Current(entry, length, created, modified);
        return actual.MTimeSeconds < indexSeconds &&
            Matches(index, actual, trustCTime);
    }

    // FILETIME 从 1601-01-01 UTC 起按 100ns 计数. 先按秒取整再减去纪元偏移, 保留 1970 年前的正确余数.
    internal static StatUpdate Current(in IndexEntry entry, long length, long createdFileTime, long modifiedFileTime)
    {
        static uint Seconds(long time) => unchecked((uint)(time / TimeSpan.TicksPerSecond - UnixEpochSeconds));
        static uint Nanos(long time) => (uint)(time % TimeSpan.TicksPerSecond * 100);
        uint size = (uint)length;
        if (size == 0 && length != 0) size = 0x80000000;
        return new(entry, Seconds(createdFileTime), Nanos(createdFileTime),
            Seconds(modifiedFileTime), Nanos(modifiedFileTime), size);
    }

    internal static bool Matches(GitIndex index, in StatUpdate actual, bool trustCTime)
    {
        var entry = actual.Entry;
        var stat = index.Data.Slice(entry.Offset, 40);
        return actual.Size == entry.Size && actual.MTimeSeconds == entry.MTimeSeconds &&
            actual.MTimeNanoseconds == entry.MTimeNanoseconds && !stat[16..24].ContainsAnyExcept((byte)0) &&
            !stat[28..36].ContainsAnyExcept((byte)0) && (!trustCTime ||
            (ReadUInt32BigEndian(stat) == actual.CTimeSeconds && ReadUInt32BigEndian(stat[4..]) == actual.CTimeNanoseconds));
    }

    // WIN32_FILE_ATTRIBUTE_DATA 的每个 FILETIME 都是按低位在前排列的两个 DWORD.
    [StructLayout(LayoutKind.Sequential)]
    private struct FileData
    {
        public FileAttributes Attributes;
        public uint CreatedLow, CreatedHigh;
        public uint AccessedLow, AccessedHigh;
        public uint ModifiedLow, ModifiedHigh;
        public uint SizeHigh, SizeLow;
    }

    [LibraryImport("kernel32.dll")]
    private static partial int GetFileAttributesExW(char* path, int infoLevel, FileData* data);

    // FILE_STAT_BASIC_INFORMATION. The legacy 64-bit ID at offset 0
    // cannot be compared to a ReFS journal record.
    [StructLayout(LayoutKind.Explicit, Size = 104)]
    private struct FileStat
    {
        [FieldOffset(8)] public long Created;
        [FieldOffset(24)] public long Modified;
        [FieldOffset(48)] public long Length;
        [FieldOffset(56)] public FileAttributes Attributes;
        [FieldOffset(80)] public ulong Volume;
        [FieldOffset(88)] public UInt128 Id;
    }

    [LibraryImport("kernel32.dll")]
    private static partial int GetFileInformationByName(char* path, int infoClass, FileStat* data, int size);
}
