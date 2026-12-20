using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using static System.Buffers.Binary.BinaryPrimitives;

namespace FastGit;

// 数值对应 FILE_NOTIFY_INFORMATION.Action. 重命名的两端可能分属不同批次.
internal enum ChangeKind { Added = 1, Removed, Modified, RenamedFrom, RenamedTo }
internal readonly record struct PathChange(string Path, ChangeKind Kind);

// 由调用方串行使用. 同一目录句柄的两次读取之间, 内核继续缓冲变化.
internal sealed unsafe partial class DirectoryWatch : IDisposable
{
    private const int DefaultBufferSize = 64 * 1024;
    private const int LowMemoryBufferSize = 1024 * 1024;
    private const int WorktreeBufferSize = 16 * LowMemoryBufferSize;
    private const int BatchesPerTurn = 32;
    private const int ErrorNotifyEnumDir = 1022;
    private const int ErrorOperationAborted = 995;
    private const NotifyFilters Filter = NotifyFilters.FileName | NotifyFilters.DirectoryName |
        NotifyFilters.Attributes | NotifyFilters.Size | NotifyFilters.LastWrite |
        NotifyFilters.CreationTime | NotifyFilters.Security;

    private readonly SafeFileHandle _directory;
    public FileIdentity Identity { get; }
    private readonly bool _recursive;
    private readonly NotifyFilters _filter;
    private readonly ManualResetEvent _ready = new(false);
    private readonly List<PathChange> _queued = [];
    private readonly HashSet<string> _modified = new(StringComparer.Ordinal);
    private int _queuedBytes;
    private bool _lost;
    // 异步请求在 P/Invoke 返回后仍可写入这两块内存.
    private readonly byte[] _buffer;
    private readonly NativeOverlapped[] _operation = GC.AllocateArray<NativeOverlapped>(1, pinned: true);
    private bool _pending;
    private bool _disposed;

    // Borrowed by the serial consumer until this watch is disposed.
    public WaitHandle Signal => _ready;
    public ReadOnlySpan<PathChange> CollectedPaths =>
        CollectionsMarshal.AsSpan(_queued);
    internal int BufferBytes => _buffer.Length;
    internal int ReadBytes { get; private set; }
    internal int ByteLimit => 2 * Math.Max(LowMemoryBufferSize, BufferBytes);
    internal int QueueTarget { get; init; }
    internal int PeakBatchBytes { get; private set; }
    internal int PeakQueueBytes { get; private set; }
    internal GapReason? LastLoss { get; private set; }

    // Reserve bytes for the entire next completion. Finish its short
    // names even if they cross the entry target, then pause collection
    // with the kernel watch still armed.
    public bool CanCollect => !_disposed && !_lost &&
        _queuedBytes <= ByteLimit - _buffer.Length &&
        _queued.Count < QueueTarget;

