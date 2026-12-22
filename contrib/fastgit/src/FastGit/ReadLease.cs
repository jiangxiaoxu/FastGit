using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FastGit;

// A plain read oplock leaves an open handle that can prevent a replace
// by rename. Read-handle also notifies us when a name operation needs
// that handle closed. Its completion must never wait for the IPC loop.
internal sealed unsafe partial class ReadLease : IDisposable
{
    // All three buffers belong to the kernel until the event signals.
    private struct Request
    {
        public NativeOverlapped Operation;
        public ushort Version;
        public ushort Length;
        public uint Level;
        public uint Flags;
        public ushort OutputVersion, OutputLength;
        public uint OldLevel, NewLevel, OutputFlags, Access, Share;
    }

    private readonly Request[] _request = GC.AllocateArray<Request>(1, pinned: true);
    private readonly ManualResetEvent _ready = new(false);
    private readonly SafeFileHandle _file;
    private readonly Action? _onMove;
    private readonly Lock _gate = new();
    private RegisteredWaitHandle? _wait;

    private ReadLease(string path, Action? onMove)
    {
        const int readAttributes = 0x80, overlapped = 0x40000000, directory = 0x02000000;
        _onMove = onMove;
        _file = CreateFileW(path, readAttributes, FileShare.ReadWrite | FileShare.Delete,
            0, FileMode.Open, overlapped | (onMove == null ? 0 : directory), 0);
    }

    internal static ReadLease? TryOpen(string fullPath, FileIdentity id, long length) =>
        TryOpen(fullPath, id, length, null);

    internal static ReadLease? TryWatchRoot(string root, FileIdentity id, Action onMove) =>
        TryOpen(root, id, null, onMove);

    private static ReadLease? TryOpen(string fullPath, FileIdentity id, long? length, Action? onMove)
    {
        ReadLease? lease = null;
        try
        {
            lease = new(fullPath, onMove);
            if (!lease._file.IsInvalid && FileIdentity.Read(lease._file) == id &&
                (length == null || RandomAccess.GetLength(lease._file) == length) &&
                lease.Arm() && lease.Valid)
                return lease;
        }
        catch (Exception)
        {
            // A lease is optional. It never replaces normal identity checks.
        }
        lease?.Dispose();
        return null;
    }

    private bool Arm()
    {
        const int requestOplock = 0x90240, ioPending = 997;
        lock (_gate)
        fixed (Request* request = _request)
        {
            request->Operation.EventHandle = _ready.SafeWaitHandle.DangerousGetHandle();
            request->Version = 1;
            request->Length = 12;
            request->Level = 3; // OPLOCK_LEVEL_CACHE_READ | OPLOCK_LEVEL_CACHE_HANDLE
            request->Flags = 1; // REQUEST_OPLOCK_INPUT_FLAG_REQUEST
            var wait = ThreadPool.UnsafeRegisterWaitForSingleObject(_ready, static (state, _) =>
                ((ReadLease)state!).Complete(), this, Timeout.Infinite, executeOnlyOnce: true);
            try
            {
                if (DeviceIoControl(_file, requestOplock, &request->Version, request->Length,
                    &request->OutputVersion, 24, 0, &request->Operation) != 0 ||
                    Marshal.GetLastPInvokeError() != ioPending) return false;
                _wait = wait;
                return true;
            }
            finally
            {
                if (_wait == null) wait.Unregister(null);
            }
        }
    }

    internal bool Valid
    {
        get
        {
            const int ioIncomplete = 996;
            lock (_gate)
            fixed (Request* request = _request)
                return _wait != null && !_file.IsClosed && !_ready.WaitOne(0) &&
                    GetOverlappedResult(_file, &request->Operation, out _, 0) == 0 &&
                    Marshal.GetLastPInvokeError() == ioIncomplete;
        }
    }

    private void Complete()
    {
        RegisteredWaitHandle? wait;
        lock (_gate)
        {
            wait = _wait;
            _wait = null;
            try
            {
                // Directory RH -> R precedes a rename or deletion. Stop
                // scanning children before acknowledging it. An ordinary
                // edit breaks to None and must not cancel the worker.
                if (_onMove != null && !_file.IsClosed)
                {
                    fixed (Request* request = _request)
                        if (GetOverlappedResult(_file, &request->Operation, out int size, 0) != 0 &&
                            size >= 16 && request->NewLevel == 1 && (request->OutputFlags & 1) != 0)
                            _onMove();
                }
            }
            finally
            {
                _file.Dispose(); // Acknowledge the break independently of IPC.
                _ready.Dispose();
            }
        }
        // The Windows thread pool keeps a reference to the event even
        // after a one-shot callback. Release it without waiting for GC.
        wait?.Unregister(null);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_file.IsClosed) return;
            // Close our only handle to relinquish the oplock and cancel
            // the request together. CancelIoEx first would briefly leave
            // an ordinary handle blocking an overwrite. The one-shot wait
            // retains the pinned request until the kernel signals completion.
            if (_wait == null) _ready.Dispose();
            _file.Dispose();
        }
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string path, int access, FileShare share,
        nint security, FileMode mode, int flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int DeviceIoControl(SafeFileHandle file, int code, void* input,
        int inputSize, void* output, int outputSize, nint returned, NativeOverlapped* operation);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int GetOverlappedResult(SafeFileHandle file, NativeOverlapped* operation,
        out int transferred, int wait);

}
