using System.Numerics;
using static System.Buffers.Binary.BinaryPrimitives;

namespace FastGit;

internal static class UntrackedCache
{
    private const int StatSize = 9 * sizeof(uint);
    private const int ExcludeStats = 2 * StatSize;

    // null 表示原样保留. 只有 stat 刷新才可沿用旧 index 中目录和暂存路径的对应关系.
    public static byte[]? Replacement(ReadOnlySpan<byte> payload, int hashLength, DateTime? baseline)
    {
        int cursor = 0;
        int identLength = GitIndex.ReadVariableInt(payload, ref cursor, payload.Length);
        int fixedBytes = ExcludeStats + sizeof(uint) + 2 * hashLength;
        if (identLength > payload.Length - cursor - fixedBytes - 2 || payload[^1] != 0)
            throw new InvalidDataException("Invalid Git index UNTR header.");
        int stats = cursor + identLength;
        int exclude = stats + fixedBytes;
        int nameLength = payload[exclude..^1].IndexOf((byte)0);
        if (nameLength < 0)
            throw new InvalidDataException("Invalid Git index UNTR exclude name.");
        int tree = exclude + nameLength + 1;

        if (baseline is { Kind: DateTimeKind.Utc } modified &&
            ReadUInt32BigEndian(payload[(stats + ExcludeStats)..]) == 0 &&
            payload.Slice(exclude, nameLength).SequenceEqual(".gitignore"u8))
        {
            long seconds = new DateTimeOffset(modified).ToUnixTimeSeconds();
            if (seconds is > 0 and <= uint.MaxValue &&
                OlderThan(payload.Slice(stats, ExcludeStats), seconds) &&
                CanRetainTree(payload[tree..^1], hashLength, seconds))
                return null;
        }

        // 按 dir.c 的无 root 格式保留 ident/dir_flags/exclude_per_dir. 删除整个扩展会
        // 永久关闭由 update-index --untracked-cache 启用的缓存.
        byte[] empty = payload[..(tree + 1)].ToArray();
        empty.AsSpan(stats, ExcludeStats).Clear();
        empty.AsSpan(stats + ExcludeStats + sizeof(uint), 2 * hashLength).Clear();
        empty[^1] = 0;
        return empty;
    }

    // Git 的 match_stat_data_racy 会重查与旧 index 同秒或更晚的目录.
    // 推进 index 时间可能解除这项保护, 即使 UNTR 和磁盘上的 stat 完全相同.
    private static bool OlderThan(ReadOnlySpan<byte> stats, long seconds)
    {
        for (int offset = 8; offset < stats.Length; offset += StatSize)
            if (ReadUInt32BigEndian(stats[offset..]) >= seconds)
                return false;
        return true;
    }

    private static bool CanRetainTree(ReadOnlySpan<byte> data, int hashLength, long seconds)
    {
        if (data.IsEmpty) return false;
        int cursor = 0;
        int count;
        ulong[]? named = null;
        try
        {
            // write_one_dir 按深度优先顺序写出节点. 只计待访问节点, 不递归或解码路径.
            count = GitIndex.ReadVariableInt(data, ref cursor, data.Length / 3);
            int pending = 1;
            for (int i = 0; i < count; i++)
            {
                if (pending == 0) return false;
                int files = GitIndex.ReadVariableInt(data, ref cursor, data.Length - cursor);
                int children = GitIndex.ReadVariableInt(data, ref cursor, count - i - pending);
                pending += children - 1;
                int length = data[cursor..].IndexOf((byte)0);
                if (length < 0 || (i == 0) != (length == 0)) return false;
                cursor += length + 1;
                if (files == 0) continue;
                named ??= new ulong[(count + 63) / 64];
                named[i / 64] |= 1UL << (i % 64);
                for (int j = 0; j < files; j++)
                {
                    length = data[cursor..].IndexOf((byte)0);
                    if (length <= 0) return false;
                    cursor += length + 1;
                }
            }
            if (pending != 0) return false;
        }
        catch (InvalidDataException) { return false; }

        // 三份 EWAH 分别标记 valid, check_only 和 exclude_oid. 只有 valid 节点
        // 存储 stat, .gitignore 的 OID 可属于无效目录, 两个序列独立紧排.
        int valid = ReadBitmap(data, ref cursor, count, named);
        if (valid <= 0 || ReadBitmap(data, ref cursor, count) != 0) return false;
        int oids = ReadBitmap(data, ref cursor, count);
        if (oids < 0 || (long)valid * StatSize + (long)oids * hashLength != data.Length - cursor)
            return false;
        return OlderThan(data.Slice(cursor, valid * StatSize), seconds);
    }

    // 统计置位数并检查记录边界. 目录上限约束解压后的字数, 不按外部声明的宽度分配.
    private static int ReadBitmap(ReadOnlySpan<byte> data, ref int cursor, int count,
        ReadOnlySpan<ulong> required = default)
    {
        var map = data[cursor..];
        if (map.Length < 12) return -1;
        int bits = ReadInt32BigEndian(map);
        int words = ReadInt32BigEndian(map[4..]);
        if (bits < 0 || bits > count || words < 1 || words > (map.Length - 12) / 8)
            return -1;

        int limit = (bits + 63) / 64;
        int position = 0, last = 0, expanded = 0, total = 0;
        ulong word = 0;
        while (position < words)
        {
            last = position;
            ulong marker = ReadUInt64BigEndian(map[(8 + 8 * position++)..]);
            uint run = (uint)(marker >> 1);
            int literals = (int)(marker >> 33);
            if (literals > words - position || run + (long)literals > limit - expanded)
                return -1;
            for (int i = 0; i < (int)run + literals; i++)
            {
                word = i < run ? ((marker & 1) == 0 ? 0UL : ulong.MaxValue)
                    : ReadUInt64BigEndian(map[(8 + 8 * position++)..]);
                if (!required.IsEmpty && (required[expanded] & ~word) != 0) return -1;
                total += BitOperations.PopCount(word);
                expanded++;
            }
        }
        if (expanded != limit || bits % 64 != 0 && word >> (bits % 64) != 0 ||
            !required.IsEmpty && required[expanded..].ContainsAnyExcept(0UL) ||
            ReadInt32BigEndian(map[(8 + 8 * words)..]) != last)
            return -1;
        cursor += 12 + 8 * words;
        return total;
    }
}
