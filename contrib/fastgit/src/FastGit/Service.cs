using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace FastGit;

// One consumer owns the snapshots and watches of each user/worktree.
// Git never waits on a pipe while computing a cache miss.
internal static partial class Service
{
    internal const int ReplyLimit = 256 * 1024 * 1024;
    private const int Declined = -1, Retire = -3;
    private const int HealthIntervalMs = 2000, ProbeTimeoutMs = 50;
    private const int LfsStartTimeoutMs = 250;
    private const int ExchangeTimeoutMs = 5000, StartTimeoutMs = 7000;
    private const int RequestHeader = CacheHeader.Size + CacheHeader.BuildSize;
    private const string PipePrefix = "fastgit-v3-";
    private static readonly Lazy<byte[]> Build = new(BuildDigest);

    // A different pipe family keeps command-executing daemons isolated
    // even while the installer is replacing the individual images.
    internal static string Id(string root, FileIdentity identity) =>
        PipePrefix + Convert.ToHexString(Digest(
            Environment.UserDomainName + "\\" + Environment.UserName + "\0" +
            Git.InstallRoot + "\0" +
            Path.TrimEndingDirectorySeparator(root).ToUpperInvariant() +
            $"\0{identity.Volume:X16}{identity.Id:X32}"));

    private static byte[] Digest(string text) => SHA256.HashData(Encoding.UTF8.GetBytes(text));

    private static byte[] BuildDigest()
    {
        var file = new FileInfo(Git.ServiceExecutable);
        // ZIP timestamps have only two-second precision. Include both
        // the installed fingerprint and this process's loaded version.
        string release = File.ReadAllText(Git.BuildFile);
        var version = typeof(Program).Assembly.GetName().Version;
        return Digest($"{version}\0{file.FullName}\0{file.Length}\0{file.LastWriteTimeUtc.Ticks}\0{release}");
    }

    private sealed record Packet(CacheHeader Header, byte[] Data, byte[] Extra)
    {
        internal static Packet Empty(int code) => new(new(code), [], []);

        internal static Packet From(Result? result)
        {
            if (result == null) return Empty(Declined);
            if (result.Output.Length > ReplyLimit || result.Error.Length > ReplyLimit)
                result = Result.Failure("response too large.");
            return new(new(result.Code, result.Output.Length, result.Error.Length),
                result.Output, result.Error);
        }

        internal static Packet From(CacheRequest request, CacheReply? reply)
        {
            if (reply == null) return Empty(Declined);
            var header = new CacheHeader(0, reply.Data.Length, reply.Dirty.Length,
                reply.Token, reply.Hit, reply.Refs);
            return header.ValidReply(request) ? new(header, reply.Data, reply.Dirty) : Empty(Declined);
        }
    }

    public static CacheReply? Begin(CacheRequest request, out ulong worktreeVolume)
    {
        var reply = Exchange(request.Root, ServiceCommand.Begin,
            CacheProtocol.Encode(request), default, out var endpoint, query: request);
        worktreeVolume = endpoint.Volume;
        if (reply == null) return null;
        var header = reply.Header;
        if (reply.Extra is [.., not 0] ||
            request.Kind == CacheKind.Lookup &&
            ReadInt32LittleEndian(reply.Data) is not (0x81a4 or 0x81ed or 0xa000 or 0xe000))
            return null;
        return new(header.Token, header.Hit, header.Refs, reply.Data, reply.Extra);
    }

    public static bool Publish(string root, Guid ticket, ReadOnlyMemory<byte> data,
        ReadOnlyMemory<byte> extra, FillTiming timing) =>
        Exchange(root, ServiceCommand.Publish, data, extra, out _, ticket, timing: timing) != null;

    public static string? WriterHints(string root, string indexPath, Span<byte> output)
    {
        // Only a complete response may narrow the FSMonitor recheck.
        if (output.Length < 2) return null;
        output[0] = (byte)'/';
        output[1] = 0;
        var reply = Exchange(root, ServiceCommand.Writer, CacheProtocol.EncodeWriter(indexPath),
            default, out var endpoint, hintLimit: output.Length);
        if (reply == null || reply.Data is [.., not 0]) return null;
        reply.Data.CopyTo(output);
        // C reserves a final zero byte even for a full reply. A shorter
        // recheck must not expose bytes from a previous longer list.
        if (reply.Data.Length < output.Length) output[reply.Data.Length] = 0;
        return endpoint.Name + ".published";
    }

