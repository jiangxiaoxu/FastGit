using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace FastGit.Update;

internal static partial class DaemonRetirement
{
    // Match Service.StopEventName across Windows sessions and user profiles.
    internal static string StopEventName(string root, int pid)
    {
        string path = Path.TrimEndingDirectorySeparator(root).ToUpperInvariant();
        string id = Convert.ToHexString(SHA256.HashData(Encoding.Unicode.GetBytes(path)));
        return $@"Global\FastGit.stop.{id}.{pid}";
    }

    // ServiceImage starts a private copy named by the executable's SHA-256.
    // A new daemon may already be serving requests by the time we commit.
    internal static bool IsOldImage(string image, string currentHash)
    {
        string? directory = Path.GetDirectoryName(image);
        string? hash = Path.GetFileName(directory);
        return Path.GetFileName(image).Equals("fastgit-daemon.exe", StringComparison.OrdinalIgnoreCase) &&
            Path.GetDirectoryName(directory)?.EndsWith(@"\FastGit\runtime", StringComparison.OrdinalIgnoreCase) == true &&
            hash is { Length: 64 } && hash.All(char.IsAsciiHexDigit) &&
            !hash.Equals(currentHash, StringComparison.OrdinalIgnoreCase);
    }

    internal static string? Retire(string root, string currentHash)
    {
        List<(int Pid, SafeProcessHandle Handle)> requested = [];
        HashSet<int> unconfirmed = [];
        try
        {
            var buffer = new char[32768];
            foreach (var candidate in Process.GetProcessesByName("fastgit-daemon"))
            {
                using var process = candidate;
                int pid = process.Id;
                try
                {
                    if (!EventWaitHandle.TryOpenExisting(StopEventName(root, pid), out var signal))
                        continue;
                    using var stop = signal;
                    // Keep the same process handle for identification and exit
                    // confirmation. A PID alone could be reused during the wait.
                    const int queryLimited = 0x1000, synchronize = 0x100000;
                    var handle = OpenProcess(queryLimited | synchronize, 0, pid);
                    if (handle.IsInvalid)
                    {
                        // ERROR_INVALID_PARAMETER means the process already exited.
                        if (Marshal.GetLastPInvokeError() != 87) unconfirmed.Add(pid);
                        handle.Dispose();
                        continue;
                    }
                    int length = buffer.Length;
                    if (QueryFullProcessImageNameW(handle, 0, buffer, ref length) == 0)
                    {
                        if (WaitForSingleObject(handle, 0) != 0) unconfirmed.Add(pid);
                    }
                    else if (IsOldImage(new string(buffer, 0, length), currentHash))
                    {
                        requested.Add((pid, handle));
                        stop.Set();
                        continue;
                    }
                    handle.Dispose();
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or
                    WaitHandleCannotBeOpenedException)
                {
                    unconfirmed.Add(pid);
                }
            }

            // Signal the whole batch before spending any of the shared wait budget.
            long deadline = Environment.TickCount64 + 2500;
            foreach (var (pid, handle) in requested)
                if (WaitForSingleObject(handle, (int)Math.Max(0, deadline - Environment.TickCount64)) != 0)
                    unconfirmed.Add(pid);
            return unconfirmed.Count == 0 ? null :
                $"Could not confirm shutdown of old FastGit daemons (PID {string.Join(", ", unconfirmed)}).";
        }
        catch (Exception e)
        {
            return $"Could not check old FastGit daemons. {e.Message}";
        }
        finally
        {
            foreach (var (_, handle) in requested) handle.Dispose();
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial SafeProcessHandle OpenProcess(int access, int inherit, int pid);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int QueryFullProcessImageNameW(SafeProcessHandle process,
        int flags, Span<char> image, ref int length);

    [LibraryImport("kernel32.dll")]
    private static partial int WaitForSingleObject(SafeProcessHandle process, int milliseconds);
}
