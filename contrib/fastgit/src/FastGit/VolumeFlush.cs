using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FastGit;

internal static unsafe partial class VolumeFlush
{
    private const int Synchronize = 0x100000;
    private const int EventModifyState = 2;
    private const int GenericWrite = 0x40000000;

    internal static int Run(string[] args)
    {
        if (args is not ["--flush-volume", var id, var parent, var nonce] ||
            !Guid.TryParseExact(id, "D", out var guid) ||
            !id.Equals(guid.ToString("D"), StringComparison.OrdinalIgnoreCase) ||
            !uint.TryParse(parent, NumberStyles.None, CultureInfo.InvariantCulture, out var pid) || pid == 0 ||
            nonce.Length != 32 || nonce.AsSpan().ContainsAnyExcept("0123456789abcdef"))
            return 1;

        try
        {
            string prefix = $@"Local\FastGit.Flush.{nonce}.";
            using var process = OpenProcess(Synchronize, 0, pid);
            using var stop = OpenEventW(Synchronize, 0, prefix + "stop");
            using var request = OpenEventW(Synchronize, 0, prefix + "request");
            using var ack = OpenEventW(EventModifyState, 0, prefix + "ack");
            if (process.IsInvalid || stop.IsInvalid || request.IsInvalid || ack.IsInvalid)
                return 1;

            string path = $@"\\?\Volume{{{guid:D}}}";
            string root = path + "\\";
            const int capacity = 32;
            char* fs = stackalloc char[capacity];
            if (GetDriveTypeW(root) != DriveType.Fixed ||
                GetVolumeInformationW(root, 0, 0, 0, 0, 0, fs, capacity) == 0 ||
                !new ReadOnlySpan<char>(fs, 5).Equals("ReFS\0", StringComparison.OrdinalIgnoreCase))
                return 1;

            using var volume = CreateFileW(path, GenericWrite, FileShare.ReadWrite | FileShare.Delete,
                0, FileMode.Open, 0, 0);
            if (volume.IsInvalid) return 1;

            // The using scopes keep these handles alive. Stop takes priority over a pending request.
            ReadOnlySpan<nint> handles = [process.DangerousGetHandle(), stop.DangerousGetHandle(),
                request.DangerousGetHandle()];
            while (SetEvent(ack) != 0)
            {
                switch (WaitForMultipleObjects(handles.Length, handles, 0, 120_000))
                {
                    case 0 or 1 or 258: // Parent exited, stop, or WAIT_TIMEOUT.
                        return 0;
                    case 2 when FlushFileBuffers(volume) != 0:
                        break;
                    default:
                        return 1;
                }
            }
        }
        catch (Exception)
        {
            // This elevated helper must never fall through to normal command dispatch.
        }
        return 1;
    }

    [LibraryImport("kernel32.dll")]
    private static partial SafeWaitHandle OpenProcess(int access, int inherit, uint pid);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeWaitHandle OpenEventW(int access, int inherit, string name);

    [LibraryImport("kernel32.dll")]
    private static partial int SetEvent(SafeWaitHandle handle);

    [LibraryImport("kernel32.dll")]
    private static partial int WaitForMultipleObjects(int count, ReadOnlySpan<nint> handles, int all, int timeout);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial DriveType GetDriveTypeW(string root);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int GetVolumeInformationW(string root, nint label, int capacity, nint serial,
        nint maxComponent, nint flags, char* fileSystem, int length);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string path, int access, FileShare share, nint security,
        FileMode mode, int flags, nint template);

    [LibraryImport("kernel32.dll")]
    private static partial int FlushFileBuffers(SafeFileHandle volume);
}
