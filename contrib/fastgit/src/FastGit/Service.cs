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
    private const int NewBuild = -3;

    private static string Id(string root) => "fastgit-v2-" + Digest(
        Environment.UserDomainName + "\\" + Environment.UserName + "\0" +
        Git.InstallRoot + "\0" + Path.TrimEndingDirectorySeparator(root));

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
            File.ReadAllText(Path.Combine(Git.InstallRoot, "cmd", "fastgit.build"));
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

    public static int? Call(Route route, bool replaced = false)
    {
        var name = Id(route.Root);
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
                    if (route.Passive)
                        return Program.Print(Result.Text(route.Args.Contains("--json") ? "{\"running\":false}" : "FastGit is stopped."));
                    if (!Start(route.Root)) return null;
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
        if (code == NewBuild)
        {
            // The previous build declined this request before executing it.
            // Wait for it to release the worktree before starting our copy.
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

    [LibraryImport("kernel32.dll")]
    private static partial nint GetStdHandle(int id);

    [LibraryImport("kernel32.dll")]
    private static partial int SetHandleInformation(nint handle, int mask, int flags);

    [LibraryImport("kernel32.dll")]
    private static partial int GetHandleInformation(nint handle, out int flags);

    private static bool Start(string root)
    {
        // PowerShell/Node 管道的原句柄也可能标为可继承. 仅重定向子进程的三个标准流
        // 仍会让它持有调用方管道的副本, 令父进程在 CLI 已退出后收不到 EOF.
        List<nint> restore = [];
        try
        {
            for (int id = -10; id >= -12; id--)
            {
                var handle = GetStdHandle(id);
                if (GetHandleInformation(handle, out int flags) != 0 && (flags & 1) != 0)
                {
                    if (SetHandleInformation(handle, 1, 0) == 0) return false;
                    restore.Add(handle);
                }
            }
            return Spawn(root);
        }
        finally
        {
            foreach (var handle in restore) SetHandleInformation(handle, 1, 1);
        }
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
        string path = Path.Combine(dir, "fastgit.exe");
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

    private static bool Spawn(string root)
    {
        var start = new ProcessStartInfo(ServiceImage())
        {
            WorkingDirectory = Environment.SystemDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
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
        using var process = Process.Start(start);
        return process is not null;
    }

    public static int Run(string root)
    {
        if (!Route.IsRoot(root) || Route.HasContextOverrides()) return 1;
        string name = Id(root);
        using var mutex = new Mutex(true, name, out bool created);
        if (!created) return 0;

        using var repository = new Repository(root);
        string context = Context();
        // 快照发布后不再改变返回的字节数组. 大型 ls-files 的慢读方不阻塞后续状态查询.
        List<Task> transfers = [];
        while (true)
        {
            transfers.RemoveAll(t => t.IsCompleted);
            if (transfers.Count == 8)
            {
                Task.WaitAny(transfers.ToArray());
                continue;
            }
            var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 9, PipeTransmissionMode.Byte,
                PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous, 4096, 128 * 1024);
            try
            {
                // 空闲时只等待连接. 客户端连上后才限制请求读取时间, 防止半包占用服务.
                pipe.WaitForConnection();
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
                if (!route.Passive && !fields[0].AsSpan(0, 64).SequenceEqual(context.AsSpan(0, 64)))
                {
                    repository.Dispose();
                    Task.WaitAll(transfers.ToArray(), TimeSpan.FromSeconds(2));
                    Respond(pipe, new Result(NewBuild, [], []));
                    return 0;
                }
                bool sameGit = fields[0].AsSpan(64, 64).SequenceEqual(context.AsSpan(64, 64));
                if ((sameGit || self && route.Args is ["stats" or "status", ..]) && route.Root == root)
                    reply = repository.Execute(route, fields[0] == context);
                else if (self)
                    reply = Result.Failure("daemon environment or build changed. Run 'fastgit self restart'.");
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
