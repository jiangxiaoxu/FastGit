namespace FastGit;

internal sealed record Route(string Root, string[] Args)
{
    public bool Passive => Args is ["stop" or "stats" or "status", ..];

    // Recognize only the launcher's management syntax. Git gets the
    // original argument vector, including every global option and -C.
    public static Route? Parse(string[] args)
    {
        int i = 0;
        while (i < args.Length)
        {
            if (args[i] == "-C" && i + 1 < args.Length) i += 2;
            else if (args[i] is "--no-optional-locks" or "--no-pager" or "-P") i++;
            else break;
        }

        bool help = args.AsSpan(i) is ["help", "self"];
        if (!help && (i == args.Length || args[i] != "self"))
            return null;

        // Resolve the directory only after finding "self". A bad path
        // on a regular Git invocation must produce Git's own diagnostic.
        var cwd = Environment.CurrentDirectory;
        for (int j = 0; j < i; j++)
        {
            if (args[j] != "-C") continue;
            string dir = args[++j];
            if (dir.Length > 0)
                cwd = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir, cwd));
        }
        return new(cwd, help ? ["--help"] : args[(i + 1)..]);
    }

    public static bool IsRoot(string cwd) =>
        Directory.Exists(Path.Combine(cwd, ".git")) || File.Exists(Path.Combine(cwd, ".git"));

    // Only management and the native lock coordinator use these checks.
    private static bool AllowedSetting(string name, string? value) =>
        name switch
        {
            "GIT_EDITOR" or "GIT_SEQUENCE_EDITOR" or "GIT_ASKPASS" or
            "GIT_SSH" or "GIT_SSH_COMMAND" or "GIT_SSH_VARIANT" or
            "GIT_ALLOW_PROTOCOL" or "GIT_CEILING_DIRECTORIES" or
            "GIT_TRACE2_EVENT" or "GIT_TRACE2_EVENT_NESTING" or "GIT_TRACE2_PERF" or
            "GIT_TRACE2_PARENT_SID" or "GIT_TRACE2_PARENT_NAME" => true,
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
            if (AllowedSetting(name, value) ||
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
