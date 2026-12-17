namespace FastGit;

internal static class Help
{
    public static string Command =>
        Git.InstallRoot == null ? "fastgit self" : "git fastgit";

    private static readonly Dictionary<string, string> Topics = new()
    {
        ["start"] = "start                     Start without scanning.",
        ["stop"] = "stop                      Stop the service and release its in-memory snapshots.",
        ["restart"] = "restart                   Reload the executable, environment and configuration.",
        ["status"] = "status [--full] [--json]  Alias for stats. Never start or restart the daemon.",
        ["stats"] = "stats [--full] [--json]   Show client and daemon versions, CPU, memory and cache activity.\n" +
            "                          Use --full for all counters and diagnostics.",
        ["logs"] = "logs [--json] [--limit <n>]  Show recent worktree events " +
            "(1-1000, default 20).\n" +
            "logs --path               Print the current log file path.\n" +
            "logs --clear              Clear this worktree's logs.",
        ["report"] = "report [--json] [--limit <n>]  Summarize logged status directory scans offline " +
            "(1-1000 events, default 1000).",
        ["doctor"] = "doctor [--json]           Check worktree, index location and monitoring support.",
        ["index"] = "index inspect [--json]    Read version, object format, checksum and extensions.\nindex plan                Preview stat refresh eligibility without writing.\nindex verify              Compare index entries against git ls-files --stage -z.",
        ["verify"] = "verify [--full]            Compare cached status and index to Git, optionally bypass Git caches.",
        ["lock"] = "lock status               Probe index.lock without taking it over.\nlock wait                 Wait or preserve an abandoned lock, as for index writers.",
        ["cache"] = "cache invalidate          Forget all in-memory results.\ncache rebuild             Refresh the default machine-readable status, read-only.",
        ["check"] = "check -- <file>            Compare index, Windows open/list and Git status with/without caches.",
        ["snapshot"] = "snapshot                  Read last default status (porcelain v2 -z). May be stale.",
        ["explain"] = "explain -- <git args>     Preview command routing without executing the command.",
        ["capabilities"] = "capabilities [--json]     List acceleration candidates and service commands.",
        ["version"] = "version                   Print the FastGit version."
    };

    public static Result Overview() => Result.Text("""
        FastGit - Windows worktree and index accelerator

        Usage: fastgit [<git-options>] <command> [<args>]
               fastgit [-C <root>] self <command> [<args>]

        Git commands keep their native arguments. Eligible status, ls-files,
        diff, check-ignore, check-attr --cached and index refreshes use the
        local service. Other calls run Git.
        Use --no-optional-locks status for a read-only index check.
        Index writers wait for busy locks. Stable, abandoned locks are backed up.
        FASTGIT_LOCK_TIMEOUT_MS limits the wait (0 keeps native lock behavior).
        A nonempty FASTGIT_BYPASS skips acceleration, lock waits and recovery.

        fastgit help <git-command>     Git manual
        fastgit self --help            Service, diagnostics and index tools
        fastgit self explain -- <args> Preview routing, without executing Git
        """);

    public static Result? Local(Route route)
    {
        string[] args = route.Args;
        string tool = Command;
        if (args is [] or ["-h"] or ["--help"] or ["help"])
            return Result.Text($"Usage: {tool} <command> [<args>]\n\n" + string.Join('\n', Topics.Values) +
                "\n\nUse 'git status' for worktree changes. A nonempty FASTGIT_BYPASS runs native Git.");
        if (args[^1] is "--help" or "-h" && args[0] != "explain" ||
            args is ["help", _] or ["explain", "--help"] or ["explain", "-h"])
        {
            var topic = args[0] == "help" ? args[1] : args[0];
            if (Topics.TryGetValue(topic, out var help)) return Result.Text($"Usage: {tool} " + help);
        }
        if (args[0] is "logs" or "report") return LogCommand.Run(route);
        if (args is ["version"]) return Result.Text($"FastGit {Program.Version}");
        if (args is ["capabilities"] or ["capabilities", "--json"])
        {
            string[] commands = ["status", "ls-files", "diff", "diff-files", "diff-index",
                "check-ignore", "check-attr --cached", "update-index --refresh", "update-index --really-refresh"];
            if (args.Length == 1) return Result.Text("Candidates: " + string.Join(", ", commands) + "\nSelf: " + string.Join(", ", Topics.Keys));
            return Result.Text(System.Text.Json.JsonSerializer.Serialize(
                new Capabilities("win-x64", "git", commands, Topics.Keys.ToArray()), Reports.Default.Capabilities));
        }
        if (args is ["explain", "--", _, ..])
        {
            var target = Route.Parse(["-C", route.Root, .. args[2..]], route.Terminal);
            var blocked = Route.ContextBlocker(IndexLock.MayWrite(target));
            string mode = target.Operation switch
            {
                Operation.Forward when Git.InstallRoot != null &&
                    IndexLock.MayWrite(target) &&
                    blocked == null && Route.IsRoot(target.Root)
                    => "Native Git (can consult a warm daemon)",
                Operation.Forward => Git.InstallRoot == null
                    ? "Git passthrough" : "Native Git",
                Operation.Self => "FastGit management",
                _ => $"FastGit {target.Operation} candidate (runtime checks may delegate to Git)"
            };
            string write = target.Operation switch
            {
                Operation.Refresh => "explicit refresh",
                Operation.Status when target.OptionalLocks => "optional stat refresh",
                Operation.Forward => "determined by Git",
                _ => "none"
            };
            string reason = target.Operation == Operation.Forward &&
                blocked != null ? $"\nEnvironment override: {blocked}" : "";
            return Result.Text($"Route: {mode}\nIndex writes: {write}{reason}");
        }
        if (args is ["start" or "restart" or "stop" or "snapshot" or "verify"] or ["verify", "--full"]
            or ["check", "--", _] or ["doctor"] or ["doctor", "--json"]
            or ["stats" or "status"] or ["stats" or "status", "--json" or "--full"]
            or ["stats" or "status", "--json", "--full"] or ["stats" or "status", "--full", "--json"]
            or ["index", "inspect" or "verify" or "plan"] or ["index", "inspect", "--json"]
            or ["cache", "rebuild" or "invalidate"] or ["lock", "status" or "wait"])
            return null;
        if (args[0] == "stats")
            return Result.Failure($"usage: {tool} stats [--full] [--json]", 2);
        if (args[0] == "status")
            return Result.Failure($"'{tool} status' reports the service. Use 'git status' for worktree changes.", 2);
        return Result.Failure($"unknown management command or option. See '{tool} --help'.", 2);
    }
}
