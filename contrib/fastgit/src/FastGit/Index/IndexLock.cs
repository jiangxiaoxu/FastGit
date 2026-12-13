using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace FastGit;

// 在前端等待, daemon 仍可服务只读请求. 进入 Git 子进程之后绝不重放命令.
internal static partial class IndexLock
{
    private const int ObservationMs = 1000;
    private const int PollMs = 100;

    public static Result? Before(Route route)
    {
        if (route.Operation == Operation.Self)
        {
            if (route.Args is not ["lock", "status" or "wait"]) return null;
            var path = Resolve(route.Root);
            if (path == null) return Result.Failure("cannot confirm this worktree's index path.");
            return route.Args[1] == "status"
                ? Result.Text($"{State(path)}: {path}.lock")
                : Wait(path, true);
        }

        if (!MayWrite(route) || Route.HasContextOverrides() ||
            Environment.GetEnvironmentVariable("FASTGIT_LOCK_TIMEOUT_MS") == "0")
            return null;
        string? root = FindLockedRoot(route.Root);
        if (root == null) return null;
        string? index = Resolve(root);
        return index == null ? null : Wait(index, false);
    }

    private static bool MayWrite(Route route)
    {
        var options = route.Args.TakeWhile(x => x != "--");
        if (options.Any(x => x is "-h" or "--help" or "--dry-run")) return false;
        return route.Command switch
        {
            "status" => route.OptionalLocks,
            "add" or "rm" or "mv" => !options.Contains("-n"),
            "apply" => options.Any(x => x is "--index" or "--cached" or "--3way" or "-3"),
            "stash" => route.Args is [] or ["push" or "pop" or "apply" or "save" or "branch", ..],
            "update-index" => !options.Any(x => x is "--show-index-version" or "--test-untracked-cache"),
            "restore" or "reset" or "commit" or "checkout" or "switch" or "read-tree"
                or "merge" or "rebase" or "cherry-pick" or "revert" or "pull" or "am" => true,
            _ => false
        };
    }

    // 无竞争时只做路径探测. 真正等待和备份前必须由 Git 确认当前工作树的 index.
    private static string? FindLockedRoot(string cwd)
    {
        for (DirectoryInfo? d = new(cwd); d != null; d = d.Parent)
        {
            string dotGit = Path.Combine(d.FullName, ".git");
            if (Directory.Exists(dotGit))
                return File.Exists(Path.Combine(dotGit, "index.lock")) ? d.FullName : null;
            if (!File.Exists(dotGit)) continue;
            string? line = File.ReadLines(dotGit).FirstOrDefault();
            if (line == null || !line.StartsWith("gitdir: ", StringComparison.Ordinal)) return null;
            string gitDir = Path.GetFullPath(line[8..], d.FullName);
            return File.Exists(Path.Combine(gitDir, "index.lock")) ? d.FullName : null;
        }
        return null;
    }

    private static string? Resolve(string root)
    {
        var git = new Git(root);
        var result = git.Read("rev-parse", "--path-format=absolute", "--show-toplevel", "--git-dir", "--git-path", "index");
        string[] paths = result.Utf8.TrimEnd('\n').Split('\n');
        if (result.Code != 0 || result.Error.Length > 0 || paths.Length != 3) return null;
        string path = Path.GetFullPath(paths[2]);
        if (!Path.GetFullPath(paths[0]).Equals(Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase) ||
            !path.Equals(Path.Combine(Path.GetFullPath(paths[1]), "index"), StringComparison.Ordinal)) return null;
        return path;
    }

    private readonly record struct Identity(ulong Volume, UInt128 FileId, long Size, DateTime Created, DateTime Modified);
    private readonly record struct Sample(Identity Lock, Stamp Index, Stamp Owner);

    private static string State(string index)
    {
        using var file = Open(index + ".lock", false, out bool missing);
        return missing ? "absent" : file.IsInvalid ? "occupied" : "unclaimed";
    }

	private const string WaitPrefix = @"Local\FastGit.index-wait.";

	private static Result? Wait(string index, bool explain)
	{
		// A native Git process may write as soon as this returns.
		// Reset even if another probe still holds the event open.
		using var marker = Git.InstallRoot == null ? null :
			new EventWaitHandle(false,
				EventResetMode.ManualReset,
				WaitPrefix + Environment.ProcessId);
		marker?.Set();
		try { return WaitForRelease(index, explain); }
		finally { marker?.Reset(); }
	}