    public static int? Call(Route route)
    {
        var command = route.Args switch
        {
            ["start"] => ServiceCommand.Start,
            ["stop"] => ServiceCommand.Stop,
            ["stats" or "status", ..] => ServiceCommand.Stats,
            ["doctor"] => ServiceCommand.Doctor,
            ["doctor", "--json"] => ServiceCommand.DoctorJson,
            ["cache", "invalidate"] => ServiceCommand.Invalidate,
            _ => (ServiceCommand)0
        };
        if (command == 0) return null;
        Packet? reply;
        try
        {
            reply = Exchange(route.Root, command, default, default, out _, args: route.Args);
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException("service did not respond.");
        }
        if (reply != null)
            return Program.Print(new Result(reply.Header.Code, reply.Data, reply.Extra));
        if (!route.Passive) return null;
        return Program.Print(command == ServiceCommand.Stats
            ? StatsDisplay.Stopped(route.Args.Contains("--json"))
            : Result.Text("FastGit is stopped."));
    }

    private static bool Running(string name)
    {
        if (!Mutex.TryOpenExisting(name, out var running)) return false;
        running.Dispose();
        return true;
    }

    private static Packet? Exchange(string root, ServiceCommand command, ReadOnlyMemory<byte> data,
        ReadOnlyMemory<byte> extra, out (string Name, ulong Volume) endpoint, Guid ticket = default,
        CacheRequest? query = null, int hintLimit = 0, string[]? args = null, FillTiming timing = default)
    {
        endpoint = default;
        var header = new CacheHeader((int)command, data.Length, extra.Length, ticket);
        if (Git.InstallRoot == null || !header.ValidRequest() ||
            FileIdentity.At(root) is not { } rootId) return null;
        string name = Id(root, rootId);
        endpoint = (name, rootId.Volume);
        if (command == ServiceCommand.Stop) StopPreviousService(name, wait: true);
        bool clean = command is ServiceCommand.LfsClean or ServiceCommand.LfsLookup;
        bool seed = query?.Kind == CacheKind.Seed;
        bool probe = clean || command == ServiceCommand.Writer || query?.Kind == CacheKind.Lookup;
        bool canStart = command == ServiceCommand.LfsClean ? ticket == default : !probe && command is not
            (ServiceCommand.Publish or ServiceCommand.Stop or ServiceCommand.Stats);
        if (!canStart && !Running(name)) return null;
        // One small write on the hot path. Publish sends the supplied
        // buffers directly, without concatenating the large binary fields.
        bool inline = clean || command is ServiceCommand.Begin or ServiceCommand.Writer;
        int prefix = command == ServiceCommand.Publish ? FillTiming.Size : 0;
        byte[] request = new byte[RequestHeader + (inline ? data.Length : prefix)];
        header.Write(request);
        Build.Value.CopyTo(request, CacheHeader.Size);
        if (inline) data.CopyTo(request.AsMemory(RequestHeader));
        if (prefix != 0) timing.Write(request.AsSpan(RequestHeader));

        for (int attempt = 0; ; attempt++)
        {
            using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut,
                PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
            int timeout = probe ? ProbeTimeoutMs : ExchangeTimeoutMs;
            using var deadline = new CancellationTokenSource(timeout);
            try { pipe.Connect(canStart ? 0 : timeout); }
            catch (TimeoutException) when (canStart)
            {
                if (!Running(name))
                {
                    if (clean)
                    {
                        // The source is held against writers. A cold preview
                        // has one budget for preparation, connect and reply.
                        long until = Environment.TickCount64 + LfsStartTimeoutMs;
                        deadline.CancelAfter(LfsStartTimeoutMs);
                        if (!StartLfsAsync(root, deadline.Token, Start).GetAwaiter().GetResult())
                            return null;
                        timeout = (int)Math.Max(0, until - Environment.TickCount64);
                    }
                    else
                    {
                        if (!Start(root)) return null;
                        timeout = StartTimeoutMs;
                        deadline.CancelAfter(timeout);
                    }
                }
                else if (seed) timeout = ProbeTimeoutMs;
                pipe.Connect(timeout);
            }

            // ls-files already has its index. Allow a cold start and the
            // usual build handshake, but never wait out a busy daemon or
            // a slow journal read just to warm a later :path lookup.
            if (seed) deadline.CancelAfter(ProbeTimeoutMs);

            // Stop and Retire close the server end before another Start
            // can run. LFS also verifies the server image before sending
            // any information about the file.
            int serverPid = clean || canStart || command is ServiceCommand.Stats or ServiceCommand.Stop
                ? ServerPid(pipe) : 0;
            if (clean && !LfsServer(serverPid)) return null;
            using var server = command is ServiceCommand.Stats or ServiceCommand.Stop
                ? ServerProcess(serverPid) : null;
            var token = deadline.Token;
            pipe.WriteAsync(request, token).AsTask().GetAwaiter().GetResult();
            if (!inline && data.Length != 0)
                pipe.WriteAsync(data, token).AsTask().GetAwaiter().GetResult();
            if (extra.Length != 0)
                pipe.WriteAsync(extra, token).AsTask().GetAwaiter().GetResult();

            var response = CacheHeader.Read(Read(pipe, CacheHeader.Size, token));
            if (response == new CacheHeader(Declined)) return null;
            if (response == new CacheHeader(Retire))
            {
                // The old instance declined before executing anything.
                // Never retry a probe or a publication.
                if (probe || !canStart || attempt != 0) return null;
                using var retiring = ServerProcess(serverPid);
                if (retiring != null && !retiring.WaitForExit(ExchangeTimeoutMs)) return null;
                continue;
            }

            if (query != null)
            {
                if (!response.ValidReply(query)) return null;
            }
            else if (response.Token != default || response.Hit || response.Refs ||
                response.Code is < 0 or > 255 ||
                (uint)response.Length > ReplyLimit || (uint)response.Extra > ReplyLimit ||
                command == ServiceCommand.Publish && response != default ||
                command == ServiceCommand.LfsLookup && response.Length != LfsCleanCache.HitSize ||
                clean && (response.Code != 0 || response.Extra != 0 ||
                    (ticket == default ? response.Length is not (16 or LfsCleanCache.HitSize)
                        : response.Length != 0)) ||
                command == ServiceCommand.Writer &&
                (response.Code != 0 || response.Length > hintLimit || response.Extra != 0))
                throw new InvalidDataException("invalid service response.");

            var primary = Read(pipe, response.Length, token);
            var secondary = Read(pipe, response.Extra, token);
            if (command == ServiceCommand.Stats && response.Code == 0 && response.Extra == 0)
                return Packet.From(StatsDisplay.Format(args!, primary, server));
            if (command == ServiceCommand.Stop && server != null &&
                !server.WaitForExit(ExchangeTimeoutMs))
                throw new TimeoutException("service has not stopped yet.");
            return new(response, primary, secondary);
        }
    }

