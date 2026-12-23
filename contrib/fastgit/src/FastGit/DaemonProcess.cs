using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace FastGit;

internal static unsafe partial class DaemonProcess
{
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint CreateNoWindow = 0x08000000;

    internal static int IdleTimeout(string? value) =>
        int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture,
            out int ms) ? ms : 0;

    // An enclosing Windows job can end the daemon without running its
    // shutdown code. Observe the current job once and leave it unchanged.
    internal static string? JobMembership()
    {
        const int basicLimitInformation = 2;
        const uint killOnJobClose = 0x2000;
        if (!OperatingSystem.IsWindows() || IsProcessInJob(-1, 0, out int member) == 0)
            return null;
        if (member == 0) return "none";
        return QueryInformationJobObject(0, basicLimitInformation, out var limits,
            sizeof(JobLimits), out int read) != 0 && read >= sizeof(JobLimits) &&
            (limits.Flags & killOnJobClose) != 0 ? "kill on close" : "member";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobLimits
    {
        public long ProcessTime, JobTime;
        public uint Flags;
        public nuint MinimumWorkingSet, MaximumWorkingSet;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint Priority, Scheduling;
    }

    [LibraryImport("kernel32.dll")]
    private static partial int IsProcessInJob(nint process, nint job, out int member);

    [LibraryImport("kernel32.dll")]
    private static partial int QueryInformationJobObject(nint job, int kind, out JobLimits limits,
        int size, out int read);

    // Only request a priority class when explicitly configured. Without
    // a flag, Windows can inherit BelowNormal or Idle from the caller.
    // Match fastgit_priority() in compat/win32/fastgit.c.
    internal static ProcessPriorityClass? Priority(string? value) =>
        value?.ToUpperInvariant() switch
        {
            "NORMAL" => ProcessPriorityClass.Normal,
            "ABOVE-NORMAL" => ProcessPriorityClass.AboveNormal,
            "HIGH" => ProcessPriorityClass.High,
            _ => null
        };

    // The private runtime image includes a full SHA-256 directory name.
    // Its path can exceed MAX_PATH even for a short worktree name.
    internal static string ImagePath(string path)
    {
        if (path.Length < 260) return path;
        // An extended-length path bypasses Win32 slash normalization.
        path = path.Replace('/', '\\');
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) return path;
        return path.StartsWith(@"\\", StringComparison.Ordinal)
            ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
    }

    public static bool Start(ProcessStartInfo start, EventWaitHandle? starting = null, SafeHandle? inbox = null)
    {
        var command = new StringBuilder($"\"{start.FileName}\"");
        foreach (string arg in start.ArgumentList)
        {
            // Only fixed words and paths. Double trailing backslashes
            // before a closing quote so the CRT preserves them.
            if (arg.Contains('"')) return false;
            if (arg.Length != 0 && !arg.AsSpan().ContainsAny(' ', '\t'))
                command.Append(' ').Append(arg);
            else
            {
                int tail = arg.Length - arg.AsSpan().TrimEnd('\\').Length;
                command.Append(" \"").Append(arg)
                    .Append('\\', tail).Append('"');
            }
        }
        var buffer = new char[command.Length + 1];
        command.CopyTo(0, buffer, 0, command.Length);
        string environment = string.Join('\0', start.Environment
            .Where(pair => pair.Value != null)
            .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => $"{pair.Key}={pair.Value}")) + "\0\0";

        // Git may hold inheritable files and pipes beyond its standard streams.
        var startup = new StartupInfo { Size = sizeof(StartupInfo) };
        start.Environment.TryGetValue("FASTGIT_PRIORITY", out var value);
        uint flags = CreateUnicodeEnvironment | CreateNoWindow;
        if (Priority(value) is { } priority) flags |= (uint)priority;
        fixed (char* line = buffer, block = environment)
        {
            if (CreateProcessW(ImagePath(start.FileName), line, 0, 0, inheritHandles: 0,
                flags, block,
                start.WorkingDirectory, &startup, out var info) == 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            try
            {
                // The initiating Git can exit before the daemon opens
                // its readiness event. Pin that event to the new process's
                // lifetime, without inheriting any other caller handles.
                // The extra reference carries no access rights.
                if (inbox != null) DuplicateHandle(-1, inbox, info.Process, out _, 0, 0, 0);
                return starting == null || DuplicateHandle(-1, starting.SafeWaitHandle,
                    info.Process, out _, 0, 0, 0) != 0;
            }
            finally
            {
                CloseHandle(info.Thread);
                CloseHandle(info.Process);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfo
    {
        public int Size;
        public nint Reserved, Desktop, Title;
        public uint X, Y, XSize, YSize, XCount, YCount, FillAttribute, Flags;
        public ushort ShowWindow, ReservedSize;
        public nint ReservedData, StandardInput, StandardOutput, StandardError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public nint Process, Thread;
        public uint ProcessId, ThreadId;
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial int CreateProcessW(string application, char* command,
        nint processAttributes, nint threadAttributes, int inheritHandles,
        uint flags, char* environment, string directory, StartupInfo* startup,
        out ProcessInformation info);

    [LibraryImport("kernel32.dll")]
    private static partial int CloseHandle(nint handle);

    [LibraryImport("kernel32.dll")]
    private static partial int DuplicateHandle(nint source, SafeHandle handle,
        nint target, out nint copy, uint access, int inherit, int options);
}