    private static Result? WaitForRelease(string index, bool explain)
    {
        string path = index + ".lock";
        string owner = index + "~pid.lock";
        var timer = Stopwatch.StartNew();
        string? option = Environment.GetEnvironmentVariable("FASTGIT_LOCK_TIMEOUT_MS");
        if (!int.TryParse(option, out int timeout) || timeout < 0) timeout = Timeout.Infinite;
        string volume = Path.GetPathRoot(path)!;
        bool local = volume.Length == 3 && new DriveInfo(volume).DriveType == DriveType.Fixed;
        Sample? previous = null;
        long since = 0;
        string? backup = null;
        while (true)
        {
            Sample? sample = null;
            using (var file = Open(path, false, out bool missing))
            {
                if (missing)
                    return explain ? Result.Text(backup == null ? "ready" : $"recovered: {backup}") : null;
                if (local && !file.IsInvalid)
                    sample = new(Identify(file), Stamp.Read(index), Stamp.Read(owner));
            }
            long now = timer.ElapsedMilliseconds;
            if (timeout != Timeout.Infinite && now >= timeout)
                return Result.Failure($"timed out waiting for {path} after {now} ms. No command was run.", 75);
            if (sample != previous || sample == null)
            {
                previous = sample;
                since = now;
            }
            else if (now - since >= ObservationMs)
            {
                // Git 允许关掉句柄后再提交, 例如 commit -a 等待编辑器或 hook.
                // 探测活动进程时必须放开文件句柄, 以免阻碍合法写者完成 rename.
                if (!OwnerActive(owner) && NoForegroundGit() &&
                    (timeout == Timeout.Infinite || timer.ElapsedMilliseconds < timeout) &&
                    TryPreserve(index, sample.Value, out string? saved))
                {
                    backup = saved;
                    previous = null;
                    continue;
                }
                since = timer.ElapsedMilliseconds;
            }
            Thread.Sleep(timeout < 0 ? PollMs : (int)Math.Clamp(timeout - timer.ElapsedMilliseconds, 1, PollMs));
        }
    }

    private static bool OwnerActive(string path)
    {
        if (!File.Exists(path)) return false;
        try
        {
            if (new FileInfo(path).Length > 64) return true;
            string text = File.ReadAllText(path).TrimEnd('\r', '\n');
            if (!text.StartsWith("pid ", StringComparison.Ordinal) || !int.TryParse(text[4..], out int pid) || pid <= 0)
                return true;
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException) { return false; } // PID 不存在.
        catch (Exception e) when (e is IOException or Win32Exception or UnauthorizedAccessException) { return true; }
    }

	// Exclude only marked waiters and their own Git for Windows
	// launchers. CIM filters fsmonitor without returning command lines.
    private static bool NoForegroundGit()
    {
        var processes = Process.GetProcessesByName("git");
        foreach (var process in processes) process.Dispose();
        if (processes.Length == 0) return true;

        string shell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        var start = new ProcessStartInfo(shell) { UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true };
		Git.ApplyEnvironment(start);
		start.Environment["FASTGIT_LOCK_ROOT"] =
			Git.InstallRoot ?? string.Empty;
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-NonInteractive");
        start.ArgumentList.Add("-Command");
		start.ArgumentList.Add($$"""
			$ErrorActionPreference = 'Stop'
			$q = "SELECT ProcessId,ParentProcessId," +
			    "ExecutablePath FROM Win32_Process " +
			    "WHERE Name='git.exe' AND (" +
			    "CommandLine IS NULL OR NOT CommandLine " +
			    "LIKE 'git fsmonitor--daemon run --detach%')"
			$git = Get-CimInstance -OperationTimeoutSec 3 -Query $q
			$root = "$env:FASTGIT_LOCK_ROOT".TrimEnd('\')
			$clients = "$root\ucrt64\bin\git.exe",
			    "$root\ucrt64\libexec\git-core\git.exe"
			$launchers = "$root\cmd\git.exe", "$root\bin\git.exe"
			$parents = @()
			$wrappers = @()
			foreach ($p in $git) {
			    if (!$root) { exit 1 }
			    if ($p.ExecutablePath -in $launchers) {
			        $wrappers += $p.ProcessId
			        continue
			    }
			    if ($p.ExecutablePath -notin $clients) { exit 1 }
			    $name = '{{WaitPrefix}}' + $p.ProcessId
			    $marker = $null
			    $open = [Threading.EventWaitHandle]::
			        TryOpenExisting($name, [ref]$marker)
			    if (!$open) { exit 1 }
			    try { if (!$marker.WaitOne(0)) { exit 1 } }
			    finally { $marker.Dispose() }
			    $parents += $p.ParentProcessId
			}
			foreach ($id in $wrappers) {
			    if ($id -notin $parents) { exit 1 }
			}
			exit 0
			""");
        try
        {
            using var child = Process.Start(start)!;
            return child.WaitForExit(5000) && child.ExitCode == 0;
        }
        catch (Win32Exception) { return false; }
    }