    private static byte[] Read(Stream pipe, int length, CancellationToken token)
    {
        if (length == 0) return [];
        byte[] bytes = GC.AllocateUninitializedArray<byte>(length);
        pipe.ReadExactlyAsync(bytes, token).AsTask().GetAwaiter().GetResult();
        return bytes;
    }

    [LibraryImport("kernel32.dll")]
    private static partial int GetNamedPipeClientProcessId(
        Microsoft.Win32.SafeHandles.SafePipeHandle handle, out int pid);

    [LibraryImport("kernel32.dll")]
    private static partial int GetNamedPipeServerProcessId(
        Microsoft.Win32.SafeHandles.SafePipeHandle handle, out int pid);

    private static int ServerPid(NamedPipeClientStream pipe) =>
        GetNamedPipeServerProcessId(pipe.SafePipeHandle, out int pid) != 0 ? pid : 0;

    private static Process? ServerProcess(int pid)
    {
        if (pid <= 0) return null;
        try { return Process.GetProcessById(pid); }
        catch (ArgumentException) { return null; } // The server already exited.
    }

    // A v2 daemon can outlive an in-place update. Connect only to obtain
    // the PID of this user's old worktree service. Do not send a command
    // on that pipe. Use the installer's per-installation stop event.
    private static void StopPreviousService(string name, bool wait)
    {
        if (Git.InstallRoot is not { } root) return;
        string previous = "fastgit-v2-" + name[PipePrefix.Length..];
        try
        {
            // An in-place rollback can leave this v3 process alive while
            // the restored installation is legitimately using v2 again.
            if (!Running(previous) ||
                File.Exists(Path.Combine(root, ".fastgit-update", "pending")) ||
                !Build.Value.AsSpan().SequenceEqual(BuildDigest())) return;
            using var pipe = new NamedPipeClientStream(".", previous, PipeDirection.InOut,
                PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
            pipe.Connect(wait ? ExchangeTimeoutMs : ProbeTimeoutMs);
            using var server = ServerProcess(ServerPid(pipe));
            if (server == null || !EventWaitHandle.TryOpenExisting(
                StopEventName(root, server.Id), out var signal)) return;
            using (signal) signal.Set();
            pipe.Dispose(); // Wake any pending header read in the old service.
            if (wait && !server.WaitForExit(ExchangeTimeoutMs))
                throw new TimeoutException("previous service has not stopped yet.");
        }
        catch (Exception e) when (!wait && e is IOException or UnauthorizedAccessException or
            TimeoutException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // A busy old service must not block Git. Retry at a health check.
        }
    }

    // A live Windows image cannot be overwritten. Start a content-addressed
    // private copy so unzipping an update never needs to stop idle sessions.
    private static string ServiceImage(CancellationToken token)
    {
        byte[] bytes = File.ReadAllBytes(Git.ServiceExecutable);
        token.ThrowIfCancellationRequested();
        byte[] hash = SHA256.HashData(bytes);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(local)) throw new IOException("Local application data is unavailable.");
        string dir = Path.Combine(local, "FastGit", "runtime", Convert.ToHexString(hash));
        string path = Path.Combine(dir,
            Path.GetFileName(Git.ServiceExecutable));
        if (!File.Exists(path))
        {
            Directory.CreateDirectory(dir);
            string temp = Path.Combine(dir, Path.GetRandomFileName());
            try
            {
                File.WriteAllBytes(temp, bytes);
                token.ThrowIfCancellationRequested();
                try { File.Move(temp, path); }
                catch (IOException) when (File.Exists(path)) { }
            }
            finally { File.Delete(temp); }
        }
        using var image = File.OpenRead(path);
        if (!SHA256.HashData(image).AsSpan().SequenceEqual(hash))
            throw new IOException("FastGit runtime copy does not match the portable application.");
        return path;
    }

