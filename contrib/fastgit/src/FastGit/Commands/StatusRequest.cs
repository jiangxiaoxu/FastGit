namespace FastGit;

internal enum StatusOutput { Records, WithHeaders, Exact }

// The printer, directory scope and display environment must agree even
// when a later option resets an earlier one. Keep the original argv for Git.
internal sealed record StatusRequest(string? Mode, StatusFormat? Format, bool Nul,
    StatusOutput Output)
{
    public bool HasPaths { get; private init; }
    public bool Ordinary { get; private init; }
    public bool ExplicitPolicy { get; private init; }
    public bool MayUseColumns { get; private init; }
    public bool MachineReadable => Format is StatusFormat.V1 or StatusFormat.V2;

    // Same named modes and common boolean spellings as
    // parse_untracked_setting_name(). Pass other values through to Git.
    private static string? Untracked(string value) => value switch
    {
        "all" or "normal" => value,
        _ => value.ToLowerInvariant() switch
        {
            "false" or "off" or "no" or "0" or "" => "no",
            "true" or "on" or "yes" or "1" => "normal",
            _ => null
        }
    };

    internal static bool AcceptConfig(string setting, ref string? mode)
    {
        int equals = setting.IndexOf('=');
        if (equals < 0) return false;
        string value = setting[(equals + 1)..];
        switch (setting[..equals].ToLowerInvariant())
        {
            case "status.showuntrackedfiles":
                mode = Untracked(value);
                return mode != null;
            case "status.short" or "status.branch" or "status.showstash" or
                "status.aheadbehind" or "core.quotepath":
                return value.ToLowerInvariant() is "true" or "false" or
                    "on" or "off" or "yes" or "no" or "1" or "0";
            default: return false;
        }
    }

    public static StatusRequest? Parse(string[] args, bool optionalLocks, bool terminal,
        bool explicitPolicy, string? defaultMode = null)
    {
        string? mode = defaultMode, ignored = null, submodules = null;
        StatusFormat? format = null;
        bool nul = false, paths = false, branch = false, stash = false;
        bool verbose = false, renames = false, forceLong = false;
        bool? columns = null;
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg == "--")
            {
                paths |= i + 1 < args.Length;
                break;
            }
            if (!arg.StartsWith('-') || arg == "-")
            {
                if (!GitPath.IsSimplePathspec(arg)) return null;
                paths = true;
                continue;
            }
            if (arg[1] != '-')
            {
                for (int j = 1; j < arg.Length; j++)
                {
                    switch (arg[j])
                    {
                        case 's': Set(StatusFormat.Short); break;
                        case 'b': branch = true; break;
                        case 'z': nul = true; break;
                        case 'v': verbose = true; break;
                        // Optional values consume the rest of the token.
                        case 'u':
                            mode = j + 1 == arg.Length ? "all" : Untracked(arg[(j + 1)..]);
                            if (mode == null) return null;
                            j = arg.Length;
                            break;
                        case 'M': renames = true; j = arg.Length; break;
                        default: return null;
                    }
                }
                continue;
            }
            switch (arg)
            {
                case "--untracked-files": mode = "all"; break;
                case "--no-untracked-files": mode = defaultMode; break;
                case var _ when arg.StartsWith("--untracked-files=", StringComparison.Ordinal):
                    mode = Untracked(arg["--untracked-files=".Length..]);
                    if (mode == null) return null;
                    break;
                case "--null": nul = true; break;
                case "--no-null": nul = false; break;
                case "--porcelain" or "--porcelain=v1" or "--porcelain=1": Set(StatusFormat.V1); break;
                case "--porcelain=v2" or "--porcelain=2": Set(StatusFormat.V2); break;
                case "--short": Set(StatusFormat.Short); break;
                case "--long": Set(null); forceLong = true; break;
                case "--no-short" or "--no-porcelain" or "--no-long": Set(null); break;
                case "--branch": branch = true; break;
                case "--no-branch": branch = false; break;
                case "--show-stash": stash = true; break;
                case "--no-show-stash": stash = false; break;
                case "--ahead-behind" or "--no-ahead-behind": break;
                case "--verbose": verbose = true; break;
                case "--no-verbose": verbose = false; break;
                case "--column": columns = true; break;
                case "--no-column": columns = false; break;
                case "--ignored" or "--ignored=traditional": ignored = "traditional"; break;
                case "--ignored=matching": ignored = "matching"; break;
                case "--ignored=no": ignored = "no"; break;
                case "--no-ignored": ignored = null; break;
                case "--ignore-submodules" or "--ignore-submodules=all" or
                    "--ignore-submodules=untracked" or "--ignore-submodules=none" or
                    "--ignore-submodules=dirty": submodules = arg; break;
                case "--no-ignore-submodules": submodules = null; break;
                case "--renames" or "--no-renames" or "--find-renames":
                    renames = true;
                    break;
                default:
                    if (arg.StartsWith("--find-renames=", StringComparison.Ordinal)) renames = true;
                    else if (arg.StartsWith("--column=", StringComparison.Ordinal)) columns = true;
                    else return null;
                    break;
            }
        }
        // Match finalize_deferred_config(). A short -z request still
        // uses the short printer, including its own color and quoting.
        if (nul && forceLong || ignored == "matching" && mode == "no") return null;
        if (nul) format ??= StatusFormat.V1;
        if (format == null && (verbose || terminal && columns == true)) return null;
        if ((optionalLocks || paths) &&
            submodules is not (null or "--ignore-submodules=dirty")) return null;

        bool policy = explicitPolicy || submodules != null || ignored == "no";
        bool exact = paths || ignored is not (null or "no") || submodules != null || renames ||
            columns != null || format == null || format == StatusFormat.Short && (terminal || nul);
        var output = StatusOutput.Records;
        if (exact) output = StatusOutput.Exact;
        else if (branch || stash)
            output = format == StatusFormat.V2 ? StatusOutput.WithHeaders : StatusOutput.Exact;
        return new(mode, format, nul, output)
        {
            HasPaths = paths,
            Ordinary = !paths && ignored is null or "no",
            ExplicitPolicy = policy,
            MayUseColumns = format == null && columns != false
        };

        void Set(StatusFormat? value)
        {
            format = value;
            forceLong = false;
        }
    }
}
