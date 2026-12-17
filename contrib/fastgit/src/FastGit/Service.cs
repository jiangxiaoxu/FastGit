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
    internal const int ReplyLimit = 256 * 1024 * 1024;
    private const int DelegateToGit = -1;
    public const int WaitForIndex = -2;
    private const int Retire = -3;
    private const int HealthIntervalMs = 2000;
    private static readonly Version ImageVersion = typeof(Program).Assembly.GetName().Version!;

    // Two spellings of the same Windows path share the service. The file
    // ID keeps distinct worktrees in case-sensitive directories isolated.
    private static string Id(string root, FileIdentity identity) =>
        "fastgit-v2-" + Digest(
            Environment.UserDomainName + "\\" + Environment.UserName + "\0" +
            Git.InstallRoot + "\0" +
            Path.TrimEndingDirectorySeparator(root).ToUpperInvariant() +
            $"\0{identity.Volume:X16}{identity.Id:X32}");

    private static string Digest(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private enum InputKind { Strict, Display, Records }

    private static InputKind Inputs(Route route)
    {
        if (route.NamesOnly ||
            route.Diff is { Nul: true, Cached: false, Revision: not null })
            return InputKind.Records;
        if (route.Operation == Operation.Self &&
            route.Args is ["verify", ..] or ["index", "verify"])
            return InputKind.Records;
        if (route.Status == null) return InputKind.Strict;
        return route.Status.MachineReadable ? InputKind.Records : InputKind.Display;
    }

    private static string Context(InputKind kind = InputKind.Strict,
        string? missingBin = null)
    {
        // 外部 clean filter 可以依赖任意环境变量. 只比较本地摘要, 不传递或记录环境值.
        var environment = Git.CallerEnvironment;
        int aliasPrefix = Git.AliasPrefix(environment, Git.InstallRoot);
        bool useAppData = !environment.TryGetValue("XDG_CONFIG_HOME", out var xdg) ||
            string.IsNullOrEmpty(xdg);
        var keys = environment.Keys.Order(StringComparer.OrdinalIgnoreCase);
        var file = new FileInfo(Git.ServiceExecutable);
        // ZIP timestamps have only two-second precision. Check packaged
        // binary digests as well, even for same-size updates.
        var release = Git.InstallRoot == null ? "" :
            File.ReadAllText(Git.BuildFile);
        // An old private daemon image may start after the installation
        // has switched. Include the loaded image's version on both ends.
        string build = Digest($"{ImageVersion}\0{file.FullName}\0{file.Length}\0{file.LastWriteTimeUtc.Ticks}\0{release}");
        var git = new StringBuilder(Git.Executable);
        var all = new StringBuilder();
        foreach (var key in keys)
        {
            // 调用者每次都可能携带新的会话标识. Git 本身的输入与外部过滤器的环境分开核对.
            string name = key.ToUpperInvariant();
            // The daemon drops both variables at startup. Its read
            // commands set GIT_OPTIONAL_LOCKS=0. Other spellings can
            // still be observed by a custom filter.
            if (name == "GIT_OPTIONAL_LOCKS" && environment[key] == "0") continue;
            // Keep the original inputs for external commands. The
            // normalized digest only applies to compatible local reads.
            all.Append('\0').Append(key).Append('=').Append(environment[key]);
            if (name is "GIT_OPTIONAL_LOCKS" or "FASTGIT_LOCK_TIMEOUT_MS") continue;
            if (aliasPrefix != 0 && name == "GIT_EXEC_PATH") continue;
            if (kind != InputKind.Strict &&
                Route.LocalReadSetting(name, environment[key]))
                continue;
            // Preserve the exact environment digest above for external
            // filters. Match only known equivalents in local Git reads.
            if (kind != InputKind.Strict &&
                name is "GIT_ATTR_NOSYSTEM" or "GIT_CONFIG_NOSYSTEM")
            {
                switch (environment[key]?.ToLowerInvariant())
                {
                    case "": case "0": case "no": case "false": case "off":
                        continue;
                    case "1": case "yes": case "true": case "on":
                        git.Append('\0').Append(name).Append("=1");
                        continue;
                }
            }
            if (kind != InputKind.Strict && name == "FASTGIT_LFS_COW" &&
                environment[key] is "" or "1") continue;
            // These change presentation in a terminal, not the bytes
            // of porcelain records or index and untracked path lists.
            if (kind == InputKind.Records &&
                (name.StartsWith("LC_", StringComparison.Ordinal) ||
                 name is "GIT_PAGER" or "LANG" or "LANGUAGE" or
                     "TERM" or "NO_COLOR" or "GIT_TERMINAL_PROMPT"))
                continue;
            // Keep the search order through the bundled tools. A client
            // invoking the real Git directly may put another helper
            // first. Only the trailing editor paths are immaterial.
            if (name == "PATH")
            {
                string path = (environment[key] ?? "")[aliasPrefix..];
                if (kind != InputKind.Strict && Git.HasBundledTools)
                {
                    // Standalone readers always enter the cmd launcher.
                    if (Git.InstallRoot == null) continue;
                    if (missingBin != null) path = path[(missingBin.Length + 1)..];
                    path = ToolSearchPath(path, Git.InstallRoot);
                }
                git.Append('\0').Append("PATH=").Append(path);
                continue;
            }
            if (name.StartsWith("GIT_", StringComparison.Ordinal) ||
                name.StartsWith("LC_", StringComparison.Ordinal) ||
                kind == InputKind.Display && name == "COLUMNS" ||
                useAppData && name == "APPDATA" ||
                name is "FASTGIT_LFS_COW" or
                    "HOME" or "USERPROFILE" or "HOMEDRIVE" or "HOMEPATH"
                    or "XDG_CONFIG_HOME" or "PATHEXT" or "SYSTEMROOT"
                    or "LANG" or "LANGUAGE" or "TERM" or "NO_COLOR")
                git.Append('\0').Append(name).Append('=')
                    .Append(environment[key]);
        }
        return build + Digest(git.ToString()) + Digest(all.ToString());
    }

    internal static string ToolSearchPath(string path, string root)
    {
        string bin = Path.Combine(root, "ucrt64", "bin");
        foreach (var range in path.AsSpan().Split(Path.PathSeparator))
        {
            string item = path[range].Trim('"').Replace('/', '\\');
            if (Path.TrimEndingDirectorySeparator(item).Equals(
                bin, StringComparison.OrdinalIgnoreCase))
                return path[..range.Start] + bin;
        }
        return path;
    }

    // setup_windows_environment() puts HOME\bin before the bundled
    // tools on a direct launch. Ignore only this exact, absent prefix.
    // A directory created later can start shadowing the bundled tools.
    private static string? MissingHomeBin()
    {
        var env = Git.CallerEnvironment;
        return Git.InstallRoot is { } root &&
            env.TryGetValue("HOME", out string? home) &&
            env.TryGetValue("PATH", out string? path)
            ? MissingHomeBin(home, path?[Git.AliasPrefix(env, root)..], root) : null;
    }

    internal static string? MissingHomeBin(string? home, string? path,
        string root)
    {
        if (home is not [_, ':', '\\' or '/', ..] || home.Contains(';') ||
            path == null || !path.StartsWith(home, StringComparison.Ordinal))
            return null;
        string user = home + @"\bin";
        string prefix = user + ";" + Path.Combine(root, "ucrt64", "bin") + ";";
        return path.StartsWith(prefix, StringComparison.Ordinal) &&
            Missing(user) ? user : null;
    }

    private static bool Missing(string path) =>
        GetFileAttributesW(path) == uint.MaxValue &&
        Marshal.GetLastPInvokeError() is 2 or 3;

    [LibraryImport("kernel32.dll", SetLastError = true,
        StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint GetFileAttributesW(string path);

    // Private probes never start a service or execute Git.
    private const string WriterRequest = "__writer_hints";
    private const string LookupRequest = "__index_lookup";
    private const int ProbeTimeoutMs = 50;

    public static string? WriterHints(string root, Span<byte> output)
    {
        // A cold, idle or unavailable service has no worktree baseline.
        // Only a complete reply can narrow Git's FSMonitor recheck.
        output.Clear();
        output[0] = (byte)'/';
        var paths = Probe(root, WriterRequest, output.Length, out var name);
        if (paths == null) return null;
        if (paths.Length == 0) output[0] = 0;
        else
        {
            if (paths[^1] != 0) return null;
            paths.CopyTo(output);
        }
        return name + ".published";
    }

    public static int LookupIndex(string root, string file, string path,
        int stage, Span<byte> oid)
    {
        string query = $"{LookupRequest}\0{file}\0{oid.Length}\0{stage}\0{path}";
        int length = sizeof(int) + oid.Length;
        byte[]? reply = Probe(root, query, length, out _);
        if (reply?.Length != length) return 0;
        int mode = BinaryPrimitives.ReadInt32LittleEndian(reply);
        if (mode is not (0x81a4 or 0x81ed or 0xa000 or 0xe000)) return 0;
        reply.AsSpan(sizeof(int)).CopyTo(oid);
        return mode;
    }

    private static byte[]? Probe(string root, string command, int limit,
        out string name)
    {
        name = "";
        if (FileIdentity.At(root) is not { } identity) return null;
        name = Id(root, identity);
        // On Windows even Connect(0) can wait on a busy pipe. Never
        // send a new private request to an older service that might
        // retire itself on the build mismatch.
        if (command == WriterRequest)
        {
            if (!Mutex.TryOpenExisting(name, out var running)) return null;
            running.Dispose();
        }
        else
        {
            if (!EventWaitHandle.TryOpenExisting(name + ".lookup1", out var marker))
                return null;
            marker.Dispose();
        }
        using var client = new NamedPipeClientStream(".", name,
            PipeDirection.InOut,
            PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
        byte[] body = Encoding.UTF8.GetBytes(
            string.Join('\0', Context(), "0", "0", command));
        if (body.Length > RequestLimit) return null;
        byte[] request = new byte[body.Length + 4];
        BinaryPrimitives.WriteInt32LittleEndian(request, body.Length);
        body.CopyTo(request, 4);
        // Connect once, sharing the same deadline with the exchange.
        using var deadline = new CancellationTokenSource(ProbeTimeoutMs);
        try { client.Connect(ProbeTimeoutMs); }
        catch (TimeoutException) { return null; }
        var token = deadline.Token;
        client.WriteAsync(request, token).AsTask().GetAwaiter().GetResult();
        byte[] header = new byte[12];
        client.ReadExactlyAsync(header, token).AsTask()
            .GetAwaiter().GetResult();
        int length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
        int code = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (code != 0 || (uint)length > limit ||
            BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(8)) != 0)
            return null;
        if (length == 0) return [];
        byte[] data = new byte[length];
        client.ReadExactlyAsync(data, token).AsTask().GetAwaiter().GetResult();
        return data;
    }

    public static int? Call(Route route, bool replaced = false)
    {
        bool stats = route.Operation == Operation.Self &&
            route.Args is ["stats" or "status", ..];
        int Stopped() => Program.Print(stats
            ? StatsDisplay.Stopped(route.Args.Contains("--json"))
            : Result.Text("FastGit is stopped."));

        if (FileIdentity.At(route.Root) is not { } rootId)
            return route.Passive ? Stopped() : null;
        var name = Id(route.Root, rootId);
        bool self = route.Operation == Operation.Self;
        var kind = Inputs(route);
        var display = kind == InputKind.Display
            ? StatusDisplay.Capture(Git.CallerEnvironment) : null;
        byte[] Request(StatusDisplay? settings)
        {
            var input = settings != null ? InputKind.Records : kind;
            string context = Context(input, input == InputKind.Strict ?
                null : MissingHomeBin());
            string output = (route.Terminal ? "1" : "0") + settings?.Key;
            string locks = route.FromSubdirectory ? "p" : route.OptionalLocks ? "1" : "0";
            // Keep the wire request readable by pre-update daemons. The
            // requesting client owns the choice of summary or full output.
            string[] args = stats ? [route.Args[0], "--json"] : route.Args;
            return Encoding.UTF8.GetBytes(string.Join('\0',
                [context, output, locks,
                 .. route.GlobalOptions, route.Command, .. args]));
        }
        byte[] request = Request(display);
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

        // An older service decodes the presentation key before checking
        // the build. Give it a request it can decline before execution.
        if (display?.RequiresExtendedTable == true)
        {
            if (!EventWaitHandle.TryOpenExisting(name + ".display2",
                out var marker))
                request = Request(null);
            marker?.Dispose();
        }
        using var server = stats || self && route.Args is ["stop"] ? ServerProcess(client) : null;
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
        if (stats && code == 0 && stderr == 0)
        {
            byte[] data = new byte[stdout];
            client.ReadExactly(data);
            return Program.Print(StatsDisplay.Format(route.Args, data, server));
        }
        if (stdout > 0) Transfer(client, Console.OpenStandardOutput(), stdout);
        if (stderr > 0) Transfer(client, Console.OpenStandardError(), stderr);
        if (!stats && server != null && !server.WaitForExit(5000))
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
        if (Route.ContextBlocker() != null ||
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
        using var displayTable = new EventWaitHandle(true,
            EventResetMode.ManualReset, name + ".display2");
        using var lookup = new EventWaitHandle(true,
            EventResetMode.ManualReset, name + ".lookup1");
        string context = Context();
        string? missingBin = MissingHomeBin();
        string statusContext = Context(InputKind.Display, missingBin);
        string recordContext = Context(InputKind.Records, missingBin);

        // Directory notifications cover children, not a move of the root.
        // Check identity without scanning the tree or keeping files open.
        bool Attached() => FileIdentity.At(marker) == gitId &&
            repository.IsAttached(rootId) &&
            (missingBin == null || Missing(missingBin));

        // 快照发布后不再改变返回的字节数组. 大型 ls-files 的慢读方不阻塞后续状态查询.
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
                    // No request is executing here. Check before accepting
                    // the next one, even when stats are polled continuously.
                    if (Environment.TickCount64 >= idleAt && !stop.WaitOne(0) &&
                        transfers.TrueForAll(t => t.IsCompleted))
                    {
                        transfers.Clear();
                        idleAt = long.MaxValue;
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
                    checkAt = Environment.TickCount64 + HealthIntervalMs;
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
                if (fields[1] is not ['0' or '1', ..]) continue;
                var route = Route.Parse([.. prefix, .. fields[3..]],
                    fields[1][0] == '1');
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
                    active = sameBuild && Attached();
                    Respond(pipe, active ? repository.WriterHints() : null);
                    continue;
                }
                if (fields is [_, "0", "0", LookupRequest, var file,
                    "20" or "32", [>= '0' and <= '3'], var path])
                {
                    active = fields[0] == context && Attached();
                    Respond(pipe, active ? repository.LookupIndex(file,
                        fields[5] == "20" ? 20 : 32, fields[6][0] - '0', path) : null);
                    continue;
                }
                if (!Attached() || (!route.Passive && !sameBuild))
                {
                    repository.Dispose();
                    Task.WaitAll(transfers.ToArray(), TimeSpan.FromSeconds(2));
                    Respond(pipe, new Result(Retire, [], []));
                    return 0;
                }
                if (fields[1].Length != 1)
                {
                    if (Inputs(route) != InputKind.Display ||
                        StatusDisplay.Decode(fields[1][1..]) is not { } style)
                        continue;
                    route = route with { Display = style };
                }
                string expected = route.Display != null
                    ? recordContext : Inputs(route) switch
                {
                    InputKind.Display => statusContext,
                    InputKind.Records => recordContext,
                    _ => context
                };
                bool sameGit = fields[0].AsSpan(64, 64)
                    .SequenceEqual(expected.AsSpan(64, 64));
                active = !route.Passive;
                if (!self)
                    // A clean filter or submodule can inspect GIT_PREFIX.
                    // Apply the existing cross-environment restrictions.
                    reply = repository.QueryWithActivity(route,
                        sameGit && route.Root == root,
                        fields[2] != "p" && fields[0] == expected, pipe);
                else if ((sameGit || route.Args is ["stats" or "status", ..]) &&
                    route.Root == root)
                    reply = repository.Execute(route, fields[0] == expected);
                else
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