    private static bool TryPreserve(string index, Sample baseline, out string? backup)
    {
        backup = null;
        string owner = index + "~pid.lock";
        using var file = Open(index + ".lock", true, out _);
        if (file.IsInvalid || Identify(file) != baseline.Lock ||
            Stamp.Read(index) != baseline.Index || Stamp.Read(owner) != baseline.Owner) return false;

        string destination = $"{index}.fastgit-stale-{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}.bak";
        if (baseline.Owner != default)
        {
            using var pid = Open(owner, true, out _);
            if (pid.IsInvalid || File.GetLastWriteTimeUtc(pid) != baseline.Owner.Modified ||
                RandomAccess.GetLength(pid) != baseline.Owner.Length) return false;
            RenameOpenFile(pid, destination + ".pid");
        }
        // 在同一独占句柄上改名, 不能误移动路径上刚被其它写者替换的新锁.
        RenameOpenFile(file, destination);
        backup = destination;
        return true;
    }

    private static SafeFileHandle Open(string path, bool exclusive, out bool missing)
    {
        const uint read = 0x80000000, delete = 0x10000;
        var file = CreateFileW(path, exclusive ? read | delete : read,
            exclusive ? FileShare.None : FileShare.Read | FileShare.Delete, 0, FileMode.Open, 0, 0);
        int error = Marshal.GetLastPInvokeError();
        missing = file.IsInvalid && error is 2 or 3;
        if (file.IsInvalid && !missing && error is not (32 or 33))
            throw new Win32Exception(error, $"cannot check {path}: {new Win32Exception(error).Message}");
        return file;
    }

    private static unsafe Identity Identify(SafeFileHandle file)
    {
        Span<byte> data = stackalloc byte[24]; // FILE_ID_INFO, 包含 ReFS 的 128 位文件 ID.
        fixed (byte* pointer = data)
            if (GetFileInformationByHandleEx(file, 18, pointer, data.Length) == 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
        return new(BitConverter.ToUInt64(data), System.Buffers.Binary.BinaryPrimitives.ReadUInt128LittleEndian(data[8..]), RandomAccess.GetLength(file),
            File.GetCreationTimeUtc(file), File.GetLastWriteTimeUtc(file));
    }

    internal static SafeFileHandle? TryCreate(string lockPath)
    {
        const uint write = 0x40000000, delete = 0x10000;
        var file = CreateFileW(lockPath, write | delete, FileShare.None, 0, FileMode.CreateNew, 0, 0);
        int error = Marshal.GetLastPInvokeError();
        if (!file.IsInvalid) return file;
        file.Dispose();
        if (error is 80 or 183 or 32 or 33) return null;
        throw new IOException($"cannot create {lockPath}", new Win32Exception(error));
    }

    internal static unsafe void Discard(SafeFileHandle file)
    {
        byte delete = 1; // FILE_DISPOSITION_INFO.DeleteFile
        if (SetFileInformationByHandle(file, 4, &delete, 1) == 0)
            throw new IOException("cannot discard the index lock", new Win32Exception(Marshal.GetLastPInvokeError()));
    }

    internal static unsafe void RenameOpenFile(SafeFileHandle file, string destination, bool replace = false)
    {
        // FILE_RENAME_INFO (x64). RootDirectory=NULL. 只有发布索引才允许覆盖目标.
        byte[] info = new byte[24 + Encoding.Unicode.GetByteCount(destination)];
        info[0] = replace ? (byte)1 : (byte)0;
        BitConverter.TryWriteBytes(info.AsSpan(16), Encoding.Unicode.GetBytes(destination, info.AsSpan(20)));
        fixed (byte* pointer = info)
            if (SetFileInformationByHandle(file, 3, pointer, info.Length) == 0)
                throw new IOException($"cannot rename lock to {destination}", new Win32Exception(Marshal.GetLastPInvokeError()));
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    private static partial SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        nint security, FileMode mode, int flags, nint template);
    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static unsafe partial int GetFileInformationByHandleEx(SafeFileHandle file, int type, byte* buffer, int size);
    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static unsafe partial int SetFileInformationByHandle(SafeFileHandle file, int type, byte* buffer, int size);
}