    public DirectoryWatch(string path, bool recursive,
        NotifyFilters filter = Filter, bool worktree = false)
    {
        _filter = filter;
        const int listDirectory = 1;
        const int backupSemantics = 0x02000000;
        const int overlapped = 0x40000000;
        _recursive = recursive;
        _directory = CreateFileW(Path.GetFullPath(path), listDirectory, FileShare.ReadWrite | FileShare.Delete,
            0, FileMode.Open, backupSemantics | overlapped, 0);
        try
        {
            if (_directory.IsInvalid)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            Identity = FileIdentity.Read(_directory);
            int size = DefaultBufferSize;
            if (worktree && recursive && IsFixedVolume(_directory))
                size = WorktreeBufferSize;
            try
            {
                _buffer = GC.AllocateUninitializedArray<byte>(
                    size, pinned: true);
                Arm();
            }
            catch (Exception e) when (size == WorktreeBufferSize &&
                !_pending && e is OutOfMemoryException or Win32Exception)
            {
                // Only retry before any request owns the pinned memory.
                _buffer = [];
                _buffer = GC.AllocateUninitializedArray<byte>(
                    LowMemoryBufferSize, pinned: true);
                Arm();
            }
            QueueTarget = ByteLimit / 256;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    // Network watches cannot exceed 64 KiB. Ask the opened directory
    // for its volume GUID so a drive letter alone is never sufficient.
    private static bool IsFixedVolume(SafeFileHandle directory)
    {
        const int volumeNameGuid = 1, fileNameOpened = 8;
        Span<char> path = stackalloc char[4096];
        fixed (char* p = path)
        {
            int size = GetFinalPathNameByHandleW(directory, p, path.Length,
                volumeNameGuid | fileNameOpened);
            if (size <= 0 || size >= path.Length) return false;
            var root = Path.GetPathRoot(path[..size]);
            return root.StartsWith(@"\\?\Volume{",
                    StringComparison.OrdinalIgnoreCase) &&
                GetDriveTypeW(root.ToString()) == DriveType.Fixed;
        }
    }

    private bool Arm(bool small = false)
    {
        fixed (NativeOverlapped* op = _operation)
        fixed (byte* buffer = _buffer)
        {
            for (int attempt = 0; ; attempt++)
            {
                _ready.Reset();
                *op = new NativeOverlapped { EventHandle = _ready.SafeWaitHandle.DangerousGetHandle() };
                int recurse = _recursive ? 1 : 0;
                int bytes = small && attempt == 0
                    ? Math.Min(LowMemoryBufferSize, BufferBytes) : BufferBytes;
                if (ReadDirectoryChangesW(_directory, buffer, bytes,
                    recurse, _filter, 0, op, 0) != 0)
                {
                    ReadBytes = bytes;
                    _pending = true;
                    return attempt == 0;
                }

                int error = Marshal.GetLastPInvokeError();
                if (error != ErrorNotifyEnumDir || attempt != 0)
                    throw new Win32Exception(error);
            }
        }
    }

    // Keep completed batches for the next foreground journal check.
    // Overflow remains visible even if rearming succeeds immediately.
    public void Collect()
    {
        if (!CanCollect) return;
        LastLoss = null;
        if (ReadAvailable(_queued, collecting: true)) return;
        _queued.Clear();
        _lost = true;
    }

    // USN coverage is matched by parent. Another Modified for the
    // same exact worktree name conveys no new evidence. Keep structural
    // changes, original spelling and Git metadata sequences intact.
    public int CollectWorktree()
    {
        int start = _queued.Count;
        Collect();
        if (_lost) return 0;
        int kept = start;
        for (int i = start; i < _queued.Count; i++)
        {
            var item = _queued[i];
            if (item.Kind == ChangeKind.Modified &&
                !item.Path.StartsWith(".git/",
                    StringComparison.OrdinalIgnoreCase) &&
                !_modified.Add(item.Path))
            {
                // Only release the header and UTF-16 name, not padding.
                _queuedBytes -= 12 + item.Path.Length * 2;
                continue;
            }
            _queued[kept++] = item;
        }
        int duplicates = _queued.Count - kept;
        _queued.RemoveRange(kept, duplicates);
        return duplicates;
    }

    // 不等待未来的通知. 返回 false 时, 调用方须全量核验, 监听仍然有效.
    public bool Drain(List<PathChange> changes, bool largeRead = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int start = changes.Count;
        bool lost = _lost;
        if (!lost) LastLoss = null;
        _lost = false;
        _queuedBytes = 0;
        _modified.Clear();
        if (_queued.Count != 0)
        {
            changes.AddRange(_queued);
            _queued.Clear();
        }
        if (ReadAvailable(changes, collecting: false, largeRead && !lost) && !lost) return true;
        changes.RemoveRange(start, changes.Count - start);
        return false;
    }

    // The background collector yields after one turn. A foreground
    // drain must finish or invalidate. Only a full worktree read may
    // spend an extra 12 ms on many completions totaling at most 64 KiB.
    internal GapReason? BatchLoss(int size, int remaining, int completed,
        TimeSpan elapsed, bool largeRead = false)
    {
        if (size == 0) return GapReason.WatcherOverflow;
        if (size < 0 || size > ReadBytes) return GapReason.InvalidNotification;
        if (size > remaining) return GapReason.WatcherByteLimit;
        if (completed >= BatchesPerTurn)
        {
            bool shortBurst = largeRead && BufferBytes == WorktreeBufferSize &&
                ByteLimit - remaining + size <= DefaultBufferSize;
            if (elapsed >= TimeSpan.FromMilliseconds(shortBurst ? 24 : 12))
                return GapReason.WatcherBatchLimit;
        }
        return null;
    }

    private bool ReadAvailable(List<PathChange> changes, bool collecting, bool largeRead = false)
    {
        if (!_pending)
            throw new IOException("Directory watch is no longer active.");

        int remaining = ByteLimit;
        bool previousSmall = false;
        long started = Stopwatch.GetTimestamp();
        try
        {
            fixed (NativeOverlapped* op = _operation)
            {
                for (int batch = 0; _ready.WaitOne(0); batch++)
                {
                    _pending = false;
                    if (GetOverlappedResult(_directory, op, out int size, 0) == 0)
                    {
                        int error = Marshal.GetLastPInvokeError();
                        if (error is not (ErrorNotifyEnumDir or ErrorOperationAborted))
                            throw new Win32Exception(error);
                        size = 0;
                    }

                    PeakBatchBytes = Math.Max(PeakBatchBytes, size);
                    var loss = BatchLoss(size, remaining, batch,
                        Stopwatch.GetElapsedTime(started), largeRead);
                    if (loss == null)
                    {
                        // The first completion can be tiny with a whole
                        // buffer already waiting behind it. Always rearm
                        // at full capacity then. Only consecutive small
                        // foreground batches merit a cheaper transfer.
                        bool small = largeRead && size <= DefaultBufferSize;
                        loss = AppendBatch(size, changes, small && previousSmall);
                        previousSmall = small;
                    }
                    else
                        Arm();
                    if (loss != null)
                    {
                        LastLoss ??= loss;
                        return false;
                    }
                    remaining -= size;
                    if (collecting)
                    {
                        _queuedBytes += size;
                        PeakQueueBytes = Math.Max(PeakQueueBytes, _queuedBytes);
                        if (!CanCollect || batch + 1 == BatchesPerTurn) break;
                    }
                }
            }
            return true;
        }
        finally
        {
            GC.KeepAlive(this);
        }
    }

    // A large completion can take thousands of string allocations to
    // decode. Give the kernel the pinned buffer back before that work.
    // A small completion needs neither a copy nor a second buffer.
    private GapReason? AppendBatch(int size, List<PathChange> changes, bool small)
    {
        var data = _buffer.AsSpan(0, size);
        byte[]? copy = null;
        if (size > DefaultBufferSize)
        {
            try { copy = ArrayPool<byte>.Shared.Rent(size); }
            catch (OutOfMemoryException) { /* Decode in place. */ }
        }
        if (copy == null)
        {
            bool valid = AppendChanges(data, changes);
            if (!Arm(valid && small)) return GapReason.WatcherOverflow;
            return valid ? null : GapReason.InvalidNotification;
        }

        try
        {
            data.CopyTo(copy);
            if (!Arm()) return GapReason.WatcherOverflow;
            return AppendChanges(copy.AsSpan(0, size), changes)
                ? null : GapReason.InvalidNotification;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(copy);
        }
    }

    private static bool AppendChanges(Span<byte> data, List<PathChange> changes)
    {
        const int header = 12;
        while (data.Length >= header)
        {
            int next = ReadInt32LittleEndian(data);
            int action = ReadInt32LittleEndian(data[4..]);
            int length = ReadInt32LittleEndian(data[8..]);
            if (action is < 1 or > 5 || length <= 0 || (length & 1) != 0 || length > data.Length - header)
                return false;

            var path = MemoryMarshal.Cast<byte, char>(data.Slice(header, length));
            path.Replace('\\', '/');
            changes.Add(new PathChange(path.ToString(), (ChangeKind)action));
            if (next == 0)
                return true;
            if (next < header + length || next > data.Length)
                return false;
            data = data[next..];
        }
        return false;
    }

    ~DirectoryWatch()
    {
        if (_pending)
            Release();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Release();
        GC.SuppressFinalize(this);
    }

    private void Release()
    {
        if (_pending)
        {
            fixed (NativeOverlapped* op = _operation)
                CancelIoEx(_directory, op);

            // CancelIoEx 只发起取消. 慢设备完成前由一次性等待保活整个请求.
            if (!_ready.WaitOne(0))
            {
                ThreadPool.UnsafeRegisterWaitForSingleObject(_ready, static (state, _) =>
                    ((DirectoryWatch)state!).Close(), this, Timeout.Infinite, executeOnlyOnce: true);
                return;
            }
        }
        Close();
    }

    private void Close()
    {
        _directory.Dispose();
        _ready.Dispose();
    }

    [LibraryImport("kernel32.dll")]
    private static partial int GetFinalPathNameByHandleW(
        SafeFileHandle directory, char* path, int capacity, int flags);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial DriveType GetDriveTypeW(string root);

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string path, int access, FileShare share, nint security,
        FileMode mode, int flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int ReadDirectoryChangesW(SafeFileHandle directory, byte* buffer, int length,
        int recursive, NotifyFilters filters, nint bytesReturned, NativeOverlapped* op, nint callback);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int GetOverlappedResult(SafeFileHandle directory, NativeOverlapped* op,
        out int transferred, int wait);

    [LibraryImport("kernel32.dll")]
    private static partial int CancelIoEx(SafeFileHandle directory, NativeOverlapped* op);
}
