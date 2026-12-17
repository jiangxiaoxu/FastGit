namespace FastGit;

// Accept only argv queries. Git parses options even after a positional
// argument, so option-like file names require an explicit delimiter.
internal static class PathQuery
{
    public static bool Accepts(string command, ReadOnlySpan<string> args) =>
        command switch
        {
            "check-ignore" => Ignore(args),
            "check-attr" => Attributes(args),
            _ => false
        };

    private static bool Ignore(ReadOnlySpan<string> args)
    {
        bool quiet = false, verbose = false, nonMatching = false;
        while (args is [var flag, ..] && flag.StartsWith('-') && flag != "--")
        {
            switch (flag)
            {
                case "--quiet": quiet = true; break;
                case "--verbose": verbose = true; break;
                case "--non-matching": nonMatching = true; break;
                default:
                    // -z requires --stdin for check-ignore.
                    if (flag.Length == 1 || flag.AsSpan(1).ContainsAnyExcept('q', 'v', 'n'))
                        return false;
                    quiet |= flag.Contains('q');
                    verbose |= flag.Contains('v');
                    nonMatching |= flag.Contains('n');
                    break;
            }
            args = args[1..];
        }
        return (!nonMatching || verbose) && (!quiet || !verbose) && Paths(args, quiet);
    }

    private static bool Attributes(ReadOnlySpan<string> args)
    {
        bool cached = false, all = false;
        while (args is [var flag, ..] && flag.StartsWith('-') && flag != "--")
        {
            if (flag == "--cached") cached = true;
            else if (flag == "--all") all = true;
            else if (flag.Length > 1 && !flag.AsSpan(1).ContainsAnyExcept('a', 'z'))
                all |= flag.Contains('a');
            else return false;
            args = args[1..];
        }
        if (!cached || args.IsEmpty) return false;
        if (all) return Paths(args);

        // Without --, Git treats exactly one argument as an attribute.
        int count = args.IndexOf("--");
        if (count < 0) count = 1;
        if (count == 0) return false;
        foreach (string name in args[..count])
            if (name.Length == 0 || name[0] == '-' ||
                name.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
                return false;
        return Paths(args[count..]);
    }

    private static bool Paths(ReadOnlySpan<string> args, bool single = false)
    {
        bool delimited = args is ["--", ..];
        if (delimited) args = args[1..];
        if (args.IsEmpty || single && args.Length != 1) return false;
        foreach (string path in args)
            if (!delimited && path.StartsWith('-') || path.StartsWith(':') ||
                !GitPath.IsSimplePathspec(path)) return false;
        return true;
    }
}

internal sealed partial class Repository
{
    private Result? ReadPathQuery(Route route,
        out (string Request, string? Names)? cacheKey)
    {
        cacheKey = null;
        if (!watch!.CanRetainWorktree || watch.IndexStamp == default ||
            File.Exists(Path.Combine(layout.CommonDir, "objects", "info", "alternates")))
            return null;
        // Validate the complete index before Git can touch a shared index
        // or expand a sparse directory. The name survey skips gitlinks.
        var current = Index;
        bool ignore = route.Command == "check-ignore";
        if (ignore && current.HasGitlinks) return null;
        string key = ExactKey(route);
        if (exact.TryGetValue((key, null), out var cached))
        {
            hits++;
            return cached;
        }

        // --cached still reads system, global and info/attributes rules.
        // Capture their contents before Git starts, as for ignore rules.
        if (!ignore)
        {
            long remaining = IgnoreInputs.ReadLimit;
            foreach (string path in layout.AttributePaths)
                if (File.Exists(path) && !git.IgnoreInputs.Remember(path, ref remaining))
                    return null;
        }
        misses++;
        var result = git.Query(null, null, [.. Git.DiskOptions, route.Command, .. route.Args],
            checkNames: ignore);
        if (result.Error.Length != 0 || result.Code != 0 && !(ignore && result.Code == 1) ||
            result.Output.Length > 256 * 1024 * 1024) return null;
        if (result.Output.Length <= 16 * 1024 * 1024)
            cacheKey = (key, null);
        return result;
    }
}
