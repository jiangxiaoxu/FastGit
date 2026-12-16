using System.Text;

namespace FastGit;

internal static class GitPath
{
    // Git matches the original arguments. Only admit relative paths
    // and glob magic, never additional inputs such as attr.
    internal static bool IsSimplePathspec(string arg)
    {
        ReadOnlySpan<char> path = arg;
        if (path.StartsWith(":(glob)")) path = path[":(glob)".Length..];
        else if (path.StartsWith(":(top,glob)")) path = path[":(top,glob)".Length..];
        if (path.IsEmpty || path[0] == '/' || path.ContainsAny(':', '\\'))
            return false;
        foreach (var part in path.Split('/'))
            if (path[part] is ".." || path[part].Equals(".git", StringComparison.OrdinalIgnoreCase))
                return false;
        return true;
    }

    // Git 按 UTF-8 字节排序. UTF-16 中的高代理项应排在所有 BMP 字符之后.
    public static int Compare(string left, string right)
    {
        int i = left.AsSpan().CommonPrefixLength(right.AsSpan());
        if (i == left.Length || i == right.Length)
            return left.Length - right.Length;

        static int Order(char c) => char.IsHighSurrogate(c) ? 0x10000 + c : c;
        return Order(left[i]) - Order(right[i]);
    }

    public static string Quote(string path, bool quotePath = true)
    {
        ReadOnlySpan<char> chars = path;
        if (quotePath ? !chars.ContainsAnyExceptInRange(' ', '~') && !chars.ContainsAny('"', '\\')
            : !chars.ContainsAnyInRange('\0', '\x1f') && !chars.ContainsAny('"', '\\', '\x7f'))
            return path;

        var result = new StringBuilder(path.Length + 2).Append('"');
        Span<byte> utf8 = stackalloc byte[4];
        Span<char> utf16 = stackalloc char[2];
        foreach (var rune in path.EnumerateRunes())
        {
            switch (rune.Value)
            {
                case '"': result.Append("\\\""); break;
                case '\\': result.Append("\\\\"); break;
                case '\a': result.Append("\\a"); break;
                case '\b': result.Append("\\b"); break;
                case '\t': result.Append("\\t"); break;
                case '\n': result.Append("\\n"); break;
                case '\v': result.Append("\\v"); break;
                case '\f': result.Append("\\f"); break;
                case '\r': result.Append("\\r"); break;
                default:
                    if (rune.Value is >= ' ' and <= '~')
                    {
                        result.Append((char)rune.Value);
                        break;
                    }
                    if (!rune.IsAscii && !quotePath)
                    {
                        result.Append(utf16[..rune.EncodeToUtf16(utf16)]);
                        break;
                    }

                    // core.quotePath 按每个 UTF-8 字节生成三位八进制转义.
                    int count = rune.EncodeToUtf8(utf8);
                    foreach (byte b in utf8[..count])
                    {
                        result.Append('\\')
                              .Append((char)('0' + (b >> 6)))
                              .Append((char)('0' + ((b >> 3) & 7)))
                              .Append((char)('0' + (b & 7)));
                    }
                    break;
            }
        }
        return result.Append('"').ToString();
    }
}
