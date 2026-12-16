namespace FastGit;

// 独立渲染无分支头的机器输出. 长格式, 分支头和重命名选项用 Git 建立逐参数快照.
internal sealed record StatusRequest(string? Mode, StatusFormat? Format, bool Nul,
    bool Ordinary, bool ExplicitPolicy)
{
    // Only long format uses column.status. Git decides automatic
    // column layout and terminal width from the real stdout handle.
    public static bool MayUseColumns(string[] args)
    {
        bool longFormat = true;
        foreach (string arg in args)
        {
            if (arg == "--") break;
            if (arg == "--long") longFormat = true;
            else if (arg is "--short" or "-s" or "-sb" or "-bs" or
                "-z" or "--porcelain" or "--porcelain=v1" or
                "--porcelain=v2") longFormat = false;
        }
        return longFormat;
    }

    public static StatusRequest? Parse(string[] args, bool optionalLocks, bool terminal, bool literal)
    {
        string? mode = null;
        bool wholeTree = !args.Contains("--");
        bool nul = false, exact = !wholeTree, ignored = false, policy = literal;
        StatusFormat? format = null;
        foreach (string arg in args)
        {
            if (arg == "--") break;
            switch (arg)
            {
                case "--untracked-files": case "--untracked-files=all": case "-u": case "-uall": mode = "all"; break;
                case "--untracked-files=no": case "-uno": mode = "no"; break;
                case "--untracked-files=normal": case "-unormal": mode = "normal"; break;
                case "-z": nul = true; break;
                case "--porcelain": case "--porcelain=v1": Set(StatusFormat.V1); break;
                case "--porcelain=v2": Set(StatusFormat.V2); break;
                case "--short": case "-s": Set(StatusFormat.Short); break;
                case "--ignored" or "--ignored=matching" or "--ignored=traditional":
                    ignored = exact = true;
                    break;
                case "--ignore-submodules" or "--ignore-submodules=all" or
                    "--ignore-submodules=untracked" or "--ignore-submodules=none" or "--ignored=no"
                    when !optionalLocks && wholeTree:
                case "--ignore-submodules=dirty":
                    // Keep explicit policies in the exact key. They can
                    // override both global and per-submodule settings.
                    policy = exact = true;
                    break;
                case "-b" or "--branch" or "-sb" or "-bs" or "--long" or "--show-stash" or
                    "--no-ahead-behind" or "--renames" or "--no-renames":
                    exact = true;
                    break;
                default: return null;
            }
        }
        if (nul) format ??= StatusFormat.V1;
        if (format == StatusFormat.Short && (terminal || nul)) exact = true;
        return new(mode, exact ? null : format, nul, wholeTree && !ignored, policy);

        void Set(StatusFormat value)
        {
            if (format.HasValue && format != value) exact = true;
            format = value;
        }
    }
}
