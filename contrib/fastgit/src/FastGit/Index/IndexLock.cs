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

    // A single native command can lose the race between our last probe
    // and its first O_EXCL. Keep the wait budget across those attempts.
    internal sealed class NativeIndex(string path)
    {
        internal readonly Stopwatch Elapsed = new();
        internal bool Observed;
        private bool mayRetry, missed;

        internal Result? Check(string command)
        {
            mayRetry = command is "add" or "stage" or "rm" or "mv";
            return File.Exists(path + ".lock") ? Wait(path, false, this) : null;
        }

        internal int Retry(string actual)
        {
            if (!mayRetry || path != actual) return -1;
            Observed = false;
            if (Wait(path, false, this) is { } failure)
                return Program.Print(failure);
            // A racing writer can finish before the first probe. Do not
            // spin if Git repeatedly reports a lock we cannot observe.
            if (missed && !Observed) return -1;
            missed = !Observed;
            return 0;
        }
    }

    public static Result? Before(Route route, NativeIndex? nativeIndex = null)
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

        bool writer = route.Operation == Operation.Forward;
        if (!MayWrite(route) || Route.ContextBlocker(writer) != null ||
            Environment.GetEnvironmentVariable("FASTGIT_LOCK_TIMEOUT_MS") == "0")
            return null;
        if (nativeIndex != null) return nativeIndex.Check(route.Command);
        // Do not walk above a caller's repository discovery boundary.
        var env = Git.CallerEnvironment;
        if ((env.ContainsKey("GIT_CEILING_DIRECTORIES") ||
             env.ContainsKey("GIT_DISCOVERY_ACROSS_FILESYSTEM")) &&
            !Route.IsRoot(route.Root))
            return null;
        string? root = FindLockedRoot(route.Root);
        if (root == null) return null;
        string? index = Resolve(root);
        return index == null ? null : Wait(index, false);
    }

    internal static bool MayWrite(Route route)
    {
        var options = route.Args.TakeWhile(x => x != "--");
        if (options.Any(x => x is "-h" or "--help" or "--dry-run")) return false;
        return route.Command switch
        {
            "status" => route.OptionalLocks,
            "add" or "stage" or "rm" or "mv" => !options.Contains("-n"),
            "apply" => options.Any(x => x is "--index" or "--cached" or "--3way" or "-3"),
            // With options and no subcommand Git assumes "stash push".
            "stash" => route.Args is [] or
                ["push" or "pop" or "apply" or "save" or "branch", ..] ||
                route.Args[0].StartsWith('-'),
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
            if (!Directory.Exists(dotGit) && !File.Exists(dotGit)) continue;
            var path = DefaultIndex(d.FullName);
            return path != null && File.Exists(path + ".lock")
                ? d.FullName : null;
        }
        return null;
    }

    internal static string? DefaultIndex(string root)
    {
        string marker = Path.Combine(root, ".git");
        if (Directory.Exists(marker)) return Path.Combine(marker, "index");
        if (!File.Exists(marker)) return null;
        string? line = File.ReadLines(marker).FirstOrDefault();
        if (line == null || !line.StartsWith("gitdir: ",
            StringComparison.Ordinal)) return null;
        return Path.Combine(Path.GetFullPath(line[8..], root), "index");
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

    private readonly record struct Identity(FileIdentity File, long Size,
        DateTime Created, DateTime Modified);
    private readonly record struct Sample(Identity Lock, Stamp Index, Stamp Owner);

    private static string State(string index)
    {
        using var file = Open(index + ".lock", false, out bool missing);
        return missing ? "absent" : file.IsInvalid ? "occupied" : "unclaimed";
    }

	private const string WaitPrefix = @"Local\FastGit.index-wait.";

	private static Result? Wait(string index, bool explain, NativeIndex? target = null)
	{
		// A native Git process may write as soon as this returns.
		// Reset even if another probe still holds the event open.
		using var marker = Git.InstallRoot == null ? null :
			new EventWaitHandle(false,
				EventResetMode.ManualReset,
				WaitPrefix + Environment.ProcessId);
		var timer = target?.Elapsed ?? new Stopwatch();
		timer.Start();
		try { return WaitForRelease(index, explain, marker, timer, target); }
		finally
		{
			timer.Stop();
			marker?.Reset();
		}
	}

    private static Result? WaitForRelease(string index, bool explain,
        EventWaitHandle? marker, Stopwatch timer, NativeIndex? target)
    {
        string path = index + ".lock";
        string owner = index + "~pid.lock";
        string? option = Environment.GetEnvironmentVariable("FASTGIT_LOCK_TIMEOUT_MS");
        if (!int.TryParse(option, out int timeout) || timeout < 0) timeout = Timeout.Infinite;
        string volume = Path.GetPathRoot(path)!;
        bool local = volume.Length == 3 && new DriveInfo(volume).DriveType == DriveType.Fixed;
        Sample? previous = null;
        string possibleOwners = "";
        long since = 0;
        string? backup = null;
        Result TimedOut() => Result.Failure(
            $"timed out waiting for {path} after {timer.ElapsedMilliseconds} ms. No index changes were made.", 75);
        while (true)
        {
            Sample? sample = null;
            using (var file = Open(path, false, out bool missing))
            {
                if (target != null && timeout > 0 && timer.ElapsedMilliseconds >= timeout)
                    return TimedOut();
                if (missing)
                    return explain ? Result.Text(backup == null ? "ready" : $"recovered: {backup}") : null;
                if (target != null) target.Observed = true;
                if (local && !file.IsInvalid)
                    sample = new(Identify(file), Stamp.Read(index), Stamp.Read(owner));
            }
            long now = timer.ElapsedMilliseconds;
            if (timeout != Timeout.Infinite && now >= timeout) return TimedOut();
            if (sample != previous || sample == null)
            {
                previous = sample;
                // A new Git cannot acquire a lock that already exists.
                // Take a new snapshot if the file or owner changes.
                if (sample != null)
                {
                    possibleOwners = GitProcesses();
                    marker?.Set();
                }
                since = now;
            }
            else if (now - since >= ObservationMs)
            {
                // Git 允许关掉句柄后再提交, 例如 commit -a 等待编辑器或 hook.
                // 探测活动进程时必须放开文件句柄, 以免阻碍合法写者完成 rename.
                if (!OwnerActive(owner) && !NativeOwner(index) &&
                    NoUnknownWriter(possibleOwners, timer, timeout) &&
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

    // A hook can replace index.lock. The transaction belongs to the
    // actual index directory, including for an alternate index or -C.
    private static bool NativeOwner(string index)
    {
        if (FileIdentity.At(Path.GetDirectoryName(index)!) is not { } dir)
            return true;
        string name = @"Local\FastGit.index-owner.v1." +
            $"{dir.Volume:X16}.{dir.Id:X32}";
        try
        {
            if (!EventWaitHandle.TryOpenExisting(name, out var marker))
                return false;
            marker.Dispose();
            return true;
        }
        catch (Exception e) when (e is IOException or
            UnauthorizedAccessException or WaitHandleCannotBeOpenedException)
        {
            return true;
        }
    }

    private static string GitProcesses()
    {
        var processes = Process.GetProcessesByName("git");
        try { return string.Join(',', processes.Select(p => p.Id)); }
        finally { foreach (var p in processes) p.Dispose(); }
    }

    // The fork identifies its active index transactions independently.
    // Stock Git may close its lock handle during a hook. Only consider
    // processes alive at the first observation of this same lock.
    private static bool NoUnknownWriter(string possibleOwners, Stopwatch timer, int timeout)
    {
        if (possibleOwners.Length == 0) return true;

        string shell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        // A timed-out ownership probe must not keep the worktree open.
        var start = new ProcessStartInfo(shell) { UseShellExecute = false, CreateNoWindow = true,
            WorkingDirectory = Environment.SystemDirectory,
            RedirectStandardOutput = true, RedirectStandardError = true };
		Git.ApplyEnvironment(start);
        start.Environment["FASTGIT_LOCK_PIDS"] = possibleOwners;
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
			function Test-IndexEvent($name) {
			    $marker = $null
			    $open = [Threading.EventWaitHandle]::
			        TryOpenExisting($name, [ref]$marker)
			    if (!$open) { return $false }
			    try { return $marker.WaitOne(0) }
			    finally { $marker.Dispose() }
			}
			function Test-BatchReader($id) {
			    # Check the leading builtin without retrieving
			    # arguments or guessing from a working directory.
			    $q = "SELECT ProcessId FROM Win32_Process " +
			        "WHERE ProcessId=$id AND (" +
			        "CommandLine LIKE 'git.exe cat-file --batch%'" +
			        " OR CommandLine LIKE 'git cat-file --batch%')"
			    return [bool](Get-CimInstance -Query $q `
			        -OperationTimeoutSec 3)
			}
			$ids = $env:FASTGIT_LOCK_PIDS.Split(',')
			$protocol = 'Local\FastGit.index-protocol.v1.'
			$waiter = '{{WaitPrefix}}'
			$client = '^(.+)\\(ucrt64|mingw64)\\' +
			    '(bin|libexec\\git-core)\\git\.exe$'
			$parents = @{}
			$wrappers = @{}
			foreach ($p in $git) {
			    $id = $p.ProcessId
			    $seen = [string]$id -in $ids
			    if ($p.ExecutablePath -match $client) {
			        $root = $Matches[1]
			        if ($seen -and
			            !(Test-IndexEvent ($protocol + $id)) -and
			            !(Test-IndexEvent ($waiter + $id)) -and
			            !(Test-BatchReader $id)) {
			            exit 1
			        }
			        # The launcher may predate its child.
			        $parents[$p.ParentProcessId] = $root
			    } elseif (!$seen) {
			        continue
			    } elseif ($p.ExecutablePath -match
			        '^(.+)\\(cmd|bin)\\git\.exe$') {
			        $wrappers[$id] = $Matches[1]
			    } else { exit 1 }
			}
			foreach ($id in $wrappers.Keys) {
			    if ($wrappers[$id] -ne $parents[$id]) { exit 1 }
			}
			exit 0
			""");
        try
        {
            if (timeout >= 0 && timer.ElapsedMilliseconds >= timeout) return false;
            using var child = Process.Start(start)!;
            int remaining = timeout < 0 ? 5000 :
                (int)Math.Clamp(timeout - timer.ElapsedMilliseconds, 0, 5000);
            if (child.WaitForExit(remaining)) return child.ExitCode == 0;
            try { child.Kill(); }
            catch (InvalidOperationException) { } // Exited at the deadline.
            return false;
        }
        catch (Win32Exception) { return false; }
    }

    private static bool TryPreserve(string index, Sample baseline, out string? backup)
    {
        backup = null;
        string owner = index + "~pid.lock";
        using var file = Open(index + ".lock", true, out _);
        if (file.IsInvalid || Identify(file) != baseline.Lock ||
            Stamp.Read(index) != baseline.Index ||
            Stamp.Read(owner) != baseline.Owner || NativeOwner(index))
            return false;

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

    private static Identity Identify(SafeFileHandle file) =>
        new(FileIdentity.Read(file), RandomAccess.GetLength(file),
            File.GetCreationTimeUtc(file), File.GetLastWriteTimeUtc(file));

    internal static SafeFileHandle? TryCreate(string path, out bool busy)
    {
        const uint write = 0x40000000, delete = 0x10000;
        var file = CreateFileW(path, write | delete, FileShare.None,
            0, FileMode.CreateNew, 0, 0);
        busy = false;
        if (!file.IsInvalid) return file;
        int error = Marshal.GetLastPInvokeError();
        file.Dispose();
        busy = error is 80 or 183 or 32 or 33;
        return null;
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
    private static unsafe partial int SetFileInformationByHandle(SafeFileHandle file, int type, byte* buffer, int size);
}
