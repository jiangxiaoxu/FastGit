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

    // Only queue at the actual first lock, never across option parsing,
    // pathspec input, hooks, or a request to the worktree service.
    internal sealed class NativeIndex(string path)
    {
        internal readonly Stopwatch Elapsed = new();
        internal bool Observed;
        internal bool TimedOut, Recovered;
        private string name = "other";
        private long queueMs;
        private static readonly Result Granted = Result.Ok([]);
        private bool early;

        internal static bool EarlyLock(string command) =>
            command is "add" or "stage" or "rm" or "mv" or "checkout-index";

        internal Result? Check(string command)
        {
            name = command;
            early = EarlyLock(command);
            return early ? null : Preflight();
        }

        internal void LogWait(string root, int code = 0) =>
            ActivityEntry.Lock(root, name, Elapsed.ElapsedMilliseconds,
                queueMs, TimedOut || code == 75, Recovered);

        private Result? Preflight() =>
            File.Exists(path + ".lock") ? Wait(path, false, this) : null;

        // The callback returns zero on success, one on EEXIST, or a
        // negative value for a terminal native error. A null callback
        // keeps the preflight check for interactive add without a ticket.
        internal Result? Acquire(string actual, Func<int>? attempt)
        {
            if (!early || path != actual) return null;
            early = false;
            if (attempt == null) return Preflight() ?? Granted;

            int timeout = WaitLimit();
            if (timeout == 0) return null;
            Elapsed.Start();
            using var turn = IndexQueue.Join(path, Elapsed, timeout);
            if (turn is { Waiting: true })
            {
                using var marker = WaitMarker();
                if (!turn.WaitTurn(Elapsed, timeout))
                {
                    queueMs = Elapsed.ElapsedMilliseconds;
                    Elapsed.Stop();
                    return IndexLock.TimedOut(path, Elapsed);
                }
            }
            else if (turn != null)
                Elapsed.Reset(); // No contention. Do not charge setup.
            Elapsed.Stop();
            queueMs = Elapsed.ElapsedMilliseconds;
            if (timeout > 0 && Elapsed.ElapsedMilliseconds >= timeout)
                return IndexLock.TimedOut(path, Elapsed);

            if (Preflight() is { } blocked) return blocked;
            bool missed = false;
            while (true)
            {
                int code = attempt();
                if (code != 1) return code == 0 ? Granted : null;
                Observed = false;
                if (Wait(path, false, this) is { } failure) return failure;
                // Stop if Git reports a lock we repeatedly cannot see.
                if (missed && !Observed) return null;
                missed = !Observed;
            }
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
                : Wait(path, true, root: route.Root, command: "lock");
        }

        bool writer = route.Operation == Operation.Forward;
        // Native writers have already passed Prepare and any builtin
        // option checks. Do not second-guess Git's checkout-index parser.
        if ((nativeIndex == null && !MayWrite(route)) || Route.ContextBlocker(writer) != null ||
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
        string? index = null;
#if FASTGIT_CLIENT
        if (route.Operation == Operation.Status)
            index = NativeClient.ConfirmStatusIndex(root);
#endif
        index ??= Resolve(root);
        return index == null ? null :
            Wait(index, false, root: root, command: route.Command);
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
                ["push" or "pop" or "apply" or "save" or "branch" or "create", ..] ||
                route.Args[0].StartsWith('-'),
            "update-index" => !options.Any(x => x is "--show-index-version" or "--test-untracked-cache"),
            "checkout-index" => CheckoutIndexWrites(route.Args),
            "sparse-checkout" => route.Args is
                ["init" or "set" or "add" or "reapply" or "disable", ..],
            "merge-recursive" or "merge-recursive-ours" or "merge-recursive-theirs"
                or "merge-subtree" => MergeStrategyWrites(route.Args),
            "restore" or "reset" or "commit" or "checkout" or "switch" or "read-tree" or "write-tree"
                or "merge" or "rebase" or "cherry-pick" or "revert" or "pull" or "am" => true,
            _ => false
        };
    }

    // These strategies require exactly two heads after the delimiter.
    // Leave advanced strategy options and malformed invocations to Git.
    private static bool MergeStrategyWrites(string[] args)
    {
        static bool Revision(string arg) => arg.Length != 0 && arg[0] != '-';
        return args is [.., "--", var head, var remote] && Revision(head) && Revision(remote) &&
            args.Take(args.Length - 3).All(arg =>
                Revision(arg) || arg is "--ours" or "--theirs" or "--subtree");
    }

    // Standalone preflight and "explain" only. Leave unfamiliar options
    // to Git, especially those that may consume an option-like argument.
    private static bool CheckoutIndexWrites(string[] args)
    {
        bool update = false, temp = false, prefix = false, allStages = false;
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg == "--") break;
            if (arg.Length < 2 || arg[0] != '-') continue;
            if (arg[1] != '-')
            {
                var flags = arg.AsSpan(1);
                if (flags.ContainsAnyExcept("afqnuz")) return false;
                update |= flags.Contains('u');
                continue;
            }

            if (arg is "--prefix" or "--stage" && i + 1 < args.Length)
                arg += "=" + args[++i];
            switch (arg)
            {
                case "--in" or "--ind" or "--inde" or "--index": update = true; break;
                case "--no-in" or "--no-ind" or "--no-inde" or "--no-index": update = false; break;
                case "--temp": temp = true; break;
                case "--no-temp": temp = false; break;
                case "--stage=all": allStages = true; break;
                case "--stage=1" or "--stage=2" or "--stage=3": allStages = false; break;
                case "--no-prefix" or "--prefix=": prefix = false; break;
                case "--all" or "--force" or "--quiet" or "--no-create"
                    or "--stdin" or "--ignore-skip-worktree-bits": break;
                default:
                    if (!arg.StartsWith("--prefix=", StringComparison.Ordinal)) return false;
                    prefix = true;
                    break;
            }
        }
        return update && !temp && !prefix && !allStages;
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

    private static EventWaitHandle? WaitMarker() =>
        Git.InstallRoot == null ? null : new EventWaitHandle(false,
            EventResetMode.ManualReset, WaitPrefix + Environment.ProcessId);

    private static int WaitLimit()
    {
        string? value = Environment.GetEnvironmentVariable(
            "FASTGIT_LOCK_TIMEOUT_MS");
        return int.TryParse(value, out int ms) && ms >= 0 ?
            ms : Timeout.Infinite;
    }

    private static Result TimedOut(string index, Stopwatch timer) =>
        Result.Failure($"timed out waiting for {index}.lock after " +
            $"{timer.ElapsedMilliseconds} ms. No index changes were made.",
            75);

    private static Result? Wait(string index, bool explain,
        NativeIndex? target = null, string? root = null,
        string command = "lock")
    {
        // Reset before a native command can write, even if an observer
        // still holds its copy of the event.
        using var marker = WaitMarker();
        var timer = target?.Elapsed ?? new Stopwatch();
        timer.Start();
        bool recovered = false;
        Result? result;
        try
        {
            result = WaitForRelease(index, explain, marker, timer, target,
                out recovered);
        }
        finally
        {
            timer.Stop();
            marker?.Reset();
        }
        if (target != null) target.Recovered |= recovered;
        else if (root != null)
            ActivityEntry.Lock(root, command, timer.ElapsedMilliseconds,
                0, result?.Code == 75, recovered);
        return result;
    }

    private static DirectoryWatch? WatchLock(string index)
    {
        // A close can report LastWrite just before a rename or delete.
        // Probing at that point can interfere with the actual removal.
        try
        {
            return new(Path.GetDirectoryName(index)!, false,
                NotifyFilters.FileName);
        }
        catch (Exception e) when (e is IOException or Win32Exception or
            UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private static SafeFileHandle Probe(string path, out bool missing)
    {
        try { return Open(path, false, out missing); }
        catch (Win32Exception e) when (e.NativeErrorCode is 5 or 303)
        {
            // A delete-pending name can briefly reject CreateFile.
            // Reopen once. Never infer absence from a permission error.
            Thread.Sleep(1);
            return Open(path, false, out missing);
        }
    }

    private static Result? WaitForRelease(string index, bool explain,
        EventWaitHandle? marker, Stopwatch timer, NativeIndex? target,
        out bool recovered)
    {
        recovered = false;
        string path = index + ".lock";
        string owner = index + "~pid.lock";
        int timeout = WaitLimit();
        string volume = Path.GetPathRoot(path)!;
        bool local = volume.Length == 3 && new DriveInfo(volume).DriveType == DriveType.Fixed;
        Sample? previous = null;
        string possibleOwners = "";
        long since = 0;
        string? backup = null;
        // Arm before probing. A rename or deletion is only a wake-up
        // hint, never evidence of abandonment or permission to write.
        using var watch = local ? WatchLock(index) : null;
        List<PathChange>? changes = watch == null ? null : [];
        while (true)
        {
            Sample? sample = null;
            using (var file = Probe(path, out bool missing))
            {
                if (target != null && timeout > 0 && timer.ElapsedMilliseconds >= timeout)
                    return TimedOut(index, timer);
                if (missing)
                    return explain ? Result.Text(backup == null ? "ready" : $"recovered: {backup}") : null;
                if (target != null) target.Observed = true;
                if (local && !file.IsInvalid)
                    sample = new(Identify(file), Stamp.Read(index), Stamp.Read(owner));
            }
            long now = timer.ElapsedMilliseconds;
            if (timeout >= 0 && now >= timeout)
                return TimedOut(index, timer);
            if (sample != previous || sample == null)
            {
                previous = sample;
                // A new Git cannot acquire a lock that already exists.
                // Take a new snapshot if the file or owner changes.
                if (sample != null)
                {
                    possibleOwners = GitProcesses();
                    marker?.Set();
                    // The writer may have published during enumeration.
                    if (!File.Exists(path)) continue;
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
                    recovered = true;
                    previous = null;
                    continue;
                }
                since = timer.ElapsedMilliseconds;
            }
            int delay = timeout < 0 ? PollMs : (int)Math.Clamp(
                timeout - timer.ElapsedMilliseconds, 1, PollMs);
            if (changes == null)
                Thread.Sleep(delay);
            else if (watch!.Signal.WaitOne(delay))
            {
                changes.Clear();
                try
                {
                    if (!watch.Drain(changes)) changes = null;
                }
                catch (Exception e) when (e is IOException or
                    Win32Exception or UnauthorizedAccessException)
                {
                    changes = null;
                }
            }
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
