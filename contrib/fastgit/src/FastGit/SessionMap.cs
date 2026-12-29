using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace FastGit;

// Creating a Global\ section outside session zero can require a privilege we
// cannot assume. The pipe carries a nonce and file ID, never a path. Only the
// service creates the backing file. Each mapping owns its file handle.
internal sealed partial class SessionMap : IDisposable
{
    private const FileShare Share = FileShare.ReadWrite | FileShare.Delete;
    private static readonly int ControlSize = Environment.SystemPageSize;
    private readonly FileStream file;
    private readonly int capacity;
    private int disposed;
    internal MemoryMappedViewAccessor View { get; }

    private SessionMap(FileStream file, MemoryMappedViewAccessor view, int capacity)
    {
        this.file = file;
        View = view;
        this.capacity = capacity;
    }

    internal static SessionMap? Create(string root, Guid nonce, int capacity, out FileIdentity identity,
        string? localAppData = null) => Map(root, nonce, capacity, null, out identity, localAppData);

    internal static SessionMap? Open(string root, Guid nonce, int capacity, FileIdentity identity,
        string? localAppData = null) => Map(root, nonce, capacity, identity, out _, localAppData);

    private static FileStream CreateFile(string path, SecurityIdentifier user)
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(true, false);
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
        var file = new FileInfo(path);
        file.Directory!.Create();
        return file.Create(FileMode.CreateNew, FileSystemRights.Read | FileSystemRights.Write | FileSystemRights.Delete,
            Share, 1, FileOptions.DeleteOnClose | (FileOptions)FileAttributes.Temporary, security);
    }

    private static bool Private(FileStream file, SecurityIdentifier user, SecurityIdentifier owner)
    {
        var security = file.GetAccessControl();
        var descriptor = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
        return descriptor.Owner == owner && security.AreAccessRulesProtected &&
            descriptor.DiscretionaryAcl is { Count: 1 } acl &&
            acl[0] is CommonAce { AceType: AceType.AccessAllowed, AceFlags: AceFlags.None } rule &&
            rule.SecurityIdentifier == user && rule.AccessMask == (int)FileSystemRights.FullControl;
    }

    private static SessionMap? Map(string root, Guid nonce, int capacity, FileIdentity? expected,
        out FileIdentity identity, string? localAppData)
    {
        identity = default;
        if (nonce == default || capacity <= 0) return null;
        FileStream? file = null;
        MemoryMappedViewAccessor? view = null;
        try
        {
            localAppData ??= Environment.GetEnvironmentVariable("LOCALAPPDATA") ??
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (localAppData is not [var drive, ':', ..] || !char.IsAsciiLetter(drive) ||
                !Path.IsPathFullyQualified(localAppData) ||
                new DriveInfo(localAppData[..3]).DriveType != DriveType.Fixed) return null;
            string path = Path.Combine(Path.GetFullPath(localAppData), "FastGit", "Session", $"{nonce:N}.tmp");
            if (RepositoryLayout.WorktreeInput(root, path) != null) return null;
            using var token = WindowsIdentity.GetCurrent(TokenAccessLevels.Query);
            if (token.User is not { } user || token.Owner is not { } owner) return null;
            file = expected == null ? CreateFile(path, user) :
                new FileStream(path, FileMode.Open, FileAccess.ReadWrite, Share, 1);
            var actual = FileIdentity.Read(file.SafeFileHandle);
            if (actual == default || expected is { } id && actual != id ||
                !Private(file, user, owner) ||
                (File.GetAttributes(file.SafeFileHandle) & FileAttributes.Temporary) == 0) return null;
            long size = (long)ControlSize + capacity;
            if (expected == null) file.SetLength(size);
            if (file.Length != size) return null;
            // A zero capacity maps the existing length. Never extend a peer's file.
            using var map = MemoryMappedFile.CreateFromFile(file, null, 0, MemoryMappedFileAccess.ReadWrite,
                HandleInheritability.None, leaveOpen: true);
            // A page-in error under a native pointer could kill Git. Expose only
            // the first page and only after it is resident in this process.
            view = map.CreateViewAccessor(0, ControlSize, MemoryMappedFileAccess.ReadWrite);
            var session = new SessionMap(file, view, capacity);
            if (VirtualLock(view.SafeMemoryMappedViewHandle, (nuint)ControlSize) == 0) return null;
            view = null;
            file = null;
            identity = actual;
            return session;
        }
        catch (Exception) { return null; }
        finally { Close(view, file); }
    }

    // Payload pages may be large. Use ordinary file I/O so a failed transfer
    // can be discarded without touching a faulting mapped address.
    internal bool Write(ReadOnlySpan<byte> records, ReadOnlySpan<byte> pages)
    {
        if (pages.Length > capacity - records.Length || Volatile.Read(ref disposed) != 0) return false;
        try
        {
            var handle = file.SafeFileHandle;
            RandomAccess.Write(handle, records, ControlSize);
            // A single large write can stall Git at the end of preload.
            // The caller publishes only after the last page batch succeeds.
            const int batch = 1024 * 1024;
            for (int offset = 0; offset < pages.Length; offset += batch)
                RandomAccess.Write(handle, pages.Slice(offset, Math.Min(batch, pages.Length - offset)),
                    (long)ControlSize + records.Length + offset);
            return true;
        }
        catch (Exception) { return false; }
    }

    internal bool Read(Span<byte> records, Span<byte> pages)
    {
        if (pages.Length > capacity - records.Length || Volatile.Read(ref disposed) != 0) return false;
        try
        {
            var handle = file.SafeFileHandle;
            return ReadAll(handle, records, ControlSize) && ReadAll(handle, pages, (long)ControlSize + records.Length);
        }
        catch (Exception) { return false; }
    }

    private static bool ReadAll(SafeFileHandle handle, Span<byte> buffer, long offset)
    {
        while (!buffer.IsEmpty)
        {
            int count = RandomAccess.Read(handle, buffer, offset);
            if (count == 0) return false;
            buffer = buffer[count..];
            offset += count;
        }
        return true;
    }

    private static void Close(MemoryMappedViewAccessor? view, FileStream? file)
    {
        try { view?.Dispose(); }
        catch (IOException) { } // A flush failure on the discarded control page is immaterial.
        finally { file?.Dispose(); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        VirtualUnlock(View.SafeMemoryMappedViewHandle, (nuint)ControlSize);
        Close(View, file);
    }

    [LibraryImport("kernel32.dll")]
    private static partial int VirtualLock(SafeMemoryMappedViewHandle address, nuint size);

    [LibraryImport("kernel32.dll")]
    private static partial int VirtualUnlock(SafeMemoryMappedViewHandle address, nuint size);
}
