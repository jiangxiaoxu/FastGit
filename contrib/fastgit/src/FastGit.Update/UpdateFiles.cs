using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FastGit.Update;

internal static partial class UpdateTransaction
{
    internal static void CreateLink(string path, string existing)
    {
        if (CreateHardLinkW(path, existing, 0) == 0)
            throw FileError("link", existing, Marshal.GetLastPInvokeError());
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RenameInfo
    {
        internal uint Flags;
        internal nint RootDirectory;
        internal int FileNameLength;
        internal char FileName;
    }

    // Like mingw_rename(), use POSIX rename so a reader sharing delete
    // access can keep the old image open without blocking its replacement.
    private static unsafe void Rename(string source, string target)
    {
        const int delete = 0x10000, fileRenameInfoEx = 22;
        const uint replaceIfExists = 1, posixSemantics = 2;
        using var handle = CreateFileW(source, delete, FileShare.ReadWrite |
            FileShare.Delete, 0, FileMode.Open, 0, 0);
        if (handle.IsInvalid)
            throw FileError("open", source, Marshal.GetLastPInvokeError());

        string path = Path.GetFullPath(target);
        int size = sizeof(RenameInfo) + path.Length * sizeof(char);
        fixed (byte* p = new byte[size])
        {
            var info = (RenameInfo*)p;
            info->Flags = replaceIfExists | posixSemantics;
            info->FileNameLength = path.Length * sizeof(char);
            path.CopyTo(new Span<char>(&info->FileName, path.Length));
            if (SetFileInformationByHandle(handle, fileRenameInfoEx, p, size) != 0)
                return;
        }
        int error = Marshal.GetLastPInvokeError();
        if (error is not (1 or 50 or 87))
            throw FileError("replace", target, error);
        File.Move(source, target, true);
    }

    private static IOException FileError(string action, string path, int error) =>
        new($"Could not {action} '{path}': {new Win32Exception(error).Message} ({error}).",
            unchecked((int)0x80070000) | error);

    [LibraryImport("kernel32.dll", SetLastError = true,
        StringMarshalling = StringMarshalling.Utf16)]
    private static partial int CreateHardLinkW(string path, string existing,
        nint security);

    [LibraryImport("kernel32.dll", SetLastError = true,
        StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string path, int access,
        FileShare share, nint security, FileMode mode, int flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static unsafe partial int SetFileInformationByHandle(SafeFileHandle file,
        int type, byte* info, int size);
}
