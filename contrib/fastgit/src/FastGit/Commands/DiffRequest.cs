namespace FastGit;

// Keep the original argv for Git and the cache key. The parsed fields
// describe what can change the answer and whether Git may refresh stat.
internal sealed record DiffRequest(string? Revision, bool Cached, bool Nul, bool ExitCode)
{
    public static DiffRequest? Parse(string command, string[] args, bool optionalLocks)
    {
        bool listing = false, quiet = false, cached = false, nul = false, exitCode = false;
        string? revision = null;
        int i = 0;
        for (; i < args.Length && args[i] != "--"; i++)
        {
            switch (args[i])
            {
                case "--name-only" or "--name-status" or "--raw": listing = true; break;
                case "--quiet": quiet = true; break;
                case "--exit-code": exitCode = true; break;
                case "--cached" or "--staged": cached = true; break;
                case "-z": nul = true; break;
                case "--no-renames" or "--no-ext-diff" or "--no-textconv" or
                    "--full-index" or "--no-abbrev" or "--ita-invisible-in-index" or
                    "--diff-filter=ADMTU": break;
                default:
                    if (revision != null || (args[i] != "HEAD" && !Git.IsFullObjectId(args[i])))
                        return null;
                    revision = args[i];
                    break;
            }
        }

        if (!listing && !quiet) return null;
        if (command == "diff" && !cached && optionalLocks) return null;
        // Without a revision Git can infer --no-index from two operands.
        // Either may refer to stdin or to a path outside the worktree.
        if (command == "diff" && revision == null && args.Length == i + 3) return null;
        // Accept object IDs only for a delimited, machine-readable
        // worktree comparison. The repository verifies the commit on a miss.
        if (revision is not (null or "HEAD") &&
            (command != "diff" || cached || quiet || !nul || i == args.Length))
            return null;
        for (i++; i < args.Length; i++)
            if (!GitPath.IsSimplePathspec(args[i])) return null;
        return new(revision, cached, nul, quiet || exitCode);
    }
}
