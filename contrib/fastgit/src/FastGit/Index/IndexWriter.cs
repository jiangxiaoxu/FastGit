using System.Buffers;
using System.ComponentModel;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;
using static System.Buffers.Binary.BinaryPrimitives;

namespace FastGit;

internal enum WriteResult { Written, Busy, Unavailable, Changed }

internal sealed record PublishedIndex(byte[] Data, FileIdentity? Previous,
    FileIdentity? Identity);

internal readonly record struct StatUpdate(
    IndexEntry Entry,
    uint CTimeSeconds,
    uint CTimeNanoseconds,
    uint MTimeSeconds,
    uint MTimeNanoseconds,
    uint Size);

internal static class IndexWriter
{
    private static readonly IComparer<IndexEntry> ByOffset =
        Comparer<IndexEntry>.Create(static (x, y) => x.Offset.CompareTo(y.Offset));

    // 调用方负责核实内容和 racy 条目. validate 还须检查旧 index mtime 和工作区基线.
    public static WriteResult Commit(string indexPath, GitIndex index, out PublishedIndex? published,
        IReadOnlyList<StatUpdate> updates, Func<bool> validate)
    {
        published = null;
        if (updates.Count == 0)
            throw new ArgumentException("An index refresh requires stat updates.", nameof(updates));

        indexPath = Path.GetFullPath(indexPath);
        using var output = IndexLock.TryCreate(indexPath + ".lock",
            out bool busy);
        if (output == null)
            return busy ? WriteResult.Busy : WriteResult.Unavailable;

        bool committed = false;
        try
        {
            if (!Matches(indexPath, index.Data) || !validate())
                return WriteResult.Changed;

            byte[] data = Serialize(index, updates);
            RandomAccess.Write(output, data, fileOffset: 0);
            RandomAccess.FlushToDisk(output);
            if (!validate() || !Matches(indexPath, index.Data, out var previous))
                return WriteResult.Changed;

            var result = new PublishedIndex(data, previous, Identify(output));
            // 发布和回滚都在同一独占句柄上完成, 防止恢复逻辑把仍在写入的锁当成遗留锁.
            IndexLock.RenameOpenFile(output, indexPath, replace: true);
            committed = true;
            published = result;
            return WriteResult.Written;
        }
        finally
        {
            if (!committed)
                IndexLock.Discard(output);
        }
    }

    // File IDs are evidence for renewal. Failure to read one must not
    // prevent a refresh that has passed both byte and worktree checks.
    private static FileIdentity? Identify(SafeFileHandle handle)
    {
        try { return FileIdentity.Read(handle); }
        catch (Win32Exception) { return null; }
    }

    internal static bool Matches(string path, ReadOnlySpan<byte> baseline) =>
        Matches(path, baseline, out _);

    // index.skipHash 可让校验尾部全零. 比较全部原始字节, 无需再分配一份大型索引.
    internal static bool Matches(string path, ReadOnlySpan<byte> baseline,
        out FileIdentity? identity, FileShare share = FileShare.Read)
    {
        identity = null;
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, share,
                bufferSize: 1, FileOptions.SequentialScan);
            if (file.Length != baseline.Length)
                return false;

            var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
            try
            {
                while (!baseline.IsEmpty)
                {
                    int read = file.Read(buffer.AsSpan(0, Math.Min(buffer.Length, baseline.Length)));
                    if (read == 0 || !baseline[..read].SequenceEqual(buffer.AsSpan(0, read)))
                        return false;
                    baseline = baseline[read..];
                }
                identity = Identify(file.SafeFileHandle);
                return true;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        catch (FileNotFoundException)
        {
            return false;
        }
    }

