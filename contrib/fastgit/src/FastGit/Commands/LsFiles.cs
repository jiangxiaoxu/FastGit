using System.Text;

namespace FastGit;

internal static class LsFiles
{
    private sealed class Options
    {
        public bool Zero;
        public bool Stage;
        public bool Unmerged;
        public bool Tag;
        public bool Valid;
        public bool Deduplicate;
        public bool ErrorUnmatch;
        public readonly List<string> Paths = [];
    }

    public static bool Supports(string[] args) => Parse(args) is not null;

    private static Options? Parse(string[] args)
    {
        var options = new Options();
        bool pathsOnly = false;
        foreach (string arg in args)
        {
            if (!pathsOnly && arg.StartsWith('-'))
            {
                switch (arg)
                {
                    case "--": pathsOnly = true; break;
                    case "--cached" or "--full-name": break;
                    case "--stage": options.Stage = true; break;
                    case "--unmerged": options.Unmerged = true; break;
                    case "--deduplicate": options.Deduplicate = true; break;
                    case "--error-unmatch": options.ErrorUnmatch = true; break;
                    case "-": return null;
                    default:
                        foreach (char flag in arg.AsSpan(1))
                        {
                            switch (flag)
                            {
                                case 'c': break;
                                case 's': options.Stage = true; break;
                                case 'u': options.Unmerged = true; break;
                                case 't': options.Tag = true; break;
                                case 'v': options.Valid = true; break;
                                case 'z': options.Zero = true; break;
                                default: return null;
                            }
                        }
                        break;
                }
                continue;
            }

            // 只接受从仓库根目录开始的普通路径. 复杂 pathspec 由 Git 解析.
            string path = arg.Replace(Path.DirectorySeparatorChar, '/');
            if (path is "." or "./")
            {
                options.Paths.Add("");
                continue;
            }
            if (path.StartsWith("./", StringComparison.Ordinal))
                path = path[2..];
            if (path.Length == 0 || path.StartsWith('/') || path.AsSpan().ContainsAny(":\\*?[]")
                || path.Contains("//", StringComparison.Ordinal))
                return null;
            foreach (var component in path.AsSpan().Split('/'))
                if (path.AsSpan()[component] is "." or "..")
                    return null;
            options.Paths.Add(path);
        }
        options.Stage |= options.Unmerged;
        // Git 的 -v 也显示标记, 但只有 -t 和 stage 模式会取消 --deduplicate.
        options.Deduplicate &= !options.Stage && !options.Tag;
        options.Tag |= options.Valid;
        return options;
    }

    public static byte[]? Render(GitIndex index, string[] args, bool quotePath = true)
    {
        var options = Parse(args);
        if (options is null)
            return null;
        var ranges = Select(index.Entries, options);
        if (ranges is null)
            return null;

        // 先计算精确长度, 再直接写入最终缓冲区. 大索引无需为每条记录创建格式化字符串.
        int fixedSize = 1 + (options.Tag ? 2 : 0) + (options.Stage ? 10 + index.HashLength * 2 : 0);
        long size = 0;
        IEnumerable<int> rows = Rows(index.Entries, ranges, options);
        foreach (int row in rows)
        {
            string path = index.Entries[row].Path;
            size += fixedSize + Encoding.UTF8.GetByteCount(options.Zero ? path : GitPath.Quote(path, quotePath));
        }
        if (size > Array.MaxLength)
            return null;

        byte[] output = GC.AllocateUninitializedArray<byte>((int)size);
        int pos = 0;
        foreach (int row in rows)
        {
            ref readonly var entry = ref index.Entries[row];
            if (options.Tag)
            {
                char tag = entry.Stage != 0 ? 'M' : entry.SkipWorktree ? 'S' : 'H';
                output[pos++] = (byte)(options.Valid && entry.AssumeValid ? char.ToLowerInvariant(tag) : tag);
                output[pos++] = (byte)' ';
            }
            if (options.Stage)
            {
                for (int shift = 15; shift >= 0; shift -= 3)
                    output[pos++] = (byte)('0' + ((entry.Mode >> shift) & 7));
                output[pos++] = (byte)' ';
                if (!Convert.TryToHexStringLower(index.ObjectId(entry), output.AsSpan(pos), out int written))
                    throw new InvalidOperationException("The object ID exceeds the ls-files buffer.");
                pos += written;
                output[pos++] = (byte)' ';
                output[pos++] = (byte)('0' + entry.Stage);
                output[pos++] = (byte)'\t';
            }
            string path = options.Zero ? entry.Path : GitPath.Quote(entry.Path, quotePath);
            pos += Encoding.UTF8.GetBytes(path, output.AsSpan(pos));
            output[pos++] = options.Zero ? (byte)0 : (byte)'\n';
        }
        return output;
    }

    private static List<(int Start, int End)>? Select(IndexEntry[] entries, Options options)
    {
        if (options.Paths.Count == 0)
            return [(0, entries.Length)];

        var ranges = new List<(int Start, int End)>();
        foreach (string path in options.Paths)
        {
            int before = ranges.Count;
            if (path.Length == 0)
                Add(0, entries.Length);
            else
            {
                bool directory = path.EndsWith('/');
                string name = directory ? path[..^1] : path;
                int i = LowerBound(entries, name);
                while (i < entries.Length && entries[i].Path == name)
                {
                    if (!directory || entries[i].Mode == 0xe000) // Gitlink 也接受尾部的 '/'.
                        Add(i, i + 1);
                    i++;
                }

                // '/' 的下一个字节是 '0'. 仅取 name/ 的连续区间, 排除 name.txt 等相似项.
                Add(LowerBound(entries, name + "/"), LowerBound(entries, name + "0"));
            }
            if (options.ErrorUnmatch && before == ranges.Count)
                return null; // 由 Git 保留原生错误, 部分输出和退出码.
        }
        ranges.Sort();
        return ranges;

        void Add(int start, int end)
        {
            if (options.ErrorUnmatch && options.Unmerged)
                while (start < end && entries[start].Stage == 0)
                    start++;
            if (start < end)
                ranges.Add((start, end));
        }
    }

    private static int LowerBound(IndexEntry[] entries, string path)
    {
        int start = 0, end = entries.Length;
        while (start < end)
        {
            int mid = start + (end - start) / 2;
            if (GitPath.Compare(entries[mid].Path, path) < 0)
                start = mid + 1;
            else
                end = mid;
        }
        return start;
    }

    private static IEnumerable<int> Rows(IndexEntry[] entries, List<(int Start, int End)> ranges, Options options)
    {
        int cursor = 0;
        string? previous = null;
        foreach (var (start, end) in ranges)
        {
            // 路径参数可以重复或重叠. 每个索引条目只访问一次, 保留索引顺序及冲突阶段.
            for (cursor = Math.Max(cursor, start); cursor < end; cursor++)
            {
                if (options.Unmerged && entries[cursor].Stage == 0)
                    continue;
                if (options.Deduplicate && previous == entries[cursor].Path)
                    continue;
                previous = entries[cursor].Path;
                yield return cursor;
            }
        }
    }
}
