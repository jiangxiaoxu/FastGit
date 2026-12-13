namespace FastGit;

// 独立渲染无分支头的机器输出. 长格式, 分支头和重命名选项用 Git 建立逐参数快照.
internal sealed record StatusRequest(string Mode, StatusFormat? Format, bool Nul)
{
    public static bool Supports(string[] args) =>
        args.TakeWhile(x => x != "--").All(x => x is
        "-s" or "--short" or "-b" or "--branch" or "-sb" or "-bs" or "--long" or "--show-stash" or
        "--no-ahead-behind" or "--ignore-submodules=dirty" or
        "-z" or "--porcelain" or "--porcelain=v1" or "--porcelain=v2" or "--renames" or "--no-renames" or
        "--untracked-files" or "--untracked-files=all" or "--untracked-files=no" or "--untracked-files=normal" or
        "-u" or "-uall" or "-uno" or "-unormal" or "--ignored" or "--ignored=matching" or "--ignored=traditional");

    public static StatusRequest Parse(string[] args, string defaultMode, bool terminal)
    {
        string mode = defaultMode;
        bool nul = false, exact = false;
        StatusFormat? format = null;
        foreach (string arg in args)
        {
            switch (arg)
            {
                case "--untracked-files": case "--untracked-files=all": case "-u": case "-uall": mode = "all"; break;
                case "--untracked-files=no": case "-uno": mode = "no"; break;
                case "--untracked-files=normal": case "-unormal": mode = "normal"; break;
                case "-z": nul = true; break;
                case "--porcelain": case "--porcelain=v1": Set(StatusFormat.V1); break;
                case "--porcelain=v2": Set(StatusFormat.V2); break;
                case "--short": case "-s": Set(StatusFormat.Short); break;
                default: exact = true; break;
            }
        }
        if (nul) format ??= StatusFormat.V1;
        if (format == StatusFormat.Short && (terminal || nul)) exact = true;
        return new(mode, exact ? null : format, nul);

        void Set(StatusFormat value)
        {
            if (format.HasValue && format != value) exact = true;
            format = value;
        }
    }
}