    public static byte[] Serialize(GitIndex index, IReadOnlyList<StatUpdate> updates)
    {
        if (updates.Count == 0)
            return index.Data.ToArray();

        byte[] data = CopyForRefresh(index);
        foreach (var update in updates)
        {
            var entry = update.Entry;
            int position = Array.BinarySearch(index.Entries, entry, ByOffset);
            if (position < 0 || index.Entries[position] != entry)
                throw new InvalidDataException("Stat update does not belong to this Git index.");
            if (entry.Stage != 0 || entry.IntentToAdd || entry.SkipWorktree || entry.Mode is not (0x81a4 or 0x81ed))
                throw new NotSupportedException("Only regular stage-zero files can be refreshed.");

            var stat = data.AsSpan(entry.Offset, 40);
            WriteUInt32BigEndian(stat, update.CTimeSeconds);
            WriteUInt32BigEndian(stat[4..], update.CTimeNanoseconds);
            WriteUInt32BigEndian(stat[8..], update.MTimeSeconds);
            WriteUInt32BigEndian(stat[12..], update.MTimeNanoseconds);
            // Git for Windows 的 lstat 将 dev/ino/uid/gid 置零. 保留中间的暂存 mode.
            stat[16..24].Clear();
            stat[28..36].Clear();
            WriteUInt32BigEndian(stat[36..], update.Size);
        }

        if (index.ChecksumPresent)
        {
            var body = data.AsSpan(0, data.Length - index.HashLength);
            var trailer = data.AsSpan(body.Length);
            if (index.HashLength == 20)
                SHA1.HashData(body, trailer);
            else
                SHA256.HashData(body, trailer);
        }
        return data;
    }

    private static byte[] CopyForRefresh(GitIndex index)
    {
        int length = index.Data.Length;
        ReadOnlySpan<byte> untracked = default;
        foreach (var extension in index.Extensions)
        {
            switch (extension.Signature)
            {
                case "TREE" or "REUC" or "IEOT" or "EOIE":
                    break;
                case "UNTR":
                    untracked = EmptyUntrackedCache(
                        index.Data.Slice(extension.Offset + 8,
                            extension.Length), index.HashLength);
                    length -= extension.Length - untracked.Length;
                    break;
                case "FSMN":
                    // 不继承 Git 的有效位图或伪造 token. 下次由 Git 自行建立监视基线.
                    length -= 8 + extension.Length;
                    break;
                default:
                    throw new NotSupportedException($"Cannot refresh Git index extension {extension.Signature}.");
            }
        }

        if (length == index.Data.Length && untracked.IsEmpty)
            return index.Data.ToArray();

        byte[] data = new byte[length];
        int cursor = index.Extensions[0].Offset;
        index.Data[..cursor].CopyTo(data);
        using var headers = IncrementalHash.CreateHash(index.HashLength == 20 ? HashAlgorithmName.SHA1 : HashAlgorithmName.SHA256);
        foreach (var extension in index.Extensions)
        {
            if (extension.Signature == "FSMN")
                continue;

            ReadOnlySpan<byte> payload = extension.Signature == "UNTR" ? untracked :
                index.Data.Slice(extension.Offset + 8, extension.Length);
            var target = data.AsSpan(cursor, 8 + payload.Length);
            index.Data.Slice(extension.Offset, 4).CopyTo(target);
            WriteInt32BigEndian(target[4..], payload.Length);
            payload.CopyTo(target[8..]);
            // 条目偏移不变. EOIE 仅对前面各扩展的 8 字节头求摘要, 与 index.skipHash 无关.
            if (extension.Signature == "EOIE")
                headers.GetHashAndReset(target[12..]);
            else
                headers.AppendData(target[..8]);
            cursor += target.Length;
        }
        return data;
    }

    private static byte[] EmptyUntrackedCache(ReadOnlySpan<byte> payload, int hashLength)
    {
        // index mtime 前移后, 旧缓存中与旧 index 同秒的目录和忽略规则可能被误判为有效.
        // 按 Git dir.c 的无 root 格式重置, 保留 ident/dir_flags/exclude_per_dir.
        // 直接删除 UNTR 会永久关闭由 update-index --untracked-cache 启用的缓存.
        const int StatBytes = 2 * 9 * sizeof(uint);
        int cursor = 0;
        int identLength = GitIndex.ReadVariableInt(payload, ref cursor, payload.Length);
        int fixedBytes = StatBytes + sizeof(uint) + 2 * hashLength;
        if (identLength > payload.Length - cursor - fixedBytes - 2 || payload[^1] != 0)
            throw new InvalidDataException("Invalid Git index UNTR header.");
        int stats = cursor + identLength;
        int exclude = stats + fixedBytes;
        int nameLength = payload[exclude..^1].IndexOf((byte)0);
        if (nameLength < 0)
            throw new InvalidDataException("Invalid Git index UNTR exclude name.");

        byte[] empty = payload[..(exclude + nameLength + 2)].ToArray();
        empty.AsSpan(stats, StatBytes).Clear();
        empty.AsSpan(stats + StatBytes + sizeof(uint), 2 * hashLength).Clear();
        empty[^1] = 0;
        return empty;
    }
}