    private static bool Start(string root, CancellationToken token = default)
    {
        if (Git.InstallRoot is not { } install ||
            FileIdentity.At(Path.Combine(root, ".git")) == null) return false;
        token.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(ServiceImage(token))
        {
            WorkingDirectory = Environment.SystemDirectory
        };
        start.ArgumentList.Add("self");
        start.ArgumentList.Add("__serve");
        start.ArgumentList.Add(root);
        start.ArgumentList.Add(install);
        Git.ApplyEnvironment(start);
        start.Environment.Remove("GIT_OPTIONAL_LOCKS");
        start.Environment.Remove("FASTGIT_LOCK_TIMEOUT_MS");
        token.ThrowIfCancellationRequested();
        return DaemonProcess.Start(start);
    }

    public static int Run(string root)
    {
        string marker = Path.Combine(root, ".git");
        if (Git.InstallRoot is not { } install ||
            FileIdentity.At(root) is not { } rootId ||
            FileIdentity.At(marker) is not { } gitId) return 1;
        string name = Id(root, rootId);
        using var mutex = new Mutex(true, name, out bool created);
        if (!created) return 0;

        using var stop = new EventWaitHandle(false,
            EventResetMode.ManualReset, StopEventName(install, Environment.ProcessId));
        using var published = new EventWaitHandle(false,
            EventResetMode.AutoReset, name + ".published");
        using var activity = new ActivityWriter(entry => entry.Save(root, rootId));
        using var repository = new Repository(root, activity.Enqueue);
        using var clean = new LfsCleanCache();
        var cleanVerification = new LfsVerification(() =>
            JournalFence.GetVolumeFormat(root) == "ReFS" && VerifyLfsImage());
        byte[] build = Build.Value;

        // Directory notifications cover children, not a move of the root.
        // Check identity without scanning the tree or keeping files open.
        bool Attached() => FileIdentity.At(marker) == gitId &&
            repository.IsAttached(rootId);

        long checkPreviousAt = long.MaxValue;
        void CheckPreviousService()
        {
            if (Environment.TickCount64 < checkPreviousAt) return;
            checkPreviousAt = Environment.TickCount64 + HealthIntervalMs;
            StopPreviousService(name, wait: false);
        }

        // A slow reader retains only immutable bytes, never the repository.
        List<Task> transfers = [];
        long idleAt = long.MaxValue;
        while (true)
        {
            if (stop.WaitOne(0)) break;
            transfers.RemoveAll(t => t.IsCompleted);
            if (transfers.Count == 8)
            {
                if (Task.WaitAny(transfers.ToArray(), HealthIntervalMs) < 0 &&
                    !Attached()) break;
                continue;
            }
            var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 9, PipeTransmissionMode.Byte,
                PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous, 4096, 128 * 1024);
            bool active = false;
            try
            {
                var connected = pipe.WaitForConnectionAsync();
                WaitHandle[] foreground =
                    [((IAsyncResult)connected).AsyncWaitHandle,
                     stop, published];
                WaitHandle[]? subscribed = null;
                WaitHandle[] handles = foreground;
                long checkAt = Environment.TickCount64 + HealthIntervalMs;
                while (true)
                {
                    clean.Sweep();
                    // No request is executing here. Check before accepting
                    // the next one, even when stats are polled continuously.
                    if (Environment.TickCount64 >= idleAt && !stop.WaitOne(0) &&
                        transfers.TrueForAll(t => t.IsCompleted))
                    {
                        transfers.Clear();
                        idleAt = long.MaxValue;
                        clean.Clear();
                        repository.ReleaseIdleCache();
                    }
                    var signals = repository.WatchSignals;
                    if (signals != subscribed)
                    {
                        handles = signals == null ? foreground :
                            [.. foreground, .. signals];
                        subscribed = signals;
                    }
                    bool warm = repository.CanWarm;
                    int ready = WaitHandle.WaitAny(handles,
                        warm ? 0 : HealthIntervalMs);
                    if (ready == 0 || ready == 1) break;
                    if (ready == WaitHandle.WaitTimeout && warm)
                    {
                        repository.Warm();
                        continue;
                    }
                    if (ready >= foreground.Length &&
                        ready != WaitHandle.WaitTimeout)
                    {
                        // An editor can fill a 64 KiB buffer in less
                        // than one timer tick. Rearm first. Foreground
                        // handles win the next wait if both are ready.
                        repository.CollectNotifications();
                        if (Environment.TickCount64 < checkAt) continue;
                    }
                    if (!Attached()) break;
                    CheckPreviousService();
                    checkAt = Environment.TickCount64 + HealthIntervalMs;
                    if (ready == 2) repository.Prefetch();
                }
                if (!connected.IsCompleted || stop.WaitOne(0)) break;
                connected.GetAwaiter().GetResult();
                connected.Dispose();
                using var deadline = new CancellationTokenSource(ExchangeTimeoutMs);
                byte[] request = Read(pipe, RequestHeader, deadline.Token);
                var header = CacheHeader.Read(request);
                if (!header.ValidRequest()) continue;
                var command = (ServiceCommand)header.Code;
                bool sameBuild = request.AsSpan(CacheHeader.Size).SequenceEqual(build);
                var query = command == ServiceCommand.Begin
                    ? CacheProtocol.Decode(Read(pipe, header.Length, deadline.Token)) : null;
                bool lfs = command is ServiceCommand.LfsClean or ServiceCommand.LfsLookup;
                bool probe = lfs || command is ServiceCommand.Writer or ServiceCommand.Publish ||
                    query?.Kind == CacheKind.Lookup;
                if (command == ServiceCommand.Stop || !Attached() ||
                    !sameBuild && !probe && command != ServiceCommand.Stats)
                {
                    repository.Dispose();
                    Task.WaitAll(transfers.ToArray(), TimeSpan.FromSeconds(2));
                    var farewell = command == ServiceCommand.Stop
                        ? Packet.From(Result.Text("FastGit stopped.")) : Packet.Empty(Retire);
                    Send(pipe, farewell).GetAwaiter().GetResult();
                    return 0;
                }

                Packet reply;
                active = sameBuild && command != ServiceCommand.Stats;
                if (active && !probe)
                {
                    if (checkPreviousAt == long.MaxValue) checkPreviousAt = 0;
                    CheckPreviousService();
                }
                if (probe && !sameBuild)
                    reply = Packet.Empty(Declined);
                else if (query != null || command == ServiceCommand.Publish || lfs)
                {
                    // A client cannot claim another process's outstanding
                    // token. Both connections obtain their PID from Windows.
                    if (GetNamedPipeClientProcessId(pipe.SafePipeHandle, out int pid) == 0 ||
                        pid <= 0) continue;
                    if (lfs)
                    {
                        byte[] data = Read(pipe, header.Length, deadline.Token);
                        bool allowFill = command == ServiceCommand.LfsClean;
                        var result = (allowFill || clean.HasEntries) && LfsClient(pid) &&
                            cleanVerification.Check(Environment.TickCount64)
                            ? clean.Exchange(root, rootId.Volume, pid, header.Token, data, allowFill) : null;
                        reply = result == null ? Packet.Empty(Declined) : Packet.From(Result.Ok(result));
                    }
                    else if (query != null)
                        reply = Packet.From(query, query.Root == root
                            ? repository.Begin(pid, query) : null);
                    else
                    {
                        // Only matching builds exchange the publish-specific
                        // prefix. Keep the handshake and both payloads intact.
                        var timing = FillTiming.Read(Read(pipe, FillTiming.Size, deadline.Token));
                        byte[] data = Read(pipe, header.Length, deadline.Token);
                        byte[] extra = Read(pipe, header.Extra, deadline.Token);
                        reply = Packet.Empty(repository.Publish(pid, header.Token, data, extra, timing)
                            ? 0 : Declined);
                    }
                }
                else if (command == ServiceCommand.Writer)
                    reply = Packet.From(repository.WriterHints(CacheProtocol.DecodeWriter(
                        Read(pipe, header.Length, deadline.Token))));
                else
                {
                    if (command == ServiceCommand.Invalidate) clean.Clear();
                    string[] args = command switch
                    {
                        ServiceCommand.Start => ["start"],
                        ServiceCommand.Stats => ["stats", "--json"],
                        ServiceCommand.Doctor => ["doctor"],
                        ServiceCommand.DoctorJson => ["doctor", "--json"],
                        ServiceCommand.Invalidate => ["cache", "invalidate"],
                        _ => throw new InvalidDataException("unknown service request.")
                    };
                    reply = Packet.From(repository.Execute(new Route(root, args)));
                }

                Task send = Send(pipe, reply);
                pipe = null;
                if (reply.Data.Length + reply.Extra.Length > 128 * 1024)
                    transfers.Add(send);
                else
                    send.GetAwaiter().GetResult();
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or
                InvalidDataException or ArgumentException or NotSupportedException)
            {
                // An invalid or incomplete frame is never retried.
            }
            finally
            {
                pipe?.Dispose();
                if (active && repository.IdleTimeoutMs > 0)
                    idleAt = Environment.TickCount64 + repository.IdleTimeoutMs;
            }
        }

