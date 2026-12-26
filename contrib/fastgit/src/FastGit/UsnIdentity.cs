using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace FastGit;

internal static unsafe partial class UsnIdentity
{
    private const int QueryAndSynchronize = 0x1000 | 0x100000;
    private const int QueryToken = 8;

    private enum Peer { Caller, Parent, Helper }
    internal enum Elevation { Default = 1, Full, Limited }

    internal readonly record struct Token(SecurityIdentifier? User, int Session, Elevation Level, long Logon)
    {
        internal bool Valid => User != null && Session > 0 && Logon != 0;
        internal bool Limited => Valid && Level == Elevation.Limited;
        internal bool Caller(Token peer) => Limited && this == peer;

        // The two halves of a UAC split token can have different logon
        // LUIDs. Match the peer against our linked logon, never just a SID.
        internal bool Partner(Token peer, long linkedLogon) =>
            Valid && peer.Valid && User == peer.User && Session == peer.Session && linkedLogon == peer.Logon &&
            (Level, peer.Level) is (Elevation.Full, Elevation.Limited) or (Elevation.Limited, Elevation.Full);
    }

    [StructLayout(LayoutKind.Explicit, Size = 56)]
    private struct TokenStatistics
    {
        [FieldOffset(8)] internal long AuthenticationId;
    }

    private static T Info<T>(SafeAccessTokenHandle token, int kind) where T : unmanaged
    {
        T value;
        return GetTokenInformation(token, kind, &value, sizeof(T), out int length) != 0 &&
            length == sizeof(T) ? value : default;
    }

    private static Token Read(SafeAccessTokenHandle token)
    {
        const int user = 1, statistics = 10, session = 12, elevation = 18;
        // TOKEN_USER includes a pointer into the same buffer. Copy the SID
        // before the buffer leaves scope. SECURITY_MAX_SID_SIZE is 68.
        int size = 2 * sizeof(nint) + 68;
        byte* data = stackalloc byte[size];
        if (GetTokenInformation(token, user, data, size, out _) == 0) return default;
        return new(new SecurityIdentifier(*(nint*)data), Info<int>(token, session),
            Info<Elevation>(token, elevation), Info<TokenStatistics>(token, statistics).AuthenticationId);
    }

    // This is the only foreground check. Use the Windows pipe client PID
    // while serving this Begin and never reopen it in the approval thread.
    internal static bool IsCaller(int pid)
    {
        if (pid <= 0) return false;
        try
        {
            using var process = OpenProcess(QueryAndSynchronize, 0, pid);
            return !process.IsInvalid && Match(process, pid, Peer.Caller) && Alive(process);
        }
        catch (Exception) { return false; }
    }

    private static bool Match(SafeProcessHandle process, int pid, Peer role)
    {
        if (OpenProcessToken(-1, QueryToken, out var local) == 0) return false;
        using var current = local;
        var self = Read(current);
        if (!self.Valid || self.Level != (role == Peer.Parent ? Elevation.Full : Elevation.Limited)) return false;
        if (role == Peer.Helper && (ProcessIdToSessionId(pid, out int session) == 0 || session != self.Session))
            return false;

        // A medium process can be denied TOKEN_QUERY on the elevated one.
        // Only the actual runas handle, verified image and matching pipe PID
        // qualify. The protected helper always checks the pair before hello.
        if (OpenProcessToken(process, QueryToken, out var remote) == 0)
            return role == Peer.Helper && Marshal.GetLastPInvokeError() == 5;
        using var peer = remote;
        if (role == Peer.Caller) return self.Caller(Read(peer));
        const int linkedToken = 19, statistics = 10;
        using var linked = new SafeAccessTokenHandle(Info<nint>(current, linkedToken));
        return !linked.IsInvalid &&
            self.Partner(Read(peer), Info<TokenStatistics>(linked, statistics).AuthenticationId);
    }

    internal static bool Interactive()
    {
        try
        {
            if (OpenProcessToken(-1, QueryToken, out var local) == 0) return false;
            using var current = local;
            var self = Read(current);
            if (!self.Limited) return false;

            const int sessionInfoEx = 25, userObjectFlags = 1, visible = 1, readObjects = 1;
            if (WTSQuerySessionInformationW(0, self.Session, sessionInfoEx, out var info, out int size) == 0)
                return false;
            try
            {
                if (info == 0 || !Unlocked(self.Session, new ReadOnlySpan<int>((void*)info, size / 4)))
                    return false;
            }
            finally { WTSFreeMemory(info); }

            int* flags = stackalloc int[3]; // USEROBJECTFLAGS
            if (GetUserObjectInformationW(GetProcessWindowStation(), userObjectFlags, flags,
                3 * sizeof(int), out _) == 0 || (flags[2] & visible) == 0) return false;
            nint desktop = OpenInputDesktop(0, 0, readObjects);
            return desktop != 0 && CloseDesktop(desktop) != 0;
        }
        catch (Exception) { return false; }
    }

