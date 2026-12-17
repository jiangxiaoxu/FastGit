using System.Buffers;
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Text;

namespace FastGit;

internal sealed record Result(int Code, byte[] Output, byte[] Error)
{
    // Present only on porcelain headers joined to verified status records.
    internal string? StatusHead { get; init; }
    public static Result Ok(byte[] bytes) => new(0, bytes, []);
    public static Result Text(string text, int code = 0) => new(code, Encoding.UTF8.GetBytes(text + "\n"), []);
    public static Result Failure(string reason, int code = 1) => new(code, [], Encoding.UTF8.GetBytes("fastgit: " + reason + "\n"));
    public string Utf8 => new UTF8Encoding(false, true).GetString(Output);
}

internal sealed class Git(string root)
{
    public long Calls { get; private set; }
    public long UntrackedScans { get; private set; }
    public double CpuSeconds { get; private set; }
    public double ElapsedSeconds { get; private set; }
    public double IgnoreSeconds { get; private set; }
    public static string? InstallRoot { get; set; }
    private static string? executable;
    public static string Executable => executable ??= InstallRoot == null
        ? FindGit() : Path.Combine(InstallRoot, "cmd", "git.exe");
    // The packaged daemon inherits the invoking Git's prepared Windows
    // environment. Its internal readers can go straight to the binary
    // in that installation, without launching cmd/git.exe a second time.
    private static string Reader => InstallRoot == null ? Executable :
        Path.Combine(InstallRoot, "ucrt64", "bin", "git.exe");
    public static bool HasBundledTools =>
        Path.GetFileName(Path.GetDirectoryName(Executable))
            ?.Equals("cmd", StringComparison.OrdinalIgnoreCase) == true &&
        File.Exists(Path.Combine(Path.GetDirectoryName(Executable)!,
            "..", "ucrt64", "bin", "git-lfs.exe"));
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

    internal static bool IsFullObjectId(ReadOnlySpan<char> name) =>
        name.Length is 40 or 64 && !name.ContainsAnyExcept("0123456789abcdefABCDEF");

    // Never trust cached index extensions. Only read-only status may
    // use Git for Windows' per-process directory cache.
    internal static readonly string[] StatusOptions = ["-c", "core.fsmonitor=false",
        "-c", "core.untrackedCache=false"];
    internal static readonly string[] DiskOptions = [.. StatusOptions,
        "-c", "core.fscache=false"];
    public Result Worktree(params string[] args) => Read([.. DiskOptions, .. args]);

    // Stock diff refreshes stat-only changes even with --no-optional-locks.
    // Turning off diff.autoRefreshIndex would also change the output. The
    // bundled reader skips just the write. Give stock Git a private, locked
    // snapshot with the same timestamp for racy entry checks.
    public Result WorktreeDiff(string[] args, GitIndex index, DateTime modified)
    {
        if (InstallRoot != null) return Read(args);

        string path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        using var copy = File.OpenHandle(path, FileMode.CreateNew, FileAccess.ReadWrite,
            FileShare.Read, FileOptions.DeleteOnClose);
        RandomAccess.Write(copy, index.Data, 0);
        File.SetLastWriteTimeUtc(copy, modified);
        if (File.GetLastWriteTimeUtc(copy) != modified)
            throw new IOException("Cannot preserve the Git index timestamp.");
        using var held = File.OpenHandle(path + ".lock", FileMode.CreateNew,
            FileAccess.Write, FileShare.None, FileOptions.DeleteOnClose);
        return Query(null, null, args, indexFile: path);
    }

    // An index transition needs one global staged rename/copy comparison.
    // A batch of content checks only needs the worktree pass.
    public Result? TrackedStatus(HashSet<string> paths, bool checkContent = false)
    {
        string[] args = ["status", "--porcelain=v2",
            "-z", "--no-show-stash", "-uno"];
        if (checkContent)
        {
            // Never compact content checks to a directory. That could
            // invoke a clean filter for a path outside the batch.
            args = [.. args, "--no-renames"];
            if (InstallRoot == null)
                return Worktree(["--literal-pathspecs", .. args, "--", .. paths]);
            args = [.. args, "--internal-worktree-only"];
        }
        else if (InstallRoot == null)
        {
            var selected = StatusRecords.Compact(paths);
            if (selected == null && paths.Sum(x => (long)x.Length + 3) > 16000)
                return null;
            return Worktree(["--literal-pathspecs", .. args, "--", .. selected ?? [.. paths]]);
        }

        if (!checkContent) StatusRecords.RemoveDescendants(paths);
        return ReadWorktreePaths(args, paths);
    }

    // The bundled status and diff readers resolve literal names in the
    // index. Keep one comparison even when argv cannot hold the list.
    public Result? ReadWorktreePaths(string[] args, IReadOnlyCollection<string> paths)
    {
        long bytes = paths.Sum(path => (long)Encoding.UTF8.GetByteCount(path) + 1);
        if (bytes > StatusRecords.ByteLimit) return null;
        var input = new byte[(int)bytes];
        int offset = 0;
        foreach (string path in paths)
            offset += Encoding.UTF8.GetBytes(path, input.AsSpan(offset)) + 1;
        return Query(input, [.. DiskOptions, .. args,
            $"--internal-worktree-paths={input.Length}"]);
    }

    // Accumulate failed checks across all the scoped reads of one
    // request. A later successful walk cannot certify an earlier one.
    private bool unverifiedNames;
    private bool surveyed;
    internal IgnoreInputs IgnoreInputs { get; } = new();
    internal Func<bool>? SurveyNames { private get; set; }

