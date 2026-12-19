using System.Buffers;
using System.Diagnostics;
using System.Text;

namespace FastGit;

internal sealed record Result(int Code, byte[] Output, byte[] Error)
{
    public static Result Ok(byte[] bytes) => new(0, bytes, []);
    public static Result Text(string text, int code = 0) => new(code, Encoding.UTF8.GetBytes(text + "\n"), []);
    public static Result Failure(string reason, int code = 1) => new(code, [], Encoding.UTF8.GetBytes("fastgit: " + reason + "\n"));
    public string Utf8 => new UTF8Encoding(false, true).GetString(Output);
}

internal sealed class Git(string root)
{
    public static string? InstallRoot { get; set; }
    private static string? executable;
    public static string Executable => executable ??= InstallRoot == null
        ? FindGit() : Path.Combine(InstallRoot, "cmd", "git.exe");

    // The launcher and native client have already prepared HOME and PATH.
    private static string Reader => InstallRoot == null ? Executable :
        Path.Combine(InstallRoot, "ucrt64", "bin", "git.exe");

    public static string ServiceExecutable => Path.Combine(
        InstallRoot ?? throw new InvalidOperationException("No FastGit installation."),
        "ucrt64", "libexec", "fastgit", "fastgit-daemon.exe");
    public static string BuildFile =>
        Path.ChangeExtension(ServiceExecutable, ".build");

    // Recognize the distribution's launchers, Git, LFS and daemon.
    // Ordinary commands never probe for a service or change executables.
    internal static string? BundleRoot(string path)
    {
        path = path.Replace('/', '\\');
        foreach (string suffix in new[] { @"\ucrt64\libexec\git-core\git.exe",
            @"\ucrt64\bin\git.exe", @"\ucrt64\bin\git-lfs.exe", @"\cmd\git.exe", @"\bin\git.exe",
            @"\ucrt64\libexec\fastgit\fastgit-daemon.exe" })
        {
            if (!path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;
            string root = path[..^suffix.Length];
            return File.Exists(Path.Combine(root, @"cmd\git.exe")) &&
                File.Exists(Path.Combine(root, @"ucrt64\bin\fastgit-client.dll")) &&
                File.Exists(Path.Combine(root, @"ucrt64\libexec\fastgit\fastgit-daemon.exe")) &&
                File.Exists(Path.Combine(root, @"ucrt64\libexec\fastgit\fastgit-daemon.build"))
                ? root : null;
        }
        return null;
    }

    // Capture the caller before Git changes PATH and GIT_PREFIX during setup.
    private static Dictionary<string, string?>? invocation;
    public static IDictionary<string, string?> CallerEnvironment =>
        invocation ??= new(new ProcessStartInfo().Environment, StringComparer.OrdinalIgnoreCase);

    // A non-shell alias launches another Git after setup_path(). Only
    // accept this installation's own exec directory as an extra prefix.
    internal static int AliasPrefix(IDictionary<string, string?> env, string? root)
    {
        if (root == null || !env.TryGetValue("FASTGIT_BUILTIN_ALIAS", out var marker) ||
            marker != "1" || !env.TryGetValue("GIT_EXEC_PATH", out var exec) || exec == null ||
            !env.TryGetValue("PATH", out var path) || path == null ||
            !path.StartsWith(exec + ";", StringComparison.Ordinal) ||
            !exec.Replace('/', '\\').Equals(Path.Combine(root, "ucrt64", "libexec", "git-core"),
                StringComparison.OrdinalIgnoreCase)) return 0;
        return exec.Length + 1;
    }

    public static void ApplyEnvironment(ProcessStartInfo start)
    {
        if (invocation == null || InstallRoot == null) return;
        start.Environment.Clear();
        foreach (var item in invocation) start.Environment[item.Key] = item.Value;
    }

    private static string FindGit()
    {
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            var path = Path.Combine(dir.Trim('"'), "git.exe");
            if (Path.IsPathFullyQualified(path) && File.Exists(path)) return path;
        }
        throw new FileNotFoundException("git.exe was not found on PATH.");
    }

    // Inherit cwd, environment and all three streams without a shell.
    internal static ProcessStartInfo ForwardInfo(string executable, string[] args)
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = false };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        return start;
    }

    public static int Forward(string[] args)
    {
        using var process = Process.Start(ForwardInfo(Executable, args))!;
        process.WaitForExit();
        return process.ExitCode;
    }

    // Only explicit inspection and lock management use captured output.
    internal static readonly string[] DiskOptions = ["-c", "core.fsmonitor=false",
        "-c", "core.untrackedCache=false", "-c", "core.fscache=false"];

    public Result Read(params string[] args) => Query(args, bypass: true);
    public Result ReadWithCache(params string[] args) => Query(args, bypass: false);
    internal Result ReadIndex(Action<Stream> inspect) =>
        Query(["ls-files", "--stage", "-z"], bypass: true, inspect);

    private ProcessStartInfo ReadInfo(string[] args, bool bypass)
    {
        var start = new ProcessStartInfo(Reader)
        {
            UseShellExecute = false,
            WorkingDirectory = root,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        ApplyEnvironment(start);
        start.Environment.Remove("FASTGIT_BUILTIN_ALIAS");
        if (bypass) start.Environment["FASTGIT_BYPASS"] = "1";
        start.ArgumentList.Add("--no-optional-locks");
        start.ArgumentList.Add("--no-pager");
        foreach (var arg in args) start.ArgumentList.Add(arg);
        return start;
    }

    public int Snapshot(bool discard)
    {
        var start = ReadInfo(["status", "--porcelain=v2", "-z"], bypass: false);
        start.RedirectStandardOutput = discard;
        start.RedirectStandardError = false;
        using var process = Process.Start(start)!;
        process.StandardInput.Close();
        if (discard) process.StandardOutput.BaseStream.CopyTo(Stream.Null);
        process.WaitForExit();
        return process.ExitCode;
    }

    private Result Query(string[] args, bool bypass, Action<Stream>? inspect = null)
    {
        using var process = Process.Start(ReadInfo(args, bypass))!;
        process.StandardInput.Close();
        using var output = new MemoryStream();
        using var errors = new MemoryStream();
        var readErr = Capture(process.StandardError.BaseStream, errors, Service.ReplyLimit);
        bool complete = true;
        if (inspect == null)
            complete = Capture(process.StandardOutput.BaseStream, output, Service.ReplyLimit)
                .GetAwaiter().GetResult();
        else
        {
            // A large ls-files listing need not fit in a reply buffer.
            // Finish draining the pipe even after the first mismatch.
            using var stream = new BufferedStream(process.StandardOutput.BaseStream, 64 * 1024);
            inspect(stream);
            stream.CopyTo(Stream.Null);
        }
        process.WaitForExit();
        if (!readErr.GetAwaiter().GetResult() || !complete)
            throw new NotSupportedException("Git inspection output exceeds the reply limit.");
        return new(process.ExitCode, output.ToArray(), errors.ToArray());
    }

    // Keep draining both pipes even if the inspection output is too big.
    internal static async Task<bool> Capture(Stream source, MemoryStream target, int limit)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            int count;
            while ((count = await source.ReadAsync(buffer)) != 0)
            {
                if (count > limit - target.Length)
                {
                    await source.CopyToAsync(Stream.Null);
                    return false;
                }
                target.Write(buffer, 0, count);
            }
            return true;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }
}
