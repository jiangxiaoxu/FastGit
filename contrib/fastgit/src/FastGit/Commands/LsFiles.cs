using System.Globalization;
using System.Text;

namespace FastGit;

internal static class LsFiles
{
    internal sealed class Options
    {
        public bool UseGit;
        public int FormatBytes;
        public int Abbrev;
        public bool Zero;
        public bool Stage;
        public bool Unmerged;
        public bool Tag;
        public bool Valid;
        public bool Deduplicate;
        public bool ErrorUnmatch;
        public readonly List<string> Paths = [];

        public bool FullWidth(int hashLength) => Abbrev == 0 || Abbrev >= hashLength * 2;
    }

    public static Options? Parse(string[] args, List<string>? globals = null)
    {
        var options = new Options { UseGit = globals?.Exists(x => x != "--no-replace-objects") == true };
        bool pathsOnly = false, format = false, expectFormat = false;
        foreach (string arg in args)
        {
            if (expectFormat || !pathsOnly && arg.StartsWith("--format=", StringComparison.Ordinal))
            {
                var spec = arg.AsSpan(expectFormat ? 0 : "--format=".Length);
                if (!IndexFormat(spec)) return null;
                options.FormatBytes = Encoding.UTF8.GetByteCount(spec);
                options.UseGit = format = true;
                expectFormat = false;
                continue;
            }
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
                    case "--format": expectFormat = true; break;
                    case "--no-abbrev": options.Abbrev = 0; break;
                    case var _ when arg.StartsWith("--abbrev=", StringComparison.Ordinal):
                        if (!int.TryParse(arg.AsSpan("--abbrev=".Length), NumberStyles.None,
                            CultureInfo.InvariantCulture, out options.Abbrev)) return null;
                        break;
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
            if (path.Length == 0 || path.StartsWith('/') || path.Contains('\\')
                || path.Contains("//", StringComparison.Ordinal))
                return null;
            if (path.AsSpan().ContainsAny(":*?[]"))
            {
                if (!IndexPathspec(path)) return null;
                options.UseGit = true;
                continue;
            }
            foreach (var component in path.AsSpan().Split('/'))
                if (path.AsSpan()[component] is "." or "..")
                    return null;
            options.Paths.Add(path);
        }
        if (expectFormat || format && (options.Stage || options.Tag ||
            options.Deduplicate)) return null;
        options.Stage |= options.Unmerged;
        // Only full object names are independent of the object database.
        // Recheck the actual hash width when the index is available.
        if (!options.Stage && !format) options.Abbrev = 0;
        if (!options.FullWidth(20)) return null;
        // Git 的 -v 也显示标记, 但只有 -t 和 stage 模式会取消 --deduplicate.
        options.Deduplicate &= !options.Stage && !options.Tag;
        options.Tag |= options.Valid;
        return options;
    }

    // Git matches the original argument, including any global literal
    // policy. Exclude attr magic and paths that need repository discovery.
    private static bool IndexPathspec(string path)
    {
        if (path.StartsWith(":(", StringComparison.Ordinal))
        {
            int end = path.IndexOf(')');
            if (end < 3) return false;
            var magic = path.AsSpan(2, end - 2);
            bool glob = false, literal = false;
            foreach (var word in magic.Split(','))
            {
                switch (magic[word])
                {
                    case "top" or "icase" or "exclude": break;
                    case "glob": glob = true; break;
                    case "literal": literal = true; break;
                    default: return false;
                }
            }
            if (glob && literal) return false;
            path = path[(end + 1)..];
        }
        else if (path is [':', '/' or '!' or '^', ..]) path = path[2..];
        return GitPath.IsSimplePathspec(path);
    }

    // Keep the same escape boundaries as show_ce_fmt. Object sizes,
    // EOL and attribute fields read inputs outside the index.
    private static bool IndexFormat(ReadOnlySpan<char> format)
    {
        for (int i = 0; i < format.Length; i++)
        {
            if (format[i] != '%') continue;
            if (++i == format.Length) return false;
            if (format[i] is '%' or 'n') continue;
            if (format[i] == 'x' && i + 2 < format.Length &&
                char.IsAsciiHexDigit(format[i + 1]) && char.IsAsciiHexDigit(format[i + 2]))
            {
                i += 2;
                continue;
            }
            int end = format[i..].IndexOf(')');
            if (end < 0 || format.Slice(i, end + 1) is not ("(objectmode)" or
                "(objectname)" or "(objecttype)" or "(stage)" or "(path)")) return false;
            i += end;
        }
        return true;
    }

    public static byte[]? Render(GitIndex index, string[] args, bool quotePath = true) =>
        Parse(args) is { } options ? Render(index, options, quotePath) : null;

    public static byte[]? Render(GitIndex index, Options options, bool quotePath)
    {
        if (options.UseGit || !options.FullWidth(index.HashLength)) return null;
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
