using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using static System.Buffers.Binary.BinaryPrimitives;

namespace FastGit;

// Named records are local to this one synchronous read. Never use the
// unprivileged journal cache, or lend it this handle or the page buffer.
internal static unsafe partial class UsnDevice
{
    private const uint QueryJournal = 0x900f4, ReadJournal = 0x900bb;
    private const int AccessDenied = 5;
    private const int PageSize = 64 * 1024, MaxPages = 18;

    internal static bool TryGetVolumeGuid(SafeFileHandle root, out Guid volumeGuid)
    {
        volumeGuid = default;
        if (root.IsInvalid || root.IsClosed) return false;
        const int volumeNameGuid = 1;
        const string prefix = @"\\?\Volume{";
        Span<char> path = stackalloc char[50]; // Volume GUID root, including the NUL.
        fixed (char* p = path)
            if (GetFinalPathNameByHandleW(root, p, path.Length, volumeNameGuid) != path.Length - 1)
                return false;
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            !path[^3..^1].SequenceEqual(@"}\") ||
            !Guid.TryParseExact(path.Slice(prefix.Length, 36), "D", out var guid) || guid == Guid.Empty)
            return false;
        volumeGuid = guid;
        return true;
    }

    internal static bool Verify(ReFSIndexHistoryRequest request, long deadline, out bool accessDenied)
    {
        accessDenied = false;
        bool Expired() => Stopwatch.GetTimestamp() >= deadline;
        if (!request.Valid || Expired()) return false;

        string device = $@"\\?\Volume{{{request.VolumeGuid:D}}}";
        string root = device + "\\";
        const int capacity = 32;
        char* fs = stackalloc char[capacity];
        if (GetDriveTypeW(root) != DriveType.Fixed || Expired() ||
            GetVolumeInformationW(root, 0, 0, 0, 0, 0, fs, capacity) == 0 || Expired() ||
            !MatchesRoot(request, new ReadOnlySpan<char>(fs, 5), FileIdentity.At(root)) || Expired())
            return false;

        const uint genericRead = 0x80000000;
        using var volume = CreateFileW(device, genericRead, FileShare.ReadWrite | FileShare.Delete,
            0, FileMode.Open, 0, 0);
        if (volume.IsInvalid)
        {
            accessDenied = Marshal.GetLastPInvokeError() == AccessDenied && !Expired();
            return false;
        }

        int Control(uint code, ReadOnlySpan<byte> input, byte[] output, out int size)
        {
            fixed (byte* source = input, target = output)
                if (DeviceIoControl(volume, code, source, input.Length, target, output.Length,
                    out size, 0) != 0) return 0;
            int error = Marshal.GetLastPInvokeError();
            return error != 0 ? error : -1;
        }
        return VerifyJournal(request, Control, Expired, out accessDenied);
    }

    // The DWORD from GetVolumeInformationW cannot establish a ReFS volume identity.
    internal static bool MatchesRoot(ReFSIndexHistoryRequest request, ReadOnlySpan<char> format,
        FileIdentity? root) => format.Equals("ReFS\0", StringComparison.OrdinalIgnoreCase) &&
        root?.Volume == request.VolumeSerial;

    internal delegate int JournalControl(uint code, ReadOnlySpan<byte> input, byte[] output, out int size);

    internal static bool VerifyJournal(ReFSIndexHistoryRequest request, JournalControl control,
        Func<bool> expired, out bool accessDenied)
    {
        accessDenied = false;
        byte[] mark = new byte[128];
        bool Current()
        {
            if (expired() || control(QueryJournal, default, mark, out int size) != 0 ||
                size < 60 || size > mark.Length || expired()) return false;
            long first = ReadInt64LittleEndian(mark.AsSpan(8));
            long lowest = ReadInt64LittleEndian(mark.AsSpan(24));
            return ReadUInt64LittleEndian(mark) == request.Journal &&
                first >= 0 && lowest >= 0 && Math.Max(first, lowest) <= request.First &&
                ReadInt64LittleEndian(mark.AsSpan(16)) == request.End &&
                ReadUInt16LittleEndian(mark.AsSpan(56)) <= 3 && ReadUInt16LittleEndian(mark.AsSpan(58)) >= 3;
        }

        if (!request.Valid || !Current()) return false;
        int pages = 0;
        bool denied = false;
        byte[] page = GC.AllocateArray<byte>(PageSize, pinned: true);
        ReadOnlyMemory<byte> Read(long start)
        {
            if (expired() || ++pages > MaxPages || start < request.First || start >= request.End)
                return default;
            // READ_USN_JOURNAL_DATA_V1, all reasons, no waits or close filtering.
            Span<byte> input = stackalloc byte[48];
            input.Clear();
            WriteInt64LittleEndian(input, start);
            WriteUInt32LittleEndian(input[8..], uint.MaxValue);
            WriteUInt64LittleEndian(input[32..], request.Journal);
            WriteUInt16LittleEndian(input[40..], 3);
            WriteUInt16LittleEndian(input[42..], 3);
            int error = control(ReadJournal, input, page, out int size);
            if (error != 0)
            {
                denied = error == AccessDenied;
                return default;
            }
            return size > 8 && size <= page.Length && !expired() ? page.AsMemory(0, size) : default;
        }

        bool proven;
        try
        {
            proven = IndexHistoryProof.Verify(request, Read, expired) && Current();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(page);
        }
        if (expired()) return false;
        accessDenied = denied;
        return proven;
    }

    [LibraryImport("kernel32.dll")]
    private static partial int GetFinalPathNameByHandleW(SafeFileHandle handle, char* path, int capacity, int flags);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial DriveType GetDriveTypeW(string root);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int GetVolumeInformationW(string root, nint label, int capacity, nint serial,
        nint maxComponent, nint flags, char* fileSystem, int length);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateFileW(string path, uint access, FileShare share, nint security,
        FileMode mode, int flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial int DeviceIoControl(SafeFileHandle handle, uint code, byte* input, int inputLength,
        byte* output, int outputLength, out int size, nint overlapped);
}