    private void CheckStockInputs()
    {
        if (surveyed) return;
        surveyed = true;
        unverifiedNames |= SurveyNames?.Invoke() != true;
    }

    internal void ClearNames()
    {
        surveyed = false;
        IgnoreInputs.Clear();
    }

    internal bool TakeUnverifiedNames()
    {
        bool value = unverifiedNames;
        surveyed = false;
        unverifiedNames = false;
        return value;
    }

    public Result ListOthers(string[] args)
    {
        UntrackedScans++;
        return Query(null, null, [.. DiskOptions, "ls-files", .. args], checkNames: true);
    }

    public Result ListOthers(bool normal, HashSet<string>? scopes)
    {
        if (scopes == null) UntrackedScans++;
        string[] collapse = normal
            ? ["--directory", "--no-empty-directory"] : [];
        return Query(null, null, [.. DiskOptions, "--literal-pathspecs", "ls-files", "-z",
            "--others", "--exclude-standard", .. collapse, "--",
            .. scopes ?? []], checkNames: true);
    }

    // Each path is independent under --no-index. Keep adjacent paths
    // together so each Git process can reuse its per-directory rules.
    // Never run a second process for the common small edit.
    public HashSet<string>? Visible(string[] names)
    {
        var visible = new HashSet<string>(names, StringComparer.Ordinal);
        if (visible.Count == 0) return visible;
        if (InstallRoot == null) CheckStockInputs();
        int count = Math.Clamp(names.Length / 4096, 1,
            Math.Min(4, Environment.ProcessorCount));
        Git[] readers = new Git[count];
        Result[] replies = new Result[count];
        long start = Stopwatch.GetTimestamp();
        try
        {
            if (count == 1) Filter(0);
            else Parallel.For(0, count, Filter);
        }
        catch (AggregateException e) when (e.InnerExceptions.All(x =>
            x is IOException or UnauthorizedAccessException or
                System.ComponentModel.Win32Exception))
        {
            return null;
        }
        finally
        {
            // Report wall time once for the entire parallel operation.
            double elapsed = Stopwatch.GetElapsedTime(start).TotalSeconds;
            ElapsedSeconds += elapsed;
            IgnoreSeconds += elapsed;
            foreach (var reader in readers)
            {
                if (reader == null) continue;
                Calls += reader.Calls;
                CpuSeconds += reader.CpuSeconds;
                unverifiedNames |= reader.TakeUnverifiedNames();
                unverifiedNames |= !IgnoreInputs.Merge(reader.IgnoreInputs);
            }
        }
        foreach (var reply in replies)
        {
            if (reply.Code is not (0 or 1) || reply.Error.Length != 0)
                return null;
            visible.ExceptWith(reply.Utf8.Split('\0',
                StringSplitOptions.RemoveEmptyEntries));
        }
        return visible;

        void Filter(int part)
        {
            int offset = names.Length * part / count;
            int end = names.Length * (part + 1) / count;
            var lines = string.Join('\0', names, offset, end - offset);
            var input = Encoding.UTF8.GetBytes(lines + "\0");
            var reader = readers[part] = new Git(root);
            replies[part] = reader.Query(input, null,
                ["check-ignore", "--no-index", "--stdin", "-z"], checkNames: InstallRoot != null);
        }
    }

    public Result Query(byte[]? input, params string[] args) =>
        Query(input, null, args);

    // A repeated --format field can expand a small index far beyond
    // the reply limit. Never stop draining a pipe while waiting for Git.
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

    public Result Query(byte[]? input, StatusDisplay? display, string[] args,
        bool checkNames = false, string? indexFile = null)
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
        display?.Apply(start);
        if (indexFile != null) start.Environment["GIT_INDEX_FILE"] = indexFile;
        // Keep child commands out of the daemon. The packaged Git can
        // still clone LFS snapshots during status and index refreshes.
        start.Environment["FASTGIT_BYPASS"] = InstallRoot == null
            ? "1" : "client";
        if (checkNames && InstallRoot == null) CheckStockInputs();
        string? id = checkNames && InstallRoot != null ? Guid.NewGuid().ToString("N") : null;
        using var inputs = id == null ? null : MemoryMappedFile.CreateNew(
            @"Local\FastGit.others.v3." + id, IgnoreInputs.Capacity);
        if (id != null) start.Environment["FASTGIT_OTHERS_MAP"] = id;
        // These bulk queries close stdin and read stdout to EOF. Do
        // not force a separate pipe flush for every input path.
        if (input != null && args is ["check-ignore" or "check-attr", ..])
            start.Environment["GIT_FLUSH"] = "0";
        start.ArgumentList.Add("--no-optional-locks");
        foreach (var arg in args) start.ArgumentList.Add(arg);
        Calls++;
        long started = Stopwatch.GetTimestamp();
        using var process = Process.Start(start)!;
        using var output = new MemoryStream();
        using var errors = new MemoryStream();
        var readOut = Capture(process.StandardOutput.BaseStream, output, Service.ReplyLimit);
        var readErr = Capture(process.StandardError.BaseStream, errors, Service.ReplyLimit);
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
        if (!readOut.Result || !readErr.Result)
            throw new NotSupportedException("Git output exceeds the reply limit");
        if (inputs != null && !IgnoreInputs.Read(inputs, root)) unverifiedNames = true;
        double elapsed = Stopwatch.GetElapsedTime(started).TotalSeconds;
        ElapsedSeconds += elapsed;
        CpuSeconds += process.TotalProcessorTime.TotalSeconds;
        return new(process.ExitCode, output.ToArray(), errors.ToArray());
    }
}
