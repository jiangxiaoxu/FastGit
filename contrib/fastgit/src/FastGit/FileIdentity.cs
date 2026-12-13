using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FastGit;

// FILE_ID_INFO includes the volume and the full 128-bit file ID on ReFS.
internal readonly partial record struct FileIdentity(ulong Volume, UInt128 Id)
{
    public static unsafe FileIdentity Read(SafeFileHandle handle)
    {
        Span<byte> data = stackalloc byte[24];
        fixed (byte* pointer = data)
            if (GetFileInformationByHandleEx(handle, 18, pointer,
                data.Length) == 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
        return new(BitConverter.ToUInt64(data),
            BinaryPrimitives.ReadUInt128LittleEndian(data[8..]));
    }

    public static FileIdentity? At(string path)
    {
        const int backupSemantics = 0x02000000;
        const FileShare share = FileShare.ReadWrite | FileShare.Delete;
        using var file = CreateFileW(path, 0, share, 0, FileMode.Open,
            backupSemantics, 0);
        if (file.IsInvalid) return null;
        try { return Read(file); }
        catch (Win32Exception) { return null; }
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string path, int access,
        FileShare share, nint security, FileMode mode, int flags,
        nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static unsafe partial int GetFileInformationByHandleEx(
        SafeFileHandle file, int type, byte* buffer, int size);
}
