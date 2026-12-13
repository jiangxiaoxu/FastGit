using System.ComponentModel;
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
    private const int BufferSize = 64 * 1024;
    private const int ErrorNotifyEnumDir = 1022;
    private const int ErrorOperationAborted = 995;
    private const NotifyFilters Filter = NotifyFilters.FileName | NotifyFilters.DirectoryName |
        NotifyFilters.Attributes | NotifyFilters.Size | NotifyFilters.LastWrite |
        NotifyFilters.CreationTime | NotifyFilters.Security;

    private readonly SafeFileHandle _directory;
    public FileIdentity Identity { get; }
    private readonly bool _recursive;
    private readonly ManualResetEvent _ready = new(false);
    // 异步请求在 P/Invoke 返回后仍可写入这两块内存.
    private readonly byte[] _buffer = GC.AllocateUninitializedArray<byte>(BufferSize, pinned: true);
    private readonly NativeOverlapped[] _operation = GC.AllocateArray<NativeOverlapped>(1, pinned: true);
    private bool _pending;
    private bool _disposed;

    public DirectoryWatch(string path, bool recursive)
    {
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
            Arm();
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private bool Arm()
    {
        fixed (NativeOverlapped* op = _operation)
        fixed (byte* buffer = _buffer)
        {
            for (int attempt = 0; ; attempt++)
            {
                _ready.Reset();
                *op = new NativeOverlapped { EventHandle = _ready.SafeWaitHandle.DangerousGetHandle() };
                if (ReadDirectoryChangesW(_directory, buffer, BufferSize, _recursive ? 1 : 0, Filter, 0, op, 0) != 0)
                {
                    _pending = true;
                    return attempt == 0;
                }

                int error = Marshal.GetLastPInvokeError();
                if (error != ErrorNotifyEnumDir || attempt != 0)
                    throw new Win32Exception(error);
            }
        }
    }

    // 不等待未来的通知. 返回 false 时, 调用方须全量核验, 监听仍然有效.
    public bool Drain(List<PathChange> changes)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_pending)
            throw new IOException("Directory watch is no longer active.");

        int start = changes.Count;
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

                    // 成功但字节数为零同样表示溢出. 持续写入时限制本次消费量.
                    bool complete = batch < 32 && size is > 0 and <= BufferSize &&
                        AppendChanges(_buffer.AsSpan(0, size), changes);
                    if (!Arm() || !complete)
                    {
                        changes.RemoveRange(start, changes.Count - start);
                        return false;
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
