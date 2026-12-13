using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Runtime.InteropServices;

namespace FastGit;

// 每个用户的每个 worktree 一个顺序消费者. Git 写命令不会在传输失败后自动重放.
internal static partial class Service
{
    private const int RequestLimit = 256 * 1024;
    private const int ReplyLimit = 256 * 1024 * 1024;
    private const int DelegateToGit = -1;
    public const int WaitForIndex = -2;
    private const int Retire = -3;
    private const int HealthIntervalMs = 2000;

    // Two spellings of the same Windows path share the service. The file
    // ID keeps distinct worktrees in case-sensitive directories isolated.
    private static string Id(string root, FileIdentity identity) =>
        "fastgit-v2-" + Digest(
            Environment.UserDomainName + "\\" + Environment.UserName + "\0" +
            Git.InstallRoot + "\0" +
            Path.TrimEndingDirectorySeparator(root).ToUpperInvariant() +
            $"\0{identity.Volume:X16}{identity.Id:X32}");

    private static string Digest(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    // 缓存不能跨配置来源, 语言和不同可执行程序复用.
    private static string Context()
    {
        // 外部 clean filter 可以依赖任意环境变量. 只比较本地摘要, 不传递或记录环境值.
        var environment = Git.CallerEnvironment;
        var keys = environment.Keys.Cast<string>().Where(x => !x.Equals("GIT_OPTIONAL_LOCKS",
            StringComparison.OrdinalIgnoreCase) && !x.Equals("FASTGIT_LOCK_TIMEOUT_MS", StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.Ordinal);
        var file = new FileInfo(Git.ServiceExecutable);
        // ZIP timestamps have only two-second precision. Check the three
        // packaged binary digests as well, even for same-size updates.
        var release = Git.InstallRoot == null ? "" :
            File.ReadAllText(Git.BuildFile);
        string build = Digest($"{file.FullName}\0{file.Length}\0{file.LastWriteTimeUtc.Ticks}\0{release}");
        var git = new StringBuilder(Git.Executable);
        var all = new StringBuilder();
        foreach (var key in keys)
        {
            // 调用者每次都可能携带新的会话标识. Git 本身的输入与外部过滤器的环境分开核对.
            string name = key.ToUpperInvariant();
            if (name.StartsWith("GIT_", StringComparison.Ordinal) || name.StartsWith("LC_", StringComparison.Ordinal)
                || name is "HOME" or "USERPROFILE" or "HOMEDRIVE" or "HOMEPATH" or "XDG_CONFIG_HOME"
                    or "PATH" or "PATHEXT" or "SYSTEMROOT" or "LANG" or "LANGUAGE" or "TERM" or "NO_COLOR")
                git.Append('\0').Append(name).Append('=').Append(environment[key]);
            all.Append('\0').Append(key).Append('=').Append(environment[key]);
        }
        return build + Digest(git.ToString()) + Digest(all.ToString());
    }

    // This private request neither starts a service nor executes Git.
    // A positive reply also identifies the event for the published index.
    private const string WriterRequest = "__writer_hints";
    private const int WriterTimeoutMs = 50;

    public static string? WriterHints(string root, Span<byte> output)
    {
        if (FileIdentity.At(root) is not { } identity) return null;
        string name = Id(root, identity);
	// On Windows even Connect(0) can wait on a busy pipe. Check
	// presence first so there is no wait on a cold worktree.
	if (!Mutex.TryOpenExisting(name, out var running)) return null;
	running.Dispose();
        using var client = new NamedPipeClientStream(".", name,
            PipeDirection.InOut,
            PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
        // If a live service times out while prefetching a large index,
        // force a native check instead of trusting a stale FSMN bitmap.
        output[0] = (byte)'/';
        output[1] = 0;
        byte[] body = Encoding.UTF8.GetBytes(
            string.Join('\0', Context(), "0", "0", WriterRequest));
        byte[] request = new byte[body.Length + 4];
        BinaryPrimitives.WriteInt32LittleEndian(request, body.Length);
        body.CopyTo(request, 4);
	// Connect once, sharing the same deadline with the exchange.
	using var deadline = new CancellationTokenSource(WriterTimeoutMs);
	try { client.Connect(WriterTimeoutMs); }
	catch (TimeoutException) { return null; }
        var token = deadline.Token;
        client.WriteAsync(request, token).AsTask().GetAwaiter().GetResult();
        byte[] header = new byte[12];
        client.ReadExactlyAsync(header, token).AsTask()
            .GetAwaiter().GetResult();
        int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
        int code = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (code == DelegateToGit) output[0] = 0;
        if (code != 0 || (uint)length > output.Length) return null;
        if (length == 0) output[0] = 0;
        else
        {
            byte[] paths = new byte[length];
            client.ReadExactlyAsync(paths, token).AsTask()
                .GetAwaiter().GetResult();
            if (paths[^1] != 0) return null;
            paths.CopyTo(output);
        }
        return name + ".published";
    }

    public static int? Call(Route route, bool replaced = false)
    {
        int Stopped() => Program.Print(Result.Text(
            route.Args.Contains("--json") ? "{\"running\":false}" :
                "FastGit is stopped."));

        if (FileIdentity.At(route.Root) is not { } rootId)
            return route.Passive ? Stopped() : null;
        var name = Id(route.Root, rootId);
        bool self = route.Operation == Operation.Self;
        byte[] request = Encoding.UTF8.GetBytes(string.Join('\0', [Context(), route.Terminal ? "1" : "0",
            route.OptionalLocks ? "1" : "0", .. route.Config, route.Command, .. route.Args]));
        if (request.Length > RequestLimit) return null;

        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.CurrentUserOnly);
        try
        {
            try { client.Connect(0); }
            catch (TimeoutException)
            {
                bool running = Mutex.TryOpenExisting(name, out var presence);
                presence?.Dispose();
                if (!running)
                {
                    if (route.Passive) return Stopped();
                    string marker = Path.Combine(route.Root, ".git");
                    if (FileIdentity.At(marker) == null || !Start(route.Root))
                        return null;
                }
                client.Connect(running ? 60000 : 7000);
            }
        }
        catch (Exception e) when (!self && e is IOException or UnauthorizedAccessException or
            System.ComponentModel.Win32Exception or TimeoutException)
        {
            // 尚未提交请求, 后台服务不可用时可以安全地直接执行 Git.
            return null;
        }

        using var stopping = self && route.Args is ["stop"] ? ServerProcess(client) : null;
        Span<byte> header = stackalloc byte[12];
        BinaryPrimitives.WriteInt32LittleEndian(header, request.Length);
        client.Write(header[..4]);
        client.Write(request);
        client.ReadExactly(header);
        int code = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (code == DelegateToGit) return null;
        if (code == Retire)
        {
            // The build or directory changed. The server declined the
            // request before executing it. Wait for the old pipe to close.
            if (replaced) return null;
            using var retiring = ServerProcess(client);
            if (retiring != null && !retiring.WaitForExit(5000)) return null;
            return Call(route, true);
        }
        if (code == WaitForIndex && Environment.GetEnvironmentVariable("FASTGIT_LOCK_TIMEOUT_MS") == "0")
            return null;
        int stdout = BinaryPrimitives.ReadInt32LittleEndian(header[4..]);
        int stderr = BinaryPrimitives.ReadInt32LittleEndian(header[8..]);
        if ((uint)stdout > ReplyLimit || (uint)stderr > ReplyLimit)
            throw new InvalidDataException("invalid response length.");
        if (stdout > 0) Transfer(client, Console.OpenStandardOutput(), stdout);
        if (stderr > 0) Transfer(client, Console.OpenStandardError(), stderr);
        if (stopping != null && !stopping.WaitForExit(5000))
            throw new TimeoutException("service has not stopped yet.");
        return code;
    }

    private static void Transfer(Stream source, Stream destination, int length)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(Math.Min(length, 128 * 1024));
        try
        {
            while (length != 0)
            {
                int n = source.Read(buffer, 0, Math.Min(length, buffer.Length));
                if (n == 0) throw new EndOfStreamException();
                destination.Write(buffer, 0, n);
                length -= n;
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    [LibraryImport("kernel32.dll")]
    private static partial int GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle handle, out int pid);

    private static Process? ServerProcess(NamedPipeClientStream pipe)
    {
        if (GetNamedPipeServerProcessId(pipe.SafePipeHandle, out int pid) == 0) return null;
        try { return Process.GetProcessById(pid); }
        catch (ArgumentException) { return null; } // The server already exited.
    }

    // A live Windows image cannot be overwritten. Start a content-addressed
    // private copy so unzipping an update never needs to stop idle sessions.
    private static string ServiceImage()
    {
        if (Git.InstallRoot == null) return Git.ServiceExecutable;
        byte[] bytes = File.ReadAllBytes(Git.ServiceExecutable);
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

    private static bool Start(string root)
    {
        var start = new ProcessStartInfo(ServiceImage())
        {
            WorkingDirectory = Environment.SystemDirectory
        };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Environment.GetCommandLineArgs()[0]);
        start.ArgumentList.Add("self");
        start.ArgumentList.Add("__serve");
        start.ArgumentList.Add(root);
        if (Git.InstallRoot != null) start.ArgumentList.Add(Git.InstallRoot);
        Git.ApplyEnvironment(start);
        start.Environment.Remove("GIT_OPTIONAL_LOCKS");
        start.Environment.Remove("FASTGIT_LOCK_TIMEOUT_MS");
        return DaemonProcess.Start(start);
    }

    public static int Run(string root)
    {
        string marker = Path.Combine(root, ".git");
        if (Route.HasContextOverrides() ||
            FileIdentity.At(root) is not { } rootId ||
            FileIdentity.At(marker) is not { } gitId) return 1;
        string name = Id(root, rootId);
        using var mutex = new Mutex(true, name, out bool created);
        if (!created) return 0;

        using var repository = new Repository(root);
        using var stop = new EventWaitHandle(false,
            EventResetMode.ManualReset, StopEventName());
        using var published = new EventWaitHandle(false,
            EventResetMode.AutoReset, name + ".published");
        string context = Context();

        // Directory notifications cover children, not a move of the root.
        // Check identity without scanning the tree or keeping files open.
        bool Attached() => FileIdentity.At(marker) == gitId &&
            repository.IsAttached(rootId);

        // 快照发布后不再改变返回的字节数组. 大型 ls-files 的慢读方不阻塞后续状态查询.
        List<Task> transfers = [];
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
            try
            {
                var connected = pipe.WaitForConnectionAsync();
                WaitHandle[] handles =
                    [((IAsyncResult)connected).AsyncWaitHandle,
                     stop, published];
                while (true)
                {
                    int ready = WaitHandle.WaitAny(handles, HealthIntervalMs);
                    if (ready == 0 || ready == 1 || !Attached()) break;
                    if (ready == 2) repository.Prefetch();
                }
                if (!connected.IsCompleted) break;
                connected.GetAwaiter().GetResult();
                connected.Dispose();
                using var readTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var head = new byte[4];
                pipe.ReadExactlyAsync(head, readTimeout.Token).AsTask().GetAwaiter().GetResult();
                int length = BinaryPrimitives.ReadInt32LittleEndian(head);
                if (length is < 1 or > RequestLimit) continue;
                byte[] request = new byte[length];
                pipe.ReadExactlyAsync(request, readTimeout.Token).AsTask().GetAwaiter().GetResult();
                string[] fields = Encoding.UTF8.GetString(request).Split('\0');
                if (fields.Length < 4) continue;
                string[] prefix = fields[2] == "1" ? ["-C", root] : ["--no-optional-locks", "-C", root];
                var route = Route.Parse([.. prefix, .. fields[3..]], fields[1] == "1");
                bool self = route.Operation == Operation.Self;
                if (self && route.Args is ["stop"])
                {
                    repository.Dispose();
                    Task.WaitAll(transfers.ToArray(), TimeSpan.FromSeconds(2));
                    Respond(pipe, Result.Text("FastGit stopped."));
                    return 0;
                }

                Result? reply = null;
                if (fields[0].Length != context.Length) continue;
                bool sameBuild = fields[0].AsSpan(0, 64)
                    .SequenceEqual(context.AsSpan(0, 64));
                if (fields is [_, "0", "0", WriterRequest])
                {
                    // Writer probes never reuse a read result or run
                    // Git. The same build, root and index suffice even
                    // with a command-specific identity or editor.
                    Respond(pipe, sameBuild && Attached()
                        ? repository.WriterHints() : null);
                    continue;
                }
                if (!Attached() || (!route.Passive && !sameBuild))
                {
                    repository.Dispose();
                    Task.WaitAll(transfers.ToArray(), TimeSpan.FromSeconds(2));
                    Respond(pipe, new Result(Retire, [], []));
                    return 0;
                }
                bool sameGit = fields[0].AsSpan(64, 64).SequenceEqual(context.AsSpan(64, 64));
                if ((sameGit || self && route.Args is ["stats" or "status", ..]) && route.Root == root)
                    reply = repository.Execute(route, fields[0] == context);
                else if (self)
                    reply = Result.Failure("daemon environment changed. " +
                        $"Run '{Help.Command} restart'.");
                if (reply is { Output.Length: > 128 * 1024 })
                {
                    var stream = pipe;
                    transfers.Add(Task.Run(() =>
                    {
                        using (stream)
                        {
                            try { Respond(stream, reply); }
                            catch (IOException) { } // 调用方中止读取.
                        }
                    }));
                    pipe = null;
                }
                else Respond(pipe, reply);
            }
            catch (Exception e) when (e is IOException or OperationCanceledException)
            {
                // 调用方取消或提前关闭管道. 已经执行的请求不能重试.
            }
            finally { pipe?.Dispose(); }
        }

        repository.Dispose();
        Task.WaitAll(transfers.ToArray(), TimeSpan.FromSeconds(2));
        return 0;
    }

    // Setup can request a graceful stop without opening a repository or
    // executing files from a previous installation. Match setup/Processes.iss.
    private static string? StopEventName()
    {
        if (Git.InstallRoot == null) return null;
        string path = Path.TrimEndingDirectorySeparator(Git.InstallRoot);
        byte[] bytes = Encoding.Unicode.GetBytes(path.ToUpperInvariant());
        string id = Convert.ToHexString(SHA256.HashData(bytes));
        return $@"Global\FastGit.stop.{id}.{Environment.ProcessId}";
    }

    private static void Respond(Stream pipe, Result? result)
    {
        Span<byte> header = stackalloc byte[12];
        if (result is { Output.Length: > ReplyLimit } or { Error.Length: > ReplyLimit })
            result = Result.Failure("response too large. Use a narrower query.");
        BinaryPrimitives.WriteInt32LittleEndian(header, result?.Code ?? DelegateToGit);
        BinaryPrimitives.WriteInt32LittleEndian(header[4..], result?.Output.Length ?? 0);
        BinaryPrimitives.WriteInt32LittleEndian(header[8..], result?.Error.Length ?? 0);
        pipe.Write(header);
        if (result is null) return;
        // 数组重载直接传递已有缓冲区. Span 重载在异步管道上可能租借整份大型清单的副本.
        if (result.Output.Length != 0) pipe.Write(result.Output, 0, result.Output.Length);
        if (result.Error.Length != 0) pipe.Write(result.Error, 0, result.Error.Length);
    }
}
