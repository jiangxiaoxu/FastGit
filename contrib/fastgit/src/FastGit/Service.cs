using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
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
    private const string PipePrefix = "fastgit-v4-";
    private const string InitialRead = "FASTGIT_INITIAL_READ";
    private const int InitialReadLimit = 16 * 1024;
    private static readonly Lazy<byte[]> Build = new(BuildDigest);
    private static readonly Lazy<string[]> ReleaseHashes = new(() =>
    {
        string[] hashes = File.ReadAllLines(Git.BuildFile);
        if (hashes.Length != 4 || hashes.Any(hash =>
            hash.Length != 64 || !hash.All(char.IsAsciiHexDigit)))
            throw new IOException("Invalid FastGit build fingerprint.");
        return hashes;
    }, LazyThreadSafetyMode.PublicationOnly);

    // The pipe spans Windows sessions. Use the same scope for every
    // coordination object, without granting access to other users.
    internal static readonly NamedWaitHandleOptions UserScope = new() { CurrentSessionOnly = false };
    internal static int? SessionId { get; } =
        OperatingSystem.IsWindows() && ProcessIdToSessionId(Environment.ProcessId, out int id) != 0 && id >= 0
            ? id : null;

    [LibraryImport("kernel32.dll")]
    private static partial int ProcessIdToSessionId(int pid, out int session);

    private static readonly Lazy<string> User = new(() =>
    {
        using var identity = WindowsIdentity.GetCurrent();
        // Preserve the token-owner check used by CurrentUserOnly even
        // when the elevated and ordinary logons have the same user SID.
        if (identity.User == null || identity.Owner == null) throw new UnauthorizedAccessException();
        return identity.User.Value + "\0" + identity.Owner.Value;
    });

    internal static string Id(string root, FileIdentity identity) =>
        PipePrefix + Convert.ToHexString(Digest(
            User.Value + "\0" + Git.InstallRoot + "\0" +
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
        // A same-version client can still expect a different Publish
        // prefix, checkpoint acknowledgement or rebuilding reply.
        return Digest($"{version}\0{file.FullName}\0{file.Length}\0{file.LastWriteTimeUtc.Ticks}\0{release}\0{FillTiming.Size}\0progress-v2+recheck-v1+refresh-v3+checkpoint-v1+listings-v1+usn-v1+sessions-v1");
    }

    internal sealed record Packet(CacheHeader Header, byte[] Data, byte[] Extra, ForegroundSamples.Tag Job = default)
    {
        internal static Packet Empty(int code) => new(new(code), [], []);
        internal static Packet Bypass(ForegroundSamples.Tag job) =>
            new(new(CacheHeader.Rebuilding), [], [], job);

        // Only the no-IPC path needs the current job from shared memory.
        // Do not attach a stale tag if the ready signal changed meanwhile.
        internal static Packet Busy(string name, out bool local)
        {
            using var samples = ForegroundSamples.Open(name);
            local = samples != null;
            var job = samples?.Current() ?? default;
            if (job.Id == 0 || !Rebuild.Busy(name) || samples!.Current() != job)
                job = new(0, 0, 0);
            return Bypass(job);
        }

        internal static Packet From(Result? result)
        {
            if (result == null) return Empty(Declined);
            if (result.Output.Length > ReplyLimit || result.Error.Length > ReplyLimit)
                result = Result.Failure("response too large.");
            return new(new(result.Code, result.Output.Length, result.Error.Length),
                result.Output, result.Error);
        }

        internal static Packet From(CacheRequest request, CacheReply? reply, bool progress = false)
        {
            if (reply == null) return Empty(Declined);
            var header = new CacheHeader(reply.Code,
                reply.Data.Length, reply.Dirty.Length,
                reply.Token, reply.Hit, reply.Refs, reply.Sample);
            return header.ValidReply(request, progress) ? new(header, reply.Data, reply.Dirty, reply.Job) : Empty(Declined);
        }
    }

    public static CacheReply? Begin(CacheRequest request, out (string Name, ulong Volume) endpoint,
        bool worker = false, bool allowProgress = false)
    {
        endpoint = default;
        if (worker && request.Kind == CacheKind.Listings) return null;
        var bytes = CacheProtocol.Encode(request);
        var command = request.Kind == CacheKind.Listings ? ServiceCommand.RebuildRead :
            worker ? ServiceCommand.RebuildBegin : ServiceCommand.Begin;
        var reply = Exchange(request.Root, command, bytes, default, out endpoint, query: request);
        if (reply?.Header.Code == CacheHeader.Rebuilding)
        {
            if (worker) return null;
            var transfer = SessionTransfer.Read(reply.Extra);
            // A recheck belongs to this exact trigger. It must not be
            // replaced by a later preview or interpreted as a hit.
            if (reply.Data.Length != 0)
                return CacheProtocol.ValidRecheck(request, reply.Data, reply.Job, Environment.ProcessId, endpoint.Volume)
                    ? CacheReply.Rebuilding with { Job = reply.Job, Data = reply.Data, Transfer = transfer } : null;
            // A whole-tree reader can start contributing before the first
            // hit. Never exchange the trigger's startup gate for a preview.
            if (allowProgress && request.Kind == CacheKind.Tracked &&
                request.Version.Id.Volume == endpoint.Volume &&
                (TrackedHandoff.CanSupplement(request) || Rebuild.HasProgress(endpoint.Name)) &&
                BorrowTracked(request, endpoint.Name, reply.Job, bytes) is { } preview)
                return transfer.HasValue ? preview with { Transfer = transfer } : preview;
            return CacheReply.Rebuilding with { Job = reply.Job, Transfer = transfer };
        }
        if (reply?.Header.Code == CacheHeader.IndexOnly)
            return worker ? CacheReply.IndexOnly : null;
        if (reply == null) return null;
        var header = reply.Header;
        if (reply.Extra is [.., not 0] ||
            request.Kind == CacheKind.Lookup &&
            ReadInt32LittleEndian(reply.Data) is not (0x81a4 or 0x81ed or 0xa000 or 0xe000))
            return null;
        return new(header.Token, header.Hit, header.Refs, reply.Data, reply.Extra, Job: reply.Job);
    }

    // A retry joins only the original worktree and rebuild. Even if the
    // pipe reply is lost, the service can arm the reader's existing frame.
    internal static CacheReply? BorrowTracked(CacheRequest request, string endpoint,
        ForegroundSamples.Tag job, byte[]? encoded = null)
    {
        if (job.Id <= 0 || job.Phase != ForegroundSamples.Phase.Bypass ||
            job.Owner == Environment.ProcessId || request.Kind != CacheKind.Tracked) return null;
        try
        {
            var read = Exchange(request.Root, ServiceCommand.RebuildRead, encoded ?? CacheProtocol.Encode(request),
                default, out _, query: request, expectedJob: job.Id, expectedEndpoint: endpoint);
            if (read == null || read.Job != job || !CacheProtocol.ValidBitmap(read.Data, request.Version.Entries))
                return null;
            return new(default, true, read.Header.Refs, read.Data, [], Job: job);
        }
        catch (Exception e) when (e is TimeoutException or IOException or OperationCanceledException or
            InvalidDataException or UnauthorizedAccessException) { return null; }
    }

    public static bool Publish(string root, Guid ticket, ReadOnlyMemory<byte> data,
        ReadOnlyMemory<byte> extra, FillTiming timing, bool worker, out ForegroundSamples.Tag job)
    {
        var reply = Exchange(root, ServiceCommand.Publish, data, extra, out _, ticket, timing: timing,
            worker: worker);
        job = reply?.Job ?? default;
        return reply?.Header.Code == 0;
    }

    internal static byte[]? Progress(string root, Guid ticket, ReadOnlyMemory<byte> data, int entries)
    {
        var reply = Exchange(root, ServiceCommand.RebuildProgress, data, default, out _, ticket,
            worker: true, bitmapEntries: entries);
        return reply != null && CacheProtocol.ValidHintBitmap(reply.Data, entries) ? reply.Data : null;
    }

    private static bool IsBatchProbe(ServiceCommand command) => command is
        ServiceCommand.TrackedCheckpoint or ServiceCommand.TrackedRefresh or ServiceCommand.ListingCheckpoint;

    internal static bool Checkpoint(string root, Guid ticket, ReadOnlyMemory<byte> data) =>
        ProbeBatch(root, ticket, ServiceCommand.TrackedCheckpoint, data, 0) != null;

    internal static bool ListingCheckpoint(string root, Guid ticket, ReadOnlyMemory<byte> data) =>
        ProbeBatch(root, ticket, ServiceCommand.ListingCheckpoint, data, 0) != null;

    internal static byte[]? RefreshTracked(string root, Guid ticket, int entries)
    {
        if (CacheProtocol.HintBitmapSize(entries) == 0) return null;
        var reply = ProbeBatch(root, ticket, ServiceCommand.TrackedRefresh, default, entries);
        return reply != null && CacheProtocol.ValidHintBitmap(reply.Data, entries) ? reply.Data : null;
    }

    // Each foreground probe may only take an idle pipe. Its failure
    // does not cancel or change the original publication.
    private static Packet? ProbeBatch(string root, Guid ticket, ServiceCommand command,
        ReadOnlyMemory<byte> data, int entries)
    {
        try
        {
            return Exchange(root, command, data, default, out _, ticket, bitmapEntries: entries);
        }
        catch (Exception e) when (e is TimeoutException or IOException or OperationCanceledException or
            InvalidDataException or UnauthorizedAccessException) { return null; }
    }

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
            ["cache", "rebuild"] => ServiceCommand.Rebuild,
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
        if (!Mutex.TryOpenExisting(name, UserScope, out var running)) return false;
        running.Dispose();
        return true;
    }

    // A listener can retire after the first liveness check, including
    // while another reader occupies the pipe. Only a slow connection
    // rechecks the service. A new startup keeps its own full budget.
    private static bool ConnectExisting(NamedPipeClientStream pipe, string name, ServiceCommand command)
    {
        long until = Environment.TickCount64 + ExchangeTimeoutMs;
        try { pipe.Connect(ProbeTimeoutMs); return true; }
        catch (TimeoutException) { return WaitForExisting(name, command, until, pipe.Connect); }
    }

    internal static bool WaitForExisting(string name, ServiceCommand command, long until, Action<int> connect)
    {
        int wait = ProbeTimeoutMs;
        while (Running(name) || (command is ServiceCommand.Stats or ServiceCommand.Stop) && Rebuild.Busy(name))
        {
            long left = until - Environment.TickCount64;
            if (left <= 0) throw new TimeoutException();
            wait = (int)Math.Min(left, Math.Min(wait * 2, 250));
            try { connect(wait); return true; }
            catch (TimeoutException) { }
        }
        return false;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", StringMarshalling = StringMarshalling.Utf16,
        SetLastError = true)]
    private static partial Microsoft.Win32.SafeHandles.SafePipeHandle OpenPipe(
        string path, uint access, int share, nint security, FileMode mode, FileOptions flags, nint template);

    // NamedPipeClientStream.Connect(0) calls WaitNamedPipe(0) on a busy
    // instance, which asks Windows to wait for the server's default timeout.
    // Batch probes get one open and the same owner check as CurrentUserOnly.
    private static NamedPipeClientStream? OpenIdlePipe(string name, out int error)
    {
        const uint readWrite = 0xc0000000;
        error = 0;
        var handle = OpenPipe($@"\\.\pipe\{name}", readWrite, 0, 0, FileMode.Open, FileOptions.Asynchronous, 0);
        if (handle.IsInvalid)
        {
            error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            return null;
        }
        NamedPipeClientStream? pipe = null;
        try
        {
            pipe = new(PipeDirection.InOut, true, true, handle);
            using var user = WindowsIdentity.GetCurrent();
            if (user.Owner is not { } owner || owner != pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier)))
                throw new UnauthorizedAccessException();
            return pipe;
        }
        catch
        {
            if (pipe == null) handle.Dispose();
            else pipe.Dispose();
            throw;
        }
    }

    private static Packet? Exchange(string root, ServiceCommand command, ReadOnlyMemory<byte> data,
        ReadOnlyMemory<byte> extra, out (string Name, ulong Volume) endpoint, Guid ticket = default,
        CacheRequest? query = null, int hintLimit = 0, string[]? args = null, FillTiming timing = default,
        bool worker = false, int bitmapEntries = 0, long expectedJob = 0, string? expectedEndpoint = null)
    {
        endpoint = default;
        var header = new CacheHeader((int)command, data.Length, extra.Length, ticket);
        if (Git.InstallRoot == null || !header.ValidRequest() ||
            FileIdentity.At(root) is not { } rootId) return null;
        string name = Id(root, rootId);
        if (expectedEndpoint != null && name != expectedEndpoint) return null;
        endpoint = (name, rootId.Volume);
        bool clean = command is ServiceCommand.LfsClean or ServiceCommand.LfsLookup;
        bool batchProbe = IsBatchProbe(command);
        if ((command == ServiceCommand.Begin || command == ServiceCommand.Publish && !worker) &&
            Rebuild.Busy(name)) return Busy(root, name, query, data);
        if ((clean || command == ServiceCommand.Writer) && Rebuild.Busy(name)) return null;
        if (command == ServiceCommand.Stop) StopPreviousService(PreviousDigest(root, rootId), wait: true);
        bool seed = query?.Kind == CacheKind.Seed;
        bool idleOnly = batchProbe || command is ServiceCommand.RebuildRead or ServiceCommand.RebuildStatus;
        bool probe = clean || idleOnly || command == ServiceCommand.Writer || query?.Kind == CacheKind.Lookup;
        bool canStart = command == ServiceCommand.LfsClean ? ticket == default : !probe && command is not
            (ServiceCommand.Publish or ServiceCommand.Stop or ServiceCommand.Stats or ServiceCommand.RebuildBegin or
             ServiceCommand.RebuildProgress);
        // A new daemon can already own the pending request before its
        // pipe and mutex exist. Management must still reach that instance.
        bool joiningStartup = !canStart && (command is ServiceCommand.Stats or ServiceCommand.Stop) &&
            Rebuild.Busy(name);
        if (!canStart && !joiningStartup && !Running(name)) return null;
        // One small write on the hot path. Publish sends the supplied
        // buffers directly, without concatenating the large binary fields.
        bool inline = clean || command is ServiceCommand.Begin or ServiceCommand.RebuildBegin or
            ServiceCommand.RebuildRead or ServiceCommand.RebuildStatus or ServiceCommand.Writer;
        int prefix = command == ServiceCommand.Publish ? FillTiming.Size :
            command == ServiceCommand.RebuildRead ? sizeof(long) : 0;
        byte[] request = new byte[RequestHeader + prefix + (inline ? data.Length : 0)];
        header.Write(request);
        Build.Value.CopyTo(request, CacheHeader.Size);
        if (inline) data.CopyTo(request.AsMemory(RequestHeader + prefix));
        if (command == ServiceCommand.Publish) timing.Write(request.AsSpan(RequestHeader));
        if (command == ServiceCommand.RebuildRead) WriteInt64LittleEndian(request.AsSpan(RequestHeader), expectedJob);

        for (int attempt = 0; ; attempt++)
        {
            using var pipe = idleOnly ? OpenIdlePipe(name, out _) : new NamedPipeClientStream(".", name, PipeDirection.InOut,
                PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
            if (pipe == null) return null;
            int timeout = probe ? ProbeTimeoutMs : ExchangeTimeoutMs;
            using var deadline = new CancellationTokenSource(timeout);
            try
            {
                if (canStart) pipe.Connect(0);
                else if (probe || joiningStartup)
                {
                    if (!idleOnly) pipe.Connect(timeout);
                }
                else if (!ConnectExisting(pipe, name, command)) return null;
            }
            catch (TimeoutException) when (canStart)
            {
                if (command == ServiceCommand.Begin && Rebuild.Busy(name))
                    return Busy(root, name, query, data);
                if (!Running(name))
                {
                    if (command == ServiceCommand.Begin && query?.Kind is CacheKind.Tracked or CacheKind.Seed &&
                        request.Length <= InitialReadLimit)
                    {
                        // The initial reader needs no data from a new service.
                        // Reserve one startup and hand off the same bounded
                        // frame that we would otherwise send over the pipe.
                        using var pending = Rebuild.Reserve(name, out bool created);
                        if (created && !Running(name))
                        {
                            using var samples = ForegroundSamples.Open(name, create: true);
                            string initial = EncodeInitial(name, Environment.ProcessId, request, out var job);
                            samples?.SetJob(job);
                            if (Start(root, default, pending, initial,
                                deferCopy: true, inbox: samples?.Handle))
                                return Packet.Bypass(job with { Phase = ForegroundSamples.Phase.Trigger });
                            // If the process could not retain the signal,
                            // finish the normal handshake without restarting.
                            if (FileIdentity.At(Path.Combine(root, ".git")) == null) return null;
                        }
                        else if (!created)
                        {
                            if (!pending.WaitOne(0)) return Busy(root, name, query, data);
                            if (!Running(name)) return null;
                        }
                        timeout = StartTimeoutMs;
                        deadline.CancelAfter(timeout);
                    }
                    else if (Rebuild.Busy(name))
                    {
                        if (command == ServiceCommand.Begin) return Busy(root, name, query, data);
                        if (clean) return null;
                        // An explicit management call joins the startup below.
                    }
                    else if (clean)
                    {
                        // The source is held against writers. A cold preview
                        // has one budget for preparation, connect and reply.
                        long until = Environment.TickCount64 + LfsStartTimeoutMs;
                        deadline.CancelAfter(LfsStartTimeoutMs);
                        if (!StartLfsAsync(root, deadline.Token, (path, token) => Start(path, token))
                            .GetAwaiter().GetResult())
                            return null;
                        timeout = (int)Math.Max(0, until - Environment.TickCount64);
                    }
                    else
                    {
                        if (!Start(root)) return null;
                        timeout = StartTimeoutMs;
                        deadline.CancelAfter(timeout);
                    }
                    pipe.Connect(timeout);
                }
                // An idle temporary daemon closes its listener before
                // flushing diagnostics. Do not wait for a vanished pipe.
                else if (command == ServiceCommand.Begin &&
                    (TemporaryService.Retiring(name) || !Running(name))) return null;
                else if (seed || probe) pipe.Connect(ProbeTimeoutMs);
                else if (!ConnectExisting(pipe, name, command))
                {
                    // Only an explicit management command can still
                    // start a service here. No frame has been sent.
                    if (command == ServiceCommand.Begin || attempt != 0) return null;
                    continue;
                }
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
            bool prompt = CacheProtocol.CanPrompt(command, query, Environment.GetEnvironmentVariable);
            if (prompt) request[^2] = 1;
            pipe.WriteAsync(request, token).AsTask().GetAwaiter().GetResult();
            if (prompt) request[^2] = 0; // A Retire retry can still take the cold-start route.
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

            if ((command == ServiceCommand.Publish && !worker ||
                command == ServiceCommand.RebuildStatus && query == null) &&
                response == new CacheHeader(CacheHeader.Rebuilding))
                return Packet.Bypass(ForegroundSamples.Tag.Read(Read(pipe, ForegroundSamples.Tag.Size, token)));
            if (command == ServiceCommand.RebuildStatus && (query == null || response.Code != CacheHeader.Rebuilding))
                return null;
            if (query != null)
            {
                if (!response.ValidReply(query, progress: command == ServiceCommand.RebuildRead)) return null;
                // The server must admit the probe promptly. Only a large
                // immutable page transfer gets the normal copy budget.
                if (query.Kind == CacheKind.Listings && response.Length + response.Extra > 128 * 1024)
                    deadline.CancelAfter(ExchangeTimeoutMs);
            }
            else if (command == ServiceCommand.RebuildProgress)
            {
                if (!response.ValidProgressReply(bitmapEntries)) return null;
            }
            else if (command is ServiceCommand.TrackedCheckpoint or ServiceCommand.ListingCheckpoint)
            {
                if (response != default) return null;
            }
            else if (batchProbe)
            {
                if (!response.ValidTrackedRefresh(bitmapEntries)) return null;
            }
            else if (response.Token != default || response.Hit || response.Refs || response.Sample ||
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

            var jobTag = response.Tagged ?
                ForegroundSamples.Tag.Read(Read(pipe, ForegroundSamples.Tag.Size, token)) : default;
            var primary = Read(pipe, response.Length, token);
            var secondary = Read(pipe, response.Extra, token);
            if (command == ServiceCommand.Stats && response.Code == 0 && response.Extra == 0)
            {
                if (attempt == 0 && args!.Contains("--wait") && server != null &&
                    Rebuild.InProgress(primary))
                {
                    pipe.Dispose();
                    if (!Rebuild.Wait(name, server.Id) || !Running(name)) return null;
                    continue;
                }
                return Packet.From(StatsDisplay.Format(args!, primary, server));
            }
            if (command == ServiceCommand.Stop && server != null &&
                !server.WaitForExit(ExchangeTimeoutMs))
                throw new TimeoutException("service has not stopped yet.");
            return new(response, primary, secondary, jobTag);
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

    private static string PrivateImage(string hash)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrEmpty(local)) throw new IOException("Local application data is unavailable.");
        return Path.Combine(local, "FastGit", "runtime", hash, Path.GetFileName(Git.ServiceExecutable));
    }

    private static string VerifyImage(string path, ReadOnlySpan<byte> expected)
    {
        using var image = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 256 * 1024,
            FileOptions.SequentialScan);
        if (!SHA256.HashData(image).AsSpan().SequenceEqual(expected))
            throw new IOException("FastGit runtime copy does not match the portable application.");
        return path;
    }

    // A live Windows image cannot be overwritten. Only the short-lived
    // copy step can run from the installation. The service stays private.
    private static string ServiceImage(CancellationToken token)
    {
        byte[] bytes = File.ReadAllBytes(Git.ServiceExecutable);
        token.ThrowIfCancellationRequested();
        byte[] hash = SHA256.HashData(bytes);
        string path = PrivateImage(Convert.ToHexString(hash));
        if (!File.Exists(path))
        {
            string dir = Path.GetDirectoryName(path)!;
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
        return VerifyImage(path, hash);
    }

    internal static string EncodeInitial(string name, int pid, byte[] request, out ForegroundSamples.Tag job)
    {
        var now = DateTime.UtcNow;
        job = ForegroundSamples.Tag.Job(ForegroundSamples.IdAt(now), pid, "cold start");
        return $"{name}:{pid}:{now.ToFileTimeUtc()}:{Convert.ToBase64String(request)}";
    }

    // The startup frame can only request a rebuild. It carries no paths
    // from argv and cannot supply a cache entry, hit or publication.
    internal static CacheRequest? DecodeInitial(string value, string name, ReadOnlySpan<byte> build,
        out (int Pid, long IssuedAt) owner)
    {
        owner = default;
        if (value.Length > 2 * InitialReadLimit) return null;
        var parts = value.Split(':', 4);
        if (parts.Length != 4 || parts[0] != name ||
            !int.TryParse(parts[1], out owner.Pid) || owner.Pid <= 0 ||
            !long.TryParse(parts[2], out owner.IssuedAt) || owner.IssuedAt <= 0 ||
            owner.IssuedAt > DateTime.MaxValue.ToFileTimeUtc()) return null;
        try
        {
            byte[] frame = Convert.FromBase64String(parts[3]);
            if (frame.Length is <= RequestHeader or > InitialReadLimit ||
                CacheHeader.Read(frame) != new CacheHeader((int)ServiceCommand.Begin, frame.Length - RequestHeader) ||
                !frame.AsSpan(CacheHeader.Size, CacheHeader.BuildSize).SequenceEqual(build)) return null;
            var query = CacheProtocol.Decode(frame.AsSpan(RequestHeader));
            return query.Kind is CacheKind.Tracked or CacheKind.Seed ? query : null;
        }
        catch (Exception e) when (e is FormatException or InvalidDataException or ArgumentException)
        {
            return null;
        }
    }

    private static bool Start(string root, CancellationToken token = default,
        EventWaitHandle? pending = null, string? initial = null, bool deferCopy = false, SafeHandle? inbox = null)
    {
        if (Git.InstallRoot is not { } install ||
            FileIdentity.At(Path.Combine(root, ".git")) == null) return false;
        token.ThrowIfCancellationRequested();
        // A first-time copy can be much slower than a native status.
        // Let the bundled daemon prepare and verify it after handoff.
        string? existing = deferCopy ? PrivateImage(ReleaseHashes.Value[2]) : null;
        bool prepare = existing != null && !File.Exists(existing);
        // Check the private image before executing it. The new service
        // checks the installed image against the same manifest on startup.
        string image = existing == null ? ServiceImage(token) :
            prepare ? Git.ServiceExecutable : VerifyImage(existing, Convert.FromHexString(ReleaseHashes.Value[2]));
        var start = new ProcessStartInfo(image)
        {
            WorkingDirectory = Environment.SystemDirectory
        };
        start.ArgumentList.Add("self");
        start.ArgumentList.Add(prepare ? "__prepare" : "__serve");
        start.ArgumentList.Add(root);
        start.ArgumentList.Add(install);
        Git.ApplyEnvironment(start);
        if (initial == null) start.Environment.Remove(InitialRead);
        else start.Environment[InitialRead] = initial;
        start.Environment.Remove("GIT_OPTIONAL_LOCKS");
        start.Environment.Remove("FASTGIT_LOCK_TIMEOUT_MS");
        token.ThrowIfCancellationRequested();
        return DaemonProcess.Start(start, pending, inbox);
    }

    // Put the lifetime outside the sample and rebuild scopes. Even a
    // cancellation during shutdown precedes the last service record.
    private sealed class Lifetime : IDisposable
    {
        private readonly Action<ActivityEntry> log;
        private readonly long started = Stopwatch.GetTimestamp();
        private readonly long id = ForegroundSamples.IdAt(DateTime.UtcNow);
        internal string? Reason { get; set; }
        internal int? IndexEntries { get; set; }

        internal Lifetime(Action<ActivityEntry> log, (int Pid, long IssuedAt) owner)
        {
            this.log = log;
            log(new ActivityEntry("service", "watch", 0, "started")
            {
                ServiceId = id, SystemUptimeMs = Environment.TickCount64,
                JobObject = DaemonProcess.JobMembership(),
                ServiceDetail = owner.Pid == 0 ? "start" : "cold start",
                TriggerPid = owner.Pid > 0 ? owner.Pid : null,
                RebuildId = owner.Pid > 0 ? ForegroundSamples.IdAt(DateTime.FromFileTimeUtc(owner.IssuedAt)) : null
            });
        }

        public void Dispose() => log(new ActivityEntry("service", "watch",
            Math.Round(Stopwatch.GetElapsedTime(started).TotalMilliseconds, 2), "stopped")
        { ServiceId = id, ServiceDetail = Reason ?? "error", IndexEntries = IndexEntries });
    }

    // Keep native per-volume timing hints alive between commands. The
    // service never interprets the data or uses it to validate a request.
    private static MemoryMappedFile? KeepScanHints(ulong volume)
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return identity.User is { } sid ? MemoryMappedFile.CreateOrOpen(
                $@"Local\FastGit.volume.v1.{volume:X16}.{sid.Value}", 16 * 1024) : null;
        }
        catch (Exception) { return null; }
    }

    public static int Run(string root, bool prepare)
    {
        string marker = Path.Combine(root, ".git");
        if (Git.InstallRoot is not { } install ||
            FileIdentity.At(root) is not { } rootId ||
            FileIdentity.At(marker) is not { } gitId) return 1;
        string name = Id(root, rootId);
        byte[] build = Build.Value;
        string? startup = Environment.GetEnvironmentVariable(InitialRead);
        (int Pid, long IssuedAt) owner = default;
        CacheRequest? initial = null;
        if (startup != null)
        {
            Environment.SetEnvironmentVariable(InitialRead, null);
            initial = DecodeInitial(startup, name, build, out owner);
            if (initial?.Root != root ||
                File.Exists(Path.Combine(install, ".fastgit-update", "pending"))) return 1;
        }
        if (prepare)
        {
            if (startup == null || Running(name) ||
                FileIdentity.At(Environment.ProcessPath!) is not { } image ||
                FileIdentity.At(Git.ServiceExecutable) != image) return 1;
            using var pending = Rebuild.Reserve(name, out _);
            using var inbox = ForegroundSamples.Open(name);
            return Start(root, default, pending, startup, inbox: inbox?.Handle) ? 0 : 1;
        }
        if (initial != null)
            VerifyImage(Git.ServiceExecutable, Convert.FromHexString(ReleaseHashes.Value[2]));
        using var temporary = TemporaryService.Create(root);
        using var mutex = new Mutex(true, name, UserScope, out bool created);
        if (!created) return 0;

        using var stop = new EventWaitHandle(false,
            EventResetMode.ManualReset, StopEventName(install, Environment.ProcessId));
        using var published = new EventWaitHandle(false,
            EventResetMode.AutoReset, name + ".published", UserScope);
        using var activity = new ActivityWriter(entry =>
        {
            if (!entry.Save(root, rootId)) throw new IOException("Activity log unavailable.");
        });
        using var lifetime = new Lifetime(activity.Enqueue, owner);
        using var usn = new NamedUsn(install, () => ReleaseHashes.Value[2], activity.Enqueue);
        using var hints = KeepScanHints(rootId.Volume);
        using var samples = ForegroundSamples.Open(name, create: true, log: activity.Enqueue);
        using var rebuild = new Rebuild(name, owner.IssuedAt, activity.Enqueue, samples);
        using var repository = new Repository(root, activity.Enqueue, rebuild);
        using var clean = new LfsCleanCache();
        var cleanVerification = new LfsVerification(() =>
            JournalFence.GetVolumeFormat(root) == "ReFS" && VerifyLfsImage());

        // Directory notifications cover children, not a move of the root.
        // Check identity without scanning the tree or keeping files open.
        bool Attached()
        {
            if (FileIdentity.At(marker) == gitId && repository.IsAttached(rootId)) return true;
            lifetime.Reason = "detached";
            return false;
        }

        string? previous = null;
        long checkPreviousAt = long.MaxValue;
        void CheckPreviousService()
        {
            if (Environment.TickCount64 < checkPreviousAt) return;
            checkPreviousAt = Environment.TickCount64 + HealthIntervalMs;
            StopPreviousService(previous ??= PreviousDigest(root, rootId), wait: false);
        }

        // A slow reader retains only immutable bytes, never the repository.
        List<Task> transfers = [];
        long idleAt = long.MaxValue;
        if (initial != null)
        {
            if (repository.Begin(owner.Pid, initial) != CacheReply.Rebuilding) return 1;
            checkPreviousAt = 0;
            CheckPreviousService();
            temporary?.Request(ServiceCommand.Begin, Environment.TickCount64);
            if (repository.IdleTimeoutMs > 0)
                idleAt = Environment.TickCount64 + repository.IdleTimeoutMs;
        }
        samples?.Drain();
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
            NamedPipeServerStream? pipe = null;
            bool active = false;
            ServiceCommand command = default;
            try
            {
                // Do not advertise an idle instance during monitor setup
                // or the initial index read. Peers can join at a later batch.
                rebuild.WatchTrigger(repository, rootId);
                pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 9, PipeTransmissionMode.Byte,
                    PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous, 4096, 128 * 1024);
                using var listening = temporary is { Enabled: true } ? new CancellationTokenSource() : null;
                var connected = pipe.WaitForConnectionAsync(listening?.Token ?? default);
                var incoming = ((IAsyncResult)connected).AsyncWaitHandle;
                WaitHandle[] foreground = samples?.Signal is { } posted ?
                    [incoming, stop, published, posted] : [incoming, stop, published];
                WaitHandle[]? subscribed = null;
                WaitHandle? stage = null, handoff = null, supplements = null;
                WaitHandle[] handles = foreground;
                long checkAt = Environment.TickCount64 + HealthIntervalMs;
                while (true)
                {
                    clean.Sweep();
                    // No request is executing here. Check before accepting
                    // the next one, even when stats are polled continuously.
                    if (listening != null && temporary != null && temporary.CheckIdle(Environment.TickCount64,
                        repository.RebuildState.Entries, rebuild.Active, connected, transfers) && !stop.WaitOne(0))
                    {
                        if (!Attached()) break;
                        if (repository.IdleIndexEntries() is { } entries &&
                            temporary.CancelAccept(name, connected, listening))
                        {
                            lifetime.Reason = "temporary idle";
                            lifetime.IndexEntries = entries;
                            return 0;
                        }
                    }
                    if (!rebuild.Active && Environment.TickCount64 >= idleAt && !stop.WaitOne(0) &&
                        transfers.TrueForAll(t => t.IsCompleted))
                    {
                        transfers.Clear();
                        idleAt = long.MaxValue;
                        clean.Clear();
                        repository.ReleaseIdleCache();
                    }
                    var signals = repository.WatchSignals;
                    if (signals != subscribed || stage != rebuild.Signal || handoff != rebuild.HandoffSignal ||
                        supplements != rebuild.SupplementSignal)
                    {
                        stage = rebuild.Signal;
                        handoff = rebuild.HandoffSignal;
                        supplements = rebuild.SupplementSignal;
                        subscribed = signals;
                        // Both owner and peer frames can arrive while the
                        // owner is still scanning. Neither hides the other.
                        if (stage == null)
                            handles = signals == null ? foreground : [.. foreground, .. signals];
                        else if (handoff != null && supplements != null)
                            handles = [.. foreground, stage, handoff, supplements, .. signals ?? []];
                        else if ((handoff ?? supplements) is { } frame)
                            handles = [.. foreground, stage, frame, .. signals ?? []];
                        else
                            handles = [.. foreground, stage, .. signals ?? []];
                    }
                    bool warm = repository.CanWarm;
                    int ready = WaitHandle.WaitAny(handles,
                        warm ? 0 : HealthIntervalMs);
                    if (ready == 1) break;
                    // A foreground exit can also release the queued worker.
                    // WaitAny already consumed the auto-reset notification.
                    bool drain = ready == 3 && foreground.Length == 4;
                    if (drain) samples!.Drain();
                    if (stage != null && (rebuild.Expired || stage.WaitOne(0) ||
                        handoff?.WaitOne(0) == true || supplements?.WaitOne(0) == true))
                    {
                        if (stop.WaitOne(0) || !Attached()) break;
                        rebuild.Advance(repository);
                        continue;
                    }
                    if (ready == 0) break;
                    if (drain) continue;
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
                command = (ServiceCommand)header.Code;
                bool batchProbe = IsBatchProbe(command);
                bool reading = command == ServiceCommand.RebuildRead;
                bool status = command == ServiceCommand.RebuildStatus;
                if (batchProbe || reading || status || command == ServiceCommand.Sample) deadline.CancelAfter(ProbeTimeoutMs);
                bool sameBuild = request.AsSpan(CacheHeader.Size).SequenceEqual(build);
                if (command == ServiceCommand.Sample)
                {
                    if (sameBuild && GetNamedPipeClientProcessId(pipe.SafePipeHandle, out int source) != 0 &&
                        ForegroundSamples.Decode(Read(pipe, header.Length, deadline.Token),
                            source, ClientSession(pipe)) is { } entry)
                        activity.Enqueue(entry);
                    continue;
                }
                bool prompt = false;
                CacheRequest? query = null;
                long expectedJob = 0;
                // Decline older previews before reading a job prefix the
                // sender may not have. Ordinary Begin still negotiates retirement.
                if (command is ServiceCommand.Begin or ServiceCommand.RebuildBegin ||
                    (reading || status && header.Length != 0) && sameBuild)
                {
                    int prefix = reading ? sizeof(long) : 0;
                    byte[] body = Read(pipe, prefix + header.Length, deadline.Token);
                    if (reading) expectedJob = ReadInt64LittleEndian(body);
                    var data = body.AsSpan(prefix);
                    prompt = CacheProtocol.TakePrompt(command, data);
                    query = CacheProtocol.Decode(data);
                    if (!reading && query.Kind == CacheKind.Listings) continue;
                }
                bool lfs = command is ServiceCommand.LfsClean or ServiceCommand.LfsLookup;
                // A helper from an older installation cannot start or
                // retire another daemon after an update.
                bool probe = lfs || batchProbe || status || command is ServiceCommand.Writer or ServiceCommand.Publish or
                    ServiceCommand.RebuildBegin or ServiceCommand.RebuildProgress or ServiceCommand.RebuildRead ||
                    query?.Kind == CacheKind.Lookup;
                if (command == ServiceCommand.Stop || !Attached() ||
                    !sameBuild && !probe && command != ServiceCommand.Stats)
                {
                    lifetime.Reason ??= command == ServiceCommand.Stop ? "stop" : "retire";
                    repository.Dispose();
                    Task.WaitAll(transfers.ToArray(), TimeSpan.FromSeconds(2));
                    var farewell = command == ServiceCommand.Stop
                        ? Packet.From(Result.Text("FastGit stopped.")) : Packet.Empty(Retire);
                    Send(pipe, farewell, batchProbe ? ProbeTimeoutMs : ExchangeTimeoutMs).GetAwaiter().GetResult();
                    return 0;
                }

                Packet reply;
                int pid = 0;
                active = sameBuild && !status && command != ServiceCommand.Stats;
                if (active && !probe)
                {
                    if (checkPreviousAt == long.MaxValue) checkPreviousAt = 0;
                    CheckPreviousService();
                }
                if (probe && !sameBuild)
                    reply = Packet.Empty(Declined);
                else if (query != null || lfs || batchProbe || status ||
                    command is ServiceCommand.Publish or ServiceCommand.RebuildProgress)
                {
                    // A client cannot claim another process's outstanding
                    // token. Both connections obtain their PID from Windows.
                    if (GetNamedPipeClientProcessId(pipe.SafePipeHandle, out pid) == 0 ||
                        pid <= 0) continue;
                    if (status)
                        reply = rebuild.Active && !rebuild.Expired && (query == null || query.Root == root)
                            ? Packet.Bypass(rebuild.Job) : Packet.Empty(Declined);
                    else if (lfs)
                    {
                        byte[] data = Read(pipe, header.Length, deadline.Token);
                        bool allowFill = command == ServiceCommand.LfsClean;
                        var result = !rebuild.Active && (allowFill || clean.HasEntries) && LfsClient(pid) &&
                            cleanVerification.Check(Environment.TickCount64)
                            ? clean.Exchange(root, rootId.Volume, pid, header.Token, data, allowFill) : null;
                        reply = result == null ? Packet.Empty(Declined) : Packet.From(Result.Ok(result));
                    }
                    else if (batchProbe)
                        reply = ReceiveBatchProbe(repository, pid, pipe, header, deadline.Token);
                    else if (reading && query != null)
                    {
                        if (TrackedHandoff.CanSupplement(query) &&
                            (SessionId == null || ClientSession(pipe) != SessionId))
                            query = query with { OtherSession = true };
                        var snapshot = query.Kind switch
                        {
                            CacheKind.Tracked when expectedJob == rebuild.ActiveId && pid != rebuild.Job.Owner =>
                                repository.BorrowProgress(pid, query),
                            CacheKind.Listings when expectedJob == 0 => repository.BorrowListings(pid, query),
                            _ => null
                        };
                        reply = Packet.From(query, snapshot, progress: true);
                    }
                    else if (query != null)
                    {
                        bool worker = command == ServiceCommand.RebuildBegin;
                        bool busy = rebuild.Active;
                        using var caller = usn.Reader(prompt ? pid : 0);
                        var data = query.Root == root ? repository.Begin(pid, query, worker) : null;
                        if (data?.Code == CacheHeader.Rebuilding)
                        {
                            var job = busy ? rebuild.Job : rebuild.Job with { Phase = ForegroundSamples.Phase.Trigger };
                            reply = data.Data.Length != 0 &&
                                CacheProtocol.ValidRecheck(query, data.Data, job, pid, rootId.Volume)
                                ? Packet.From(query, data with { Job = job }) : Packet.Bypass(job);
                        }
                        else reply = Packet.From(query, data);
                    }
                    else if ((rebuild.Active || command == ServiceCommand.RebuildProgress) && rebuild.Pid != pid)
                        continue; // An old publication predates the new baseline.
                    else
                    {
                        bool accepted = ReceivePublish(repository, pid, pipe, header, deadline.Token);
                        if (accepted && command == ServiceCommand.RebuildProgress &&
                            repository.TakeProgressHints(pid, header.Token) is { } progressHints)
                            reply = new(new(0, progressHints.Length), progressHints, []);
                        else
                            reply = !accepted && rebuild.Active && pid != rebuild.Pid ?
                                Packet.Bypass(rebuild.Job) : Packet.Empty(accepted ? 0 : Declined);
                    }
                    if (reply.Header.Code == CacheHeader.Rebuilding && query is { Kind: CacheKind.Tracked } &&
                        query.Handoff != default && (status || command == ServiceCommand.Begin))
                    {
                        int? session = ClientSession(pipe);
                        if (session == null || session != SessionId)
                        {
                            var transfer = session != null && SessionId != null && query.Version.Id.Volume == rootId.Volume
                                ? rebuild.OfferTransfer(pid, query, reply.Job) : default;
                            reply = reply with
                            {
                                Header = reply.Header with { Extra = SessionTransfer.Size },
                                Extra = transfer.Encode()
                            };
                        }
                    }
                }
                else if (command == ServiceCommand.Writer)
                {
                    if (GetNamedPipeClientProcessId(pipe.SafePipeHandle, out pid) == 0 ||
                        pid <= 0) continue;
                    reply = Packet.From(repository.WriterHints(CacheProtocol.DecodeWriter(
                        Read(pipe, header.Length, deadline.Token)), pid));
                }
                else
                {
                    if (command is ServiceCommand.Invalidate or ServiceCommand.Rebuild) clean.Clear();
                    string[] args = command switch
                    {
                        ServiceCommand.Start => ["start"],
                        ServiceCommand.Stats => ["stats", "--json"],
                        ServiceCommand.Doctor => ["doctor"],
                        ServiceCommand.DoctorJson => ["doctor", "--json"],
                        ServiceCommand.Invalidate => ["cache", "invalidate"],
                        ServiceCommand.Rebuild => ["cache", "rebuild"],
                        _ => throw new InvalidDataException("unknown service request.")
                    };
                    reply = Packet.From(repository.Execute(new Route(root, args)));
                }

                bool sent = SendReply(pipe, command, reply, transfers);
                pipe = null;
                if (!sent && query != null && reply.Header is { Code: 0, Hit: false })
                    repository.CancelFill(pid, reply.Header.Token);
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or
                InvalidDataException or ArgumentException or NotSupportedException)
            {
                // An invalid or incomplete frame is never retried.
            }
            finally
            {
                pipe?.Dispose();
                if (active) temporary?.Request(command, Environment.TickCount64);
                if (active && repository.IdleTimeoutMs > 0)
                    idleAt = Environment.TickCount64 + repository.IdleTimeoutMs;
            }
        }

        lifetime.Reason ??= stop.WaitOne(0) ? "stop" : "detached";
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

    // Only a complete checkpoint can affect the snapshot. A short read
    // leaves both the original observation and its final publish intact.
    internal static Packet ReceiveBatchProbe(Repository repository, int pid, Stream pipe,
        CacheHeader header, CancellationToken token)
    {
        var command = (ServiceCommand)header.Code;
        if (command == ServiceCommand.ListingCheckpoint)
            return Packet.Empty(repository.TryListingCheckpoint(pid, header.Token, Read(pipe, header.Length, token))
                ? 0 : Declined);
        if (command == ServiceCommand.TrackedCheckpoint)
            return Packet.Empty(repository.TryCheckpoint(pid, header.Token, Read(pipe, header.Length, token))
                ? 0 : Declined);
        return command == ServiceCommand.TrackedRefresh && repository.RefreshTracked(pid, header.Token) is { } bitmap
            ? new(new(0, bitmap.Length, Hit: true), bitmap, []) : Packet.Empty(Declined);
    }

    // A disconnected final publisher must not leave an unfinished ticket.
    // A truncated preview has applied nothing and needs no new observation.
    internal static bool ReceivePublish(Repository repository, int pid, Stream pipe,
        CacheHeader header, CancellationToken token)
    {
        bool progress = header.Code == (int)ServiceCommand.RebuildProgress;
        FillTiming timing;
        byte[] data, extra;
        try
        {
            timing = progress ? default : FillTiming.Read(Read(pipe, FillTiming.Size, token));
            data = Read(pipe, header.Length, token);
            extra = Read(pipe, header.Extra, token);
        }
        catch
        {
            if (!progress) repository.CancelFill(pid, header.Token);
            throw;
        }
        return repository.Publish(pid, header.Token, data, extra, timing, progress);
    }

    internal static bool SendReply(Stream pipe, ServiceCommand command, Packet reply, List<Task> transfers)
    {
        bool large = reply.Data.Length + reply.Extra.Length > 128 * 1024;
        bool probe = IsBatchProbe(command) || command == ServiceCommand.RebuildStatus ||
            command == ServiceCommand.RebuildRead && (!large || reply.Header.Sample);
        var send = Send(pipe, reply, probe ? ProbeTimeoutMs : ExchangeTimeoutMs);
        // A 128 KiB bitmap and its header already exceed the pipe buffer.
        // Neither a probe nor a worker hint needs the repository to finish.
        bool hint = command == ServiceCommand.RebuildProgress && reply.Data.Length != 0;
        if (!send.IsCompleted && (probe || hint || large))
        {
            transfers.Add(send);
            return true;
        }
        return send.GetAwaiter().GetResult();
    }

    private static async Task<bool> Send(Stream pipe, Packet reply, int timeoutMs)
    {
        using (pipe)
        using (var deadline = new CancellationTokenSource(timeoutMs))
        {
            byte[] header = new byte[CacheHeader.Size + (reply.Header.Tagged ? ForegroundSamples.Tag.Size : 0)];
            reply.Header.Write(header);
            if (reply.Header.Tagged) reply.Job.Write(header.AsSpan(CacheHeader.Size));
            try
            {
                await pipe.WriteAsync(header, deadline.Token);
                if (reply.Data.Length != 0)
                    await pipe.WriteAsync(reply.Data, deadline.Token);
                if (reply.Extra.Length != 0)
                    await pipe.WriteAsync(reply.Extra, deadline.Token);
                return true;
            }
            catch (Exception e) when (e is IOException or OperationCanceledException)
            {
                return false;
            }
        }
    }
}
