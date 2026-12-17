namespace FastGit;

internal enum Operation { Forward, Status, Files, WorktreeListing, Refresh, Diff, PathQuery, Self }

internal sealed record Route(string Root, Operation Operation, string[] Args, bool OptionalLocks, bool Terminal, string Command)
{
    // Reporting a missing worktree must not start a new daemon.
    public bool Passive => Operation == Operation.Self && Args is ["stop" or "stats" or "status", ..];

    public string[] GlobalOptions { get; init; } = [];
    public StatusDisplay? Display { get; init; }
    public StatusRequest? Status { get; init; }
    public DiffRequest? Diff { get; init; }
    public RefreshRequest? Refresh { get; init; }
    public WorktreeListing? Listing { get; init; }
    public LsFiles.Options? Files { get; init; }
    public bool FromSubdirectory { get; init; }
    public bool NamesOnly => Operation == Operation.Files || Listing is { Modified: false };
    public bool InspectsSubmodules => Status != null || Diff is { Cached: false };

    public static Route Parse(string[] args, bool terminal, string? statusDirectory = null)
    {
        var cwd = statusDirectory ?? Environment.CurrentDirectory;
        var locks = Environment.GetEnvironmentVariable("GIT_OPTIONAL_LOCKS")?.ToLowerInvariant();
        bool optional = locks is null or "1" or "true" or "on" or "yes";
        bool delegateOnly = false, literal = false, noReplace = false;
        bool machineOnly = false, statusConfig = false;
        string? defaultMode = null;
        List<string>? config = null;
        int i = 0;
        while (i < args.Length)
        {
            if (args[i] == "--no-optional-locks")
                optional = false;
            else if (args[i] == "--literal-pathspecs")
                literal = true;
            else if (args[i] == "--no-replace-objects")
                noReplace = true;
            else if (args[i] is "--no-pager" or "--no-literal-pathspecs"
                or "--glob-pathspecs" or "--noglob-pathspecs" or "--icase-pathspecs")
                delegateOnly = true;
            else if (args[i] == "-c" && i + 1 < args.Length)
            {
                string setting = args[i + 1];
                if (setting is "safe.bareRepository=explicit" or
                    "core.hooksPath=NUL" || setting.ToLowerInvariant() is
                    "core.fsmonitor=false" or "core.fsmonitor=true" or
                    "core.fscache=false" or "core.fscache=true" or
                    "core.untrackedcache=false" or "core.untrackedcache=true"
                    or "core.untrackedcache=keep")
                    machineOnly = true;
                else if (StatusRequest.AcceptConfig(setting, ref defaultMode))
                    statusConfig = true;
                else return Forward();
                config ??= [];
                config.Add(args[i]);
                config.Add(args[++i]);
            }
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
        // An empty pathspec is common in editor queries. Only strip a
        // final delimiter when it is the first one, never a file name.
        if (name is "status" or "ls-files" && tail.Length != 0 &&
            Array.IndexOf(tail, "--") == tail.Length - 1)
            tail = tail[..^1];
        var status = name == "status"
            ? StatusRequest.Parse(tail, optional, terminal, literal || statusConfig, defaultMode) : null;
        // Pure index listings do not resolve replacements. Keep the
        // caller's policy for Git's pathspec engine and the reply key.
        if (name == "ls-files")
        {
            if (config != null && config.Any(arg => arg != "-c" &&
                !arg.StartsWith("core.quotepath=", StringComparison.OrdinalIgnoreCase)))
                return Forward();
            if (literal) (config ??= []).Add("--literal-pathspecs");
            if (noReplace) (config ??= []).Add("--no-replace-objects");
        }
        else if (noReplace) return Forward();
        else if (config != null || literal)
        {
            if (config != null && (optional || status == null ||
                machineOnly && !status.MachineReadable && !status.Nul)) return Forward();
            if (literal && !optional && !machineOnly &&
                status is { HasPaths: false } && (status.MachineReadable || status.Nul))
                (config ??= []).Add("--literal-pathspecs");
            else if (literal)
                delegateOnly = true; // Retain the command for native writer checks.
        }
        if (name == "self" && !delegateOnly)
            return new(cwd, Operation.Self, tail, false, terminal, name);
        if (delegateOnly || name is not ("ls-files" or "status" or "update-index" or "diff" or "diff-index" or "diff-files"
                or "check-ignore" or "check-attr") ||
            locks is not (null or "" or "0" or "1" or "true" or "false" or "yes" or "no" or "on" or "off") ||
            ContextBlocker() != null)
            return new(cwd, Operation.Forward, tail, optional, terminal, name);

        // Only cmd_status can confirm that a subdirectory invocation
        // prints the same paths and uses the root's default index.
        bool subdirectory = !IsRoot(cwd);
        if (subdirectory && (statusDirectory == null || optional || status is not { HasPaths: false }))
            return new(cwd, Operation.Forward, tail, optional, terminal, name);

        var diff = !terminal && name is ("diff" or "diff-index" or "diff-files")
            ? DiffRequest.Parse(name, tail, optional) : null;
        var refresh = name == "update-index" ? RefreshRequest.Parse(tail) : null;
        var listing = name == "ls-files" && config == null ? WorktreeListing.Parse(tail) : null;
        var files = name == "ls-files" && listing == null ? LsFiles.Parse(tail, config) : null;
        var operation = name switch
        {
            _ when status != null => Operation.Status,
            _ when diff != null => Operation.Diff,
            _ when listing != null => Operation.WorktreeListing,
            _ when files != null => Operation.Files,
            _ when refresh != null => Operation.Refresh,
            _ when !terminal && PathQuery.Accepts(name, tail) => Operation.PathQuery,
            _ => Operation.Forward
        };
        return new(cwd, operation, tail, optional, terminal, name)
            { GlobalOptions = config?.ToArray() ?? [], Status = status, Diff = diff,
                Refresh = refresh, Listing = listing, Files = files, FromSubdirectory = subdirectory };

        Route Forward() => new(cwd, Operation.Forward, args, optional, terminal, "");
    }

    public static bool IsRoot(string cwd) =>
        Directory.Exists(Path.Combine(cwd, ".git")) || File.Exists(Path.Combine(cwd, ".git"));

    // The root is explicit for cached reads. A local listing or status
    // neither searches parents nor transfers objects. Custom filters,
    // gitlinks and partial clones still check the full caller digest.
    internal static bool LocalReadSetting(string name, string? value) =>
        name switch
        {
            "GIT_EDITOR" or "GIT_SEQUENCE_EDITOR" or "GIT_ASKPASS" or
            "GIT_SSH" or "GIT_SSH_COMMAND" or "GIT_SSH_VARIANT" or
            "GIT_ALLOW_PROTOCOL" or "GIT_CEILING_DIRECTORIES" => true,
            "GIT_CONFIG_COUNT" => value == "0",
            "GIT_NO_LAZY_FETCH" or "GIT_PROTOCOL_FROM_USER" or
            "GIT_DISCOVERY_ACROSS_FILESYSTEM" or "GIT_LFS_SKIP_SMUDGE"
                => BooleanSetting(value),
            _ => false
        };

    private static bool BooleanSetting(string? value) =>
        value?.ToLowerInvariant() is "" or "0" or "1" or "true" or
            "false" or "yes" or "no" or "on" or "off";

    public static string? ContextBlocker(bool writer = false)
    {
        foreach (var (key, value) in Git.CallerEnvironment)
        {
            if (!key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase))
                continue;
            string name = key.ToUpperInvariant();
            if (name == "GIT_EXEC_PATH" &&
                Git.AliasPrefix(Git.CallerEnvironment, Git.InstallRoot) != 0) continue;
            if (writer && name is
                "GIT_AUTHOR_NAME" or "GIT_AUTHOR_EMAIL" or "GIT_AUTHOR_DATE"
                or "GIT_COMMITTER_NAME" or "GIT_COMMITTER_EMAIL"
                or "GIT_COMMITTER_DATE") continue;
            if (LocalReadSetting(name, value) ||
                name is "GIT_PAGER" or "GIT_OPTIONAL_LOCKS" or
                    "GIT_CONFIG_NOSYSTEM" or "GIT_CONFIG_GLOBAL" or
                    "GIT_CONFIG_SYSTEM" or "GIT_TERMINAL_PROMPT" ||
                name == "GIT_ATTR_NOSYSTEM" && BooleanSetting(value))
                continue;
            // Do not echo arbitrary environment values or control bytes.
            return name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')
                ? name : "GIT_*";
        }
        return null;
    }
}

internal sealed record RefreshRequest(bool Really, bool Quiet, bool IgnoreMissing)
{
    public static RefreshRequest? Parse(string[] args)
    {
        bool quiet = false, ignoreMissing = false;
        RefreshRequest? request = null;
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            switch (arg)
            {
                case "--refresh" or "--really-refresh":
                    // Git refreshes immediately. Later flags cannot change
                    // this report. Keep the full argv for native lock errors.
                    if (request != null) return null;
                    request = new(arg == "--really-refresh", quiet, ignoreMissing);
                    break;
                case "--ignore-missing" or "--no-ignore-missing":
                    ignoreMissing = arg == "--ignore-missing";
                    break;
                // Prepare declines conflicts and verifies special entries.
                case "--unmerged" or "--no-unmerged" or
                    "--ignore-submodules" or "--no-ignore-submodules":
                case "--verbose" or "--no-verbose":
                case "--" when i == args.Length - 1:
                    break;
                default:
                    // -z only affects stdin, which we never accept here.
                    if (arg.Length < 2 || arg[0] != '-' ||
                        arg.AsSpan(1).ContainsAnyExcept('q', 'z')) return null;
                    quiet |= arg.Contains('q');
                    break;
            }
        }
        return request;
    }
}
