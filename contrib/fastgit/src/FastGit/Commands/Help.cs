namespace FastGit;

internal static class Help
{
    public static string Command =>
        Git.InstallRoot == null ? "fastgit self" : "git fastgit";

    private const string StatsOptions = "[--full] [--json] [--wait]";

    private static readonly Dictionary<string, string> Topics = new()
    {
        ["start"] = "start                     Start the bundled cache service without scanning.",
        ["stop"] = "stop                      Stop the service and release its in-memory snapshots.",
        ["restart"] = "restart                   Restart the bundled cache service.",
        ["status"] = $"status {StatsOptions}  Alias for stats. Never start or restart the daemon.",
        ["stats"] = $"stats {StatsOptions}   Show client and daemon versions, CPU, memory and cache activity.\n" +
            "                          Use --full for all counters and diagnostics.\n" +
            "                          With --wait, report stats after any current background rebuild finishes.",
        ["logs"] = "logs [--json | --jsonl] [--limit <n>]  Show recent worktree events " +
            "(1-1000, default 20).\n" +
            "                          Use --json for an array or --jsonl for one event per line.\n" +
            "logs --path               Print the current log file path.\n" +
            "logs --clear              Clear this worktree's logs.",
        ["report"] = "report [--json] [--limit <n>]  Compare foreground Git times and background rebuilds.\n" +
            "                          Summarize cache events, monitoring gaps and locks offline\n" +
            "                          (1-1000 events, default 1000).",
        ["doctor"] = "doctor [--json]           Check the repository and report cache availability.",
        ["index"] = "index inspect [--json]    Read version, object format, checksum and extensions.\nindex plan                Show Git diff-files candidates without writing.\nindex verify              Compare index entries against git ls-files --stage -z.",
        ["verify"] = "verify [--full]            Check the index and compare Git status with a disk scan.\n                          Use --full to include all untracked files and configured Git.",
        ["lock"] = "lock status               Probe index.lock without taking it over.\nlock wait                 Wait or preserve an abandoned lock, as for index writers.",
        ["cache"] = "cache invalidate          Forget all in-memory results.\ncache rebuild             Clear the cache and schedule a background rebuild.",
        ["check"] = "check -- <file>            Compare index, Windows open/list and Git status with/without caches.",
        ["snapshot"] = "snapshot                  Run a fresh read-only Git status (porcelain v2 -z).",
        ["explain"] = "explain -- <git args>     Explain command handling without running the command.",
        ["capabilities"] = "capabilities [--json]     List cache data types and management commands.",
        ["version"] = "version                   Print the FastGit version."
    };

    public static Result? Local(Route route)
    {
        string[] args = route.Args;
        string tool = Command;
        if (args is [] or ["-h"] or ["--help"] or ["help"])
            return Result.Text($"Usage: {tool} <command> [<args>]\n\n" + string.Join('\n', Topics.Values) +
                "\n\nGit executes every Git command and generates its output. " +
                "The cache service requires a FastGit-enabled Git for Windows installation.");
        if (args[^1] is "--help" or "-h" && !args.Contains("--") ||
            args is ["help", _])
        {
            var topic = args[0] == "help" ? args[1] : args[0];
            if (Topics.TryGetValue(topic, out var help)) return Result.Text($"Usage: {tool} " + help);
        }
        if (args[0] is "logs" or "report") return LogCommand.Run(route);
        if (args is ["version"]) return Result.Text($"FastGit {Program.Version}");
        if (args is ["capabilities"] or ["capabilities", "--json"])
        {
            string[] data = ["tracked file metadata", "directory entries", "index objects"];
            if (args.Length == 1) return Result.Text("Cache data: " + string.Join(", ", data) +
                "\nSelf: " + string.Join(", ", Topics.Keys));
            return Result.Text(System.Text.Json.JsonSerializer.Serialize(
                new Capabilities("win-x64", "git", data, Topics.Keys.ToArray()), Reports.Default.Capabilities));
        }
        if (args is ["explain", "--", _, ..])
        {
            if (Route.Parse(args[2..]) != null)
                return Result.Text("Route: FastGit management");
            string[] overrides = ["GIT_INDEX_FILE", "GIT_DIR", "GIT_WORK_TREE", "GIT_COMMON_DIR"];
            string? key = overrides.FirstOrDefault(Git.CallerEnvironment.ContainsKey);
            return Result.Text("Route: Native Git\nIndex writes: determined by Git\n" +
                (key == null ? "A FastGit-enabled Git can reuse validated index and worktree data."
                    : $"Environment override: {key}"));
        }
        if (args is ["start" or "restart" or "stop" or "snapshot" or "verify"] or ["verify", "--full"]
            or ["check", "--", _] or ["doctor"] or ["doctor", "--json"]
            or ["index", "inspect" or "verify" or "plan"] or ["index", "inspect", "--json"]
            or ["cache", "rebuild" or "invalidate"] or ["lock", "status" or "wait"])
            return null;
        if (args[0] is "stats" or "status" && ValidStatsOptions(args.AsSpan(1)))
            return null;
        if (args[0] == "stats")
            return Result.Failure($"usage: {tool} stats {StatsOptions}", 2);
        if (args[0] == "status")
            return Result.Failure($"'{tool} status' reports the service. Use 'git status' for worktree changes.", 2);
        return Result.Failure($"unknown management command or option. See '{tool} --help'.", 2);
    }

    private static bool ValidStatsOptions(ReadOnlySpan<string> options)
    {
        for (int i = 0; i < options.Length; i++)
            if (options[i] is not ("--full" or "--json" or "--wait") ||
                options[..i].Contains(options[i]))
                return false;
        return true;
    }
}
