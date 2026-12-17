namespace FastGit;

// Keep the original argv for Git and the cache key. The parsed fields
// describe what can change the answer and whether Git may refresh stat.
internal sealed record DiffRequest(string? Revision, bool Cached, bool Nul, bool ExitCode)
{
    public static DiffRequest? Parse(string command, string[] args, bool optionalLocks)
    {
        // The plumbing commands default to raw records. Plain diff
        // defaults to a patch, which may invoke textconv or a driver.
        bool listing = command is "diff-index" or "diff-files";
        bool quiet = false, cached = false, nul = false, exitCode = false;
        string? revision = null;
        int i = 0;
        for (; i < args.Length && args[i] != "--"; i++)
        {
            switch (args[i])
            {
                case "--name-only" or "--name-status" or "--raw": listing = true; break;
                case "--quiet": quiet = true; break;
                case "--exit-code": exitCode = true; break;
                case "--cached" when command != "diff-files":
                case "--staged" when command == "diff": cached = true; break;
                case "-z": nul = true; break;
                case "--no-renames" or "--no-ext-diff" or "--no-textconv" or
                    "--full-index" or "--no-abbrev" or "--abbrev" or
                    "--ita-invisible-in-index" or "--ita-visible-in-index" or
                    "--no-color" or "--color=never" or "--find-renames" or "-M" or
                    "--ignore-submodules" or "--ignore-submodules=all" or
                    "--ignore-submodules=none" or "--ignore-submodules=dirty" or
                    "--ignore-submodules=untracked": break;
                case "--diff-filter" when i + 1 < args.Length && IsFilter(args[i + 1]):
                    i++;
                    break;
                default:
                    string arg = args[i];
                    if (arg.StartsWith("--diff-filter=", StringComparison.Ordinal) &&
                        IsFilter(arg.AsSpan("--diff-filter=".Length))) break;
                    if (arg.StartsWith("--abbrev=", StringComparison.Ordinal) &&
                        !arg.AsSpan("--abbrev=".Length).ContainsAnyExceptInRange('0', '9')) break;
                    if (arg.StartsWith("--find-renames=", StringComparison.Ordinal) ||
                        arg.StartsWith("-M", StringComparison.Ordinal)) break;
                    if (revision != null || (args[i] != "HEAD" && !Git.IsFullObjectId(args[i])))
                        return null;
                    revision = args[i];
                    break;
            }
        }

        if (!listing && !quiet) return null;
        if (command == "diff-files" && revision != null ||
            command == "diff-index" && revision == null) return null;
        if (command == "diff" && !cached && optionalLocks) return null;
        // Without a revision Git can infer --no-index from two operands.
        // Either may refer to stdin or to a path outside the worktree.
        if (command == "diff" && revision == null && args.Length == i + 3) return null;
        // A delimited, full object ID must name a commit (or a tree
        // for a staged comparison). Check its type before running Git.
        if (revision is not (null or "HEAD") &&
            (i == args.Length || !cached && (command != "diff" || quiet || !nul)))
            return null;
        for (i++; i < args.Length; i++)
            if (!GitPath.IsSimplePathspec(args[i])) return null;
        return new(revision, cached, nul, quiet || exitCode);
    }

    private static bool IsFilter(ReadOnlySpan<char> classes) =>
        !classes.ContainsAnyExcept("ACDMRTUXBacdmrtuxb*");
}