    // WTSINFOEXW.Level, padding, then the 8-byte aligned level-one
    // union starts with SessionId, SessionState (WTSActive), SessionFlags.
    internal static bool Unlocked(int session, ReadOnlySpan<int> data) =>
        session > 0 && data is [1, _, var id, 0, 1, ..] && id == session;

    internal static bool Alive(SafeProcessHandle process)
    {
        try { return !process.IsInvalid && WaitForSingleObject(process, 0) == 258; }
        catch (ObjectDisposedException) { return false; }
    }

    internal static bool ExitedNormally(SafeProcessHandle process)
    {
        try
        {
            return !process.IsInvalid && WaitForSingleObject(process, 0) == 0 &&
                GetExitCodeProcess(process, out int code) != 0 && code == 0;
        }
        catch (ObjectDisposedException) { return false; }
    }

    internal static long Created(SafeProcessHandle process)
    {
        try
        {
            return !process.IsInvalid &&
                GetProcessTimes(process, out long start, out _, out _, out _) != 0 ? start : 0;
        }
        catch (ObjectDisposedException) { return 0; }
    }

    private static string? Image(SafeProcessHandle process)
    {
        var buffer = new char[32768];
        int length = buffer.Length;
        return QueryFullProcessImageNameW(process, 0, buffer, ref length) != 0 ?
            new string(buffer, 0, length) : null;
    }

    // The elevated side checks only kernel metadata for the untrusted
    // daemon. It must never follow its path into a writable runtime tree.
    internal static SafeProcessHandle? OpenParent(int pid, long created, string digest)
    {
        if (pid <= 0 || created <= 0) return null;
        SafeProcessHandle? parent = null;
        try
        {
            parent = OpenProcess(QueryAndSynchronize, 0, pid);
            if (Created(parent) == created && UsnRegistration.IsRuntimePath(Image(parent), digest) &&
                Match(parent, pid, Peer.Parent) && Alive(parent)) return parent;
        }
        catch (Exception) { }
        parent?.Dispose();
        return null;
    }

    internal static bool IsHelper(SafeProcessHandle child, int pipePid, string expectedPath)
    {
        try
        {
            return pipePid > 0 && Alive(child) && GetProcessId(child) == pipePid &&
                Image(child)?.Equals(expectedPath, StringComparison.OrdinalIgnoreCase) == true &&
                Match(child, pipePid, Peer.Helper) && Alive(child);
        }
        catch (Exception) { return false; }
    }

    [LibraryImport("kernel32.dll")]
    private static partial SafeProcessHandle OpenProcess(int access, int inherit, int pid);

    [LibraryImport("kernel32.dll")]
    private static partial int WaitForSingleObject(SafeProcessHandle process, int milliseconds);

    [LibraryImport("kernel32.dll")]
    private static partial int GetExitCodeProcess(SafeProcessHandle process, out int code);

    [LibraryImport("kernel32.dll")]
    private static partial int GetProcessId(SafeProcessHandle process);

    [LibraryImport("kernel32.dll")]
    private static partial int ProcessIdToSessionId(int pid, out int session);

    [LibraryImport("kernel32.dll")]
    private static partial int GetProcessTimes(SafeProcessHandle process, out long created,
        out long exited, out long kernel, out long user);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int QueryFullProcessImageNameW(SafeProcessHandle process,
        int flags, Span<char> image, ref int length);

    [LibraryImport("advapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int OpenProcessToken(nint process, int access, out SafeAccessTokenHandle token);

    [LibraryImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int OpenProcessToken(SafeProcessHandle process, int access, out SafeAccessTokenHandle token);

    [LibraryImport("advapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int GetTokenInformation(SafeAccessTokenHandle token, int kind, void* data,
        int size, out int length);

    [LibraryImport("wtsapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int WTSQuerySessionInformationW(nint server, int session, int kind,
        out nint info, out int length);

    [LibraryImport("wtsapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial void WTSFreeMemory(nint info);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint GetProcessWindowStation();

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int GetUserObjectInformationW(nint obj, int kind, int* flags, int size, out int length);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint OpenInputDesktop(int flags, int inherit, int access);

    [LibraryImport("user32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int CloseDesktop(nint desktop);
}
