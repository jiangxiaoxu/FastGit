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
    public static readonly string Executable = FindGit();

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
    public Result Worktree(params string[] args) => Read(["-c", "core.fsmonitor=false",
        "-c", "core.untrackedCache=false", "-c", "core.fscache=false", .. args]);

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
