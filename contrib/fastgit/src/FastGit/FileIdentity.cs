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

    // An editor can preserve a rule file's length and both timestamps.
    // Check replacements by ID and in-place changes by FILE_BASIC_INFO.
    internal static (FileIdentity Id, long ChangeTime)? VersionAt(string path, bool directory = false)
    {
        const int readAttributes = 0x80, backupSemantics = 0x02000000;
        const FileShare share = FileShare.ReadWrite | FileShare.Delete;
        using var file = CreateFileW(path, readAttributes, share, 0, FileMode.Open,
            directory ? backupSemantics : 0, 0);
        return file.IsInvalid ? null : VersionOf(file);
    }

    internal static unsafe (FileIdentity Id, long ChangeTime)? VersionOf(SafeFileHandle file)
    {
        const int basicInfo = 0;
        Span<byte> data = stackalloc byte[40];
        fixed (byte* p = data)
            if (GetFileInformationByHandleEx(file, basicInfo, p, data.Length) == 0)
                return null;
        try { return (Read(file), BinaryPrimitives.ReadInt64LittleEndian(data[24..])); }
        catch (Win32Exception) { return null; }
    }

    // Match fastgit_bind_index() on the very handle used by GitIndex.Read.
    internal static unsafe IndexVersion IndexVersionOf(FileStream file, int hashLength)
    {
        Span<byte> data = stackalloc byte[40];
        var handle = file.SafeFileHandle;
        fixed (byte* p = data)
            if (GetFileInformationByHandleEx(handle, 0, p, data.Length) == 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
        if (Inspect(handle) != Links.Single)
            throw new NotSupportedException("Cannot verify index identity.");
        return new(Read(handle), BinaryPrimitives.ReadInt64LittleEndian(data[24..]),
            BinaryPrimitives.ReadInt64LittleEndian(data[16..]), file.Length, -1, hashLength);
    }

    internal enum Links { Unknown, Single, Multiple }

    public static Links Inspect(string path)
    {
        using var file = OpenLink(path);
        return file.IsInvalid ? Links.Unknown : Inspect(file);
    }

    internal static SafeFileHandle OpenLink(string path)
    {
        const int openReparsePoint = 0x00200000;
        const FileShare share = FileShare.ReadWrite | FileShare.Delete;
        return CreateFileW(path, 0, share, 0, FileMode.Open, openReparsePoint, 0);
    }

    // A write through a second name can also modify a tracked path.
    // Check the opened file, including a pending unlink, in both the
    // directory notification and the journal-only cases.
    internal static Links Inspect(SafeFileHandle file) => Inspect(file, out _);

    internal static unsafe bool IsUnlinkedFile(SafeFileHandle file)
    {
        const int standardInfo = 1;
        Span<byte> data = stackalloc byte[24];
        fixed (byte* p = data)
            return GetFileInformationByHandleEx(file, standardInfo, p, data.Length) != 0 &&
                BinaryPrimitives.ReadUInt32LittleEndian(data[16..]) == 0 &&
                data[20] != 0 && data[21] == 0;
    }

    // Keep the multiple-link veto even if the file is pending deletion
    // or its attributes cannot be verified. Only regular files get a count.
    internal static unsafe Links Inspect(SafeFileHandle file, out uint count)
    {
        count = 0;
        const int standardInfo = 1, attributeTagInfo = 9;
        Span<byte> data = stackalloc byte[24];
        fixed (byte* p = data)
        {
            if (GetFileInformationByHandleEx(file, standardInfo, p,
                data.Length) == 0 || data[21] != 0) return Links.Unknown;
            uint links = BinaryPrimitives.ReadUInt32LittleEndian(data[16..]);
            if (links != 0 && data[20] == 0 &&
                GetFileInformationByHandleEx(file, attributeTagInfo, p,
                8) != 0 && (BinaryPrimitives.ReadUInt32LittleEndian(data) &
                (uint)(FileAttributes.ReparsePoint | FileAttributes.Device |
                    FileAttributes.Directory)) == 0) count = links;
            if (links > 1) return Links.Multiple;
            return count == 1 ? Links.Single : Links.Unknown;
        }
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string path, int access,
        FileShare share, nint security, FileMode mode, int flags,
        nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static unsafe partial int GetFileInformationByHandleEx(
        SafeFileHandle file, int type, byte* buffer, int size);
}
