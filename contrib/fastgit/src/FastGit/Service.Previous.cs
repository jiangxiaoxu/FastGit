using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;

namespace FastGit;

internal static partial class Service
{
    // v2 and v3 hashed the account name, without a token or session ID.
    internal static string PreviousDigest(string root, FileIdentity identity) =>
        Convert.ToHexString(Digest(
            Environment.UserDomainName + "\\" + Environment.UserName + "\0" +
            Git.InstallRoot + "\0" +
            Path.TrimEndingDirectorySeparator(root).ToUpperInvariant() +
            $"\0{identity.Volume:X16}{identity.Id:X32}"));

    private static void StopPreviousService(string digest, bool wait)
    {
        if (Git.InstallRoot is { } install)
            RetirePrevious(install, digest, wait ? Environment.TickCount64 + ExchangeTimeoutMs : null,
                static () => Build.Value.AsSpan().SequenceEqual(BuildDigest()));
    }

    internal static void RetirePrevious(string install, string digest, long? until, Func<bool> currentBuild)
    {
        Stop("fastgit-v3-" + digest);
        Stop("fastgit-v2-" + digest);

        void Stop(string name)
        {
            try
            {
                // Old mutexes were session-local. Discover a listener by its
                // pipe, but never send it a command from another protocol.
                while (true)
                {
                    using var pipe = OpenPreviousPipe(name, until);
                    if (pipe == null) return;
                    using var server = ServerProcess(ServerPid(pipe));
                    if (server == null || !EventWaitHandle.TryOpenExisting(
                        StopEventName(install, server.Id), out var signal)) return;
                    using (signal)
                    {
                        // A rollback can leave this process alive while the
                        // installation is legitimately using v3 or v2 again.
                        if (File.Exists(Path.Combine(install, ".fastgit-update", "pending")) ||
                            !currentBuild()) return;
                        signal.Set();
                    }
                    pipe.Dispose(); // Release the old server's pending header read.
                    if (until == null) return;

                    // Multiple sessions can have listeners with the same name.
                    // Only explicit stop drains them, on one shared deadline.
                    long left = until.Value - Environment.TickCount64;
                    if (left <= 0 || !server.WaitForExit((int)left))
                        throw new TimeoutException("previous service has not stopped yet.");
                }
            }
            catch (UnauthorizedAccessException) { } // A different token can own the old pipe.
            catch (Exception e) when (until == null && e is IOException or Win32Exception or
                InvalidOperationException or WaitHandleCannotBeOpenedException)
            {
                // Retry at a health check without blocking Git.
            }
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial int WaitNamedPipeW(string name, int timeout);

    private static NamedPipeClientStream? OpenPreviousPipe(string name, long? until)
    {
        const int pipeBusy = 231, timedOut = 121;
        while (true)
        {
            var pipe = OpenIdlePipe(name, out int error);
            if (pipe != null || until == null || error != pipeBusy) return pipe;
            // WaitNamedPipe returns immediately if the last listener exits.
            // Zero would ask Windows for the pipe's default timeout.
            long left = until.Value - Environment.TickCount64;
            if (left <= 0) throw new TimeoutException("previous service is busy.");
            if (WaitNamedPipeW($@"\\.\pipe\{name}", (int)left) != 0) continue;
            if (Marshal.GetLastPInvokeError() == timedOut)
                throw new TimeoutException("previous service is busy.");
            return null;
        }
    }
}