        repository.Dispose();
        Task.WaitAll(transfers.ToArray(), TimeSpan.FromSeconds(2));
        return 0;
    }

    // Setup can request a graceful stop without opening a repository or
    // executing files from a previous installation. Match setup/Processes.iss.
    private static string StopEventName(string install, int pid)
    {
        string path = Path.TrimEndingDirectorySeparator(install);
        byte[] bytes = Encoding.Unicode.GetBytes(path.ToUpperInvariant());
        string id = Convert.ToHexString(SHA256.HashData(bytes));
        return $@"Global\FastGit.stop.{id}.{pid}";
    }

    private static async Task Send(NamedPipeServerStream pipe, Packet reply)
    {
        using (pipe)
        using (var deadline = new CancellationTokenSource(ExchangeTimeoutMs))
        {
            byte[] header = new byte[CacheHeader.Size];
            reply.Header.Write(header);
            try
            {
                await pipe.WriteAsync(header, deadline.Token);
                if (reply.Data.Length != 0)
                    await pipe.WriteAsync(reply.Data, deadline.Token);
                if (reply.Extra.Length != 0)
                    await pipe.WriteAsync(reply.Extra, deadline.Token);
            }
            catch (Exception e) when (e is IOException or OperationCanceledException)
            {
                // Git may have stopped waiting. Only discard this transfer.
            }
        }
    }
}
