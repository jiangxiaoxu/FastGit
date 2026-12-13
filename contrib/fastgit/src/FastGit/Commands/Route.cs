namespace FastGit;

internal enum Operation { Forward, Status, Files, Others, Refresh, Diff, Self }

internal sealed record Route(string Root, Operation Operation, string[] Args, bool OptionalLocks, bool Terminal, string Command)
{
    // 工作树已经移动或删除时, 仍可用旧路径查询和停止其常驻服务.
    public bool Passive => Operation == Operation.Self && Args is ["stop" or "stats" or "status", ..];

    public static Route Parse(string[] args, bool terminal)
    {
        var cwd = Environment.CurrentDirectory;
        var locks = Environment.GetEnvironmentVariable("GIT_OPTIONAL_LOCKS")?.ToLowerInvariant();
        bool optional = locks is null or "1" or "true" or "on" or "yes";
        bool delegateOnly = false;
        int i = 0;
        while (i < args.Length)
        {
            if (args[i] == "--no-optional-locks")
                optional = false;
            else if (args[i] is "--no-pager" or "--literal-pathspecs" or "--no-literal-pathspecs"
                or "--glob-pathspecs" or "--noglob-pathspecs" or "--icase-pathspecs")
                delegateOnly = true;
            else if (args[i] == "-C" && i + 1 < args.Length)
            {
                var dir = args[++i];
                if (dir.Length > 0)
                {
                    try { cwd = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir, cwd)); }
                    catch (ArgumentException) { return Forward(); }
                    if (!Directory.Exists(cwd) && args.AsSpan(i + 1) is not ["self", ..]) return Forward();
                }
            }
            else
                break;
            i++;
        }

        if (i == args.Length) return Forward();
        string name = args[i++];
        string[] tail = args[i..];
        if (name == "self" && !delegateOnly)
            return new(cwd, Operation.Self, tail, false, terminal, name);
        if (delegateOnly || name is not ("ls-files" or "status" or "update-index" or "diff" or "diff-index" or "diff-files") ||
            locks is not (null or "" or "0" or "1" or "true" or "false" or "yes" or "no" or "on" or "off") ||
            HasContextOverrides() || !IsRoot(cwd))
            return new(cwd, Operation.Forward, tail, optional, terminal, name);

        var operation = name switch
        {
            "status" when StatusRequest.Supports(tail) => Operation.Status,
            "diff" or "diff-index" or "diff-files" when !terminal && CanCacheDiff(name, tail, optional) => Operation.Diff,
            "ls-files" when IsOthers(tail) => Operation.Others,
            "ls-files" when LsFiles.Supports(tail) => Operation.Files,
            "update-index" when IsRefresh(tail) => Operation.Refresh,
            _ => Operation.Forward
        };
        return new(cwd, operation, tail, optional, terminal, name);

        Route Forward() => new(cwd, Operation.Forward, args, optional, terminal, "");
    }

    public static bool IsRoot(string cwd) =>
        Directory.Exists(Path.Combine(cwd, ".git")) || File.Exists(Path.Combine(cwd, ".git"));

    // 不猜测特殊环境中的仓库, 索引, 路径解释和诊断行为.
    public static bool HasContextOverrides()
    {
        foreach (string key in Environment.GetEnvironmentVariables().Keys)
        {
            if (key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase) &&
                key.ToUpperInvariant() is not ("GIT_PAGER" or "GIT_OPTIONAL_LOCKS" or "GIT_CONFIG_NOSYSTEM"
                    or "GIT_CONFIG_GLOBAL" or "GIT_CONFIG_SYSTEM" or "GIT_TERMINAL_PROMPT" or "GIT_ASKPASS"
                    or "GIT_SSH_COMMAND" or "GIT_EDITOR" or "GIT_SEQUENCE_EDITOR"))
                return true;
        }
        return false;
    }

    private static bool CanCacheDiff(string command, string[] args, bool optionalLocks)
    {
        // 仅缓存可复用的路径清单和退出码. 工作区 diff 默认可能刷新 stat, 保持前台执行.
        var options = args.TakeWhile(x => x != "--").ToArray();
        if (command == "diff" && optionalLocks && !options.Any(x => x is "--cached" or "--staged")) return false;
        return options.Any(x => x is "--name-only" or "--name-status" or "--raw" or "--quiet") &&
            options.All(x => x is "--name-only" or "--name-status" or "--raw" or "--quiet" or "--exit-code"
                or "--cached" or "--staged" or "--no-renames" or "--no-ext-diff" or "--no-textconv"
                or "--full-index" or "--no-abbrev" or "--ita-invisible-in-index" or "--diff-filter=ADMTU"
                or "-z" or "HEAD");
    }

    private static bool IsRefresh(string[] args) =>
        args.Count(x => x is "--refresh" or "--really-refresh") == 1 &&
        args.All(x => x is "--refresh" or "--really-refresh" or "-q" or "--ignore-submodules") &&
        args[^1] is "--refresh" or "--really-refresh";

    private static bool IsOthers(string[] args) =>
        args.Any(x => x is "--others" or "-o") && args.Contains("--exclude-standard") &&
        args.All(x => x is "--others" or "-o" or "--exclude-standard" or "-z" or "--full-name");
}
