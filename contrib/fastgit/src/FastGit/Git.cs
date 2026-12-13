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
    public long Calls { get; private set; }
    public double CpuSeconds { get; private set; }
    public static string? InstallRoot { get; set; }
    private static string? executable;
    public static string Executable => executable ??= InstallRoot == null
        ? FindGit() : Path.Combine(InstallRoot, "cmd", "git.exe");
    public static string ServiceExecutable => InstallRoot == null
        ? Environment.ProcessPath!
        : Path.Combine(InstallRoot, "ucrt64", "libexec", "fastgit",
            "fastgit-daemon.exe");
    public static string BuildFile =>
        Path.ChangeExtension(ServiceExecutable, ".build");

    // Git mutates PATH and sets GIT_PREFIX while setting up a builtin. Keep the
    // caller's view for the daemon, even when the builtin itself must fall back.
    private static Dictionary<string, string?>? invocation;
    public static IDictionary<string, string?> CallerEnvironment =>
        invocation ??= new(new ProcessStartInfo().Environment, StringComparer.OrdinalIgnoreCase);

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

    public static int Forward(string[] args)
    {
        // 继承所有标准句柄, 不转码, 不经过 shell, 不改变调用者的工作目录和环境.
        var start = new ProcessStartInfo(Executable) { UseShellExecute = false };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        process.WaitForExit();
        return process.ExitCode;
    }

    public Result Read(params string[] args) => Query(null, args);

    // FSMonitor 的有效位可能掩盖真实删除. 新基线, 局部核对和最终检查使用同一套磁盘语义.
    // 仅覆盖此次只读子进程, 不改仓库配置或磁盘 index.
    internal static readonly string[] DiskOptions = ["-c", "core.fsmonitor=false",
        "-c", "core.untrackedCache=false", "-c", "core.fscache=false"];
    public Result Worktree(params string[] args) => Read([.. DiskOptions, .. args]);

    public Result Query(byte[]? input, params string[] args)
    {
        var start = new ProcessStartInfo(Executable)
        {
            UseShellExecute = false,
            WorkingDirectory = root,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        ApplyEnvironment(start);
        // Internal queries must use Git's own implementation, including in
        // hooks and filters that start Git below this process.
        start.Environment["FASTGIT_BYPASS"] = "1";
        start.ArgumentList.Add("--no-optional-locks");
        foreach (var arg in args) start.ArgumentList.Add(arg);
        Calls++;
        using var process = Process.Start(start)!;
        using var output = new MemoryStream();
        using var errors = new MemoryStream();
        var readOut = process.StandardOutput.BaseStream.CopyToAsync(output);
        var readErr = process.StandardError.BaseStream.CopyToAsync(errors);
        try
        {
            if (input is not null) process.StandardInput.BaseStream.Write(input);
        }
        finally
        {
            process.StandardInput.Close();
        }
        process.WaitForExit();
        Task.WhenAll(readOut, readErr).GetAwaiter().GetResult();
        CpuSeconds += process.TotalProcessorTime.TotalSeconds;
        return new(process.ExitCode, output.ToArray(), errors.ToArray());
    }
}
