using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace FastGit;

internal readonly record struct IndexEntry(
    string Path,
    int Offset,
    uint Mode,
    int Stage,
    bool AssumeValid,
    bool SkipWorktree,
    bool IntentToAdd);

// Offset 指向扩展签名, Length 只计入 8 字节头之后的数据.
internal readonly record struct IndexExtension(string Signature, int Offset, int Length);

internal sealed class GitIndex
{
    private const int HeaderLength = 12;
    private const int StatLength = 40;
    private const int NameMask = 0x0fff;
    private const int Extended = 0x4000;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly SearchValues<char> InvalidNameChars = SearchValues.Create("\\:<>\"|?*");

    // Only the file prefix is valid. Capacity can outlive several reads.
    private readonly ArraySegment<byte> storage;
    public ReadOnlySpan<byte> Data => storage.AsSpan();
    public int Version { get; }
    public int HashLength { get; }
    public bool ChecksumPresent { get; }
    public IndexEntry[] Entries { get; }
    public IndexExtension[] Extensions { get; }

    private GitIndex(ArraySegment<byte> storage, int version, int hashLength,
        bool checksumPresent, IndexEntry[] entries, IndexExtension[] extensions)
    {
        this.storage = storage;
        Version = version;
        HashLength = hashLength;
        ChecksumPresent = checksumPresent;
        Entries = entries;
        Extensions = extensions;
    }

    public ReadOnlySpan<byte> ObjectId(IndexEntry entry) =>
        Data.Slice(entry.Offset + StatLength, HashLength);

    public static GitIndex Read(string indexPath, int hashLength = 20) =>
        Read(indexPath, hashLength, null, null, out _);

    // The delta shares names with the two indexes and cannot grow
    // beyond their union. A rename includes both paths.
    // Passing a retired snapshot transfers its storage even on failure.
    // No other reader may use it. The current snapshot stays immutable,
    // including any arrays shared with the retired snapshot.
    public GitIndex ReadChanged(string indexPath,
        out HashSet<string> changed, GitIndex? spare = null) =>
        Read(indexPath, HashLength, this, spare, out changed!);

    private static GitIndex Read(string indexPath, int hashLength,
        GitIndex? previous, GitIndex? spare, out HashSet<string>? changed)
    {
        using var file = new FileStream(indexPath, FileMode.Open,
            FileAccess.Read, FileShare.Read | FileShare.Delete, 1,
            FileOptions.SequentialScan);
        var identity = previous == null ? default :
            FileIdentity.Read(file.SafeFileHandle);
        var result = Read(file, hashLength, previous, spare, out changed);

        // Git may replace the file while the old handle is still readable.
        if (previous != null && FileIdentity.At(indexPath) != identity)
            throw new IOException("Git index changed while reading.");
        return result;
    }

    // The caller owns the handle and checks its version against Git's
    // before accepting the snapshot. Never reopen a path during this read.
    internal static GitIndex Read(FileStream file, int hashLength,
        GitIndex? previous, GitIndex? spare, out HashSet<string>? changed)
    {
        if (previous != null && previous.HashLength != hashLength)
            throw new InvalidDataException("Git index object ID length changed.");
        file.Position = 0;
        long length = file.Length;
        if (length > Array.MaxLength)
            throw new NotSupportedException(
                "Git index exceeds the maximum buffer size.");
        var bytes = spare?.storage.Array;
        if (bytes == null || bytes == previous?.storage.Array ||
            bytes.Length < length)
        {
            // Allow small extension changes without reallocating a
            // multi-megabyte index on the next turn.
            long capacity = length < 1024 * 1024 ? length :
                Math.Min(length + 8192, Array.MaxLength);
            bytes = GC.AllocateUninitializedArray<byte>((int)capacity);
        }
        var storage = new ArraySegment<byte>(bytes, 0, (int)length);
        file.ReadExactly(storage.AsSpan());
        return Parse(storage, hashLength, previous, spare?.Entries, out changed);
    }

    // 保留原始缓冲区, 对象 ID 和扩展直接引用其中的字节. 调用方不得再改动 data.
    public static GitIndex Parse(byte[] data, int hashLength = 20) =>
        Parse(data, hashLength, null, null, out _);

    private static GitIndex Parse(ArraySegment<byte> storage, int hashLength,
        GitIndex? previous, IndexEntry[]? spare, out HashSet<string>? changed)
    {
        ReadOnlySpan<byte> data = storage.AsSpan();
        if (hashLength is not (20 or 32))
            throw new NotSupportedException($"Unsupported Git object ID length {hashLength}.");
        if (data.Length < HeaderLength + hashLength ||
            !data[..4].SequenceEqual("DIRC"u8))
            throw new InvalidDataException("Invalid Git index header.");

        var body = data[..^hashLength];
        uint version = ReadUInt32BigEndian(body[4..]);
        if (version is < 2 or > 4)
            throw new NotSupportedException($"Unsupported Git index version {version}.");

        // 在分配条目数组之前检查计数. v4 至少有一个变长整数和 NUL, v2/v3 按条目起点对齐.
        uint count = ReadUInt32BigEndian(body[8..]);
        int fixedLength = StatLength + hashLength + 2;
        int minimum = version == 4 ? fixedLength + 2 : (fixedLength + 8) & ~7;
        if (count > (body.Length - HeaderLength) / minimum)
            throw new InvalidDataException("Git index entry count exceeds the file size.");

        bool checksumPresent = VerifyChecksum(body, data[body.Length..]);
        if (spare == previous?.Entries || spare?.Length != count)
            spare = null;
        if (previous != null && version == previous.Version &&
            count == previous.Entries.Length &&
            previous.TryReuseEntries(body, spare, out var reused, out changed))
        {
            var updated = ReadExtensions(body, previous.EntriesEnd,
                hashLength, (int)version, reused);
            return new GitIndex(storage, (int)version, hashLength,
                checksumPresent, reused, updated);
        }

        var entries = spare ?? new IndexEntry[(int)count];
        int end = ReadEntries(body, (int)version, fixedLength, entries);
        var extensions = ReadExtensions(body, end, hashLength, (int)version, entries);

        // split index 允许开头的一组空路径. 优先由 link 扩展触发回退.
        if (entries.Length != 0 && entries[0].Path.Length == 0)
            throw new InvalidDataException("Empty Git index path without a split index.");

        var index = new GitIndex(storage, (int)version, hashLength,
            checksumPresent, entries, extensions);
        changed = previous?.ChangedPaths(index);
        return index;
    }

    private int EntriesEnd => Extensions.Length == 0
        ? Data.Length - HashLength : Extensions[0].Offset;

    private bool TryReuseEntries(ReadOnlySpan<byte> body, IndexEntry[]? spare,
        out IndexEntry[] entries, out HashSet<string> changed)
    {
        entries = Entries;
        changed = new(StringComparer.Ordinal);
        int end = EntriesEnd;
        if (body.Length < end) return false;

        // Keep both arrays in rotation across alternating mode-only and
        // extension-only writes. Without a spare, copy lazily below.
        if (spare != null)
        {
            Entries.CopyTo(spare, 0);
            entries = spare;
        }

        // Skip whole runs of identical entries. Only locate the entry
        // containing the first differing byte in each run.
        int first = 0, position = HeaderLength;
        while (position < end)
        {
            position += body[position..end].CommonPrefixLength(
                Data[position..end]);
            if (position == end) break;

            int limit = Entries.Length;
            while (first + 1 < limit)
            {
                int mid = first + (limit - first) / 2;
                if (Entries[mid].Offset <= position) first = mid;
                else limit = mid;
            }

            var old = Entries[first];
            int next = limit == Entries.Length ? end : Entries[limit].Offset;
            int flags = old.Offset + StatLength + HashLength;
            // Only stat and object ID may differ. This also proves that
            // every v4 path still has the same prefix and predecessor.
            if (position >= flags || !body[flags..next].SequenceEqual(
                    Data[flags..next]))
                return false;

            changed.Add(old.Path);
            // All stat and OID bytes participate in the delta. Only the
            // mode is also needed in the decoded entry.
            uint mode = ReadMode(body[old.Offset..next], old.Offset);
            if (mode != old.Mode)
            {
                if (entries == Entries) entries = (IndexEntry[])Entries.Clone();
                entries[first] = old with { Mode = mode };
            }
            first = limit;
            position = next;
        }
        return true;
    }

    // Offsets, v4 prefix encoding and padding can change on insertion.
    // Compare decoded paths in Git order and all persisted fields.
    private HashSet<string> ChangedPaths(GitIndex current)
    {
        var changed = new HashSet<string>(StringComparer.Ordinal);
        int i = 0, j = 0;
        while (i < Entries.Length || j < current.Entries.Length)
        {
            int order = i == Entries.Length ? 1 :
                j == current.Entries.Length ? -1 :
                GitPath.Compare(Entries[i].Path, current.Entries[j].Path);
            if (order < 0)
                changed.Add(Entries[i++].Path);
            else if (order > 0)
                changed.Add(current.Entries[j++].Path);
            else
            {
                var old = Entries[i++];
                var entry = current.Entries[j++];
                if (!Fields(old).SequenceEqual(current.Fields(entry)))
                    changed.Add(entry.Path);
            }
        }
        return changed;
    }

    private ReadOnlySpan<byte> Fields(IndexEntry entry)
    {
        int length = StatLength + HashLength;
        int flags = ReadUInt16BigEndian(Data[(entry.Offset + length)..]);
        length += (flags & Extended) != 0 ? 4 : 2;
        return Data.Slice(entry.Offset, length);
    }

    // The delta includes both sides of every rename and every change
    // in stage count. Reject any movement: a helper still sends its
    // original slot numbers and its path history is indexed by them.
    internal byte[]? ChangedSlots(GitIndex next, HashSet<string> changed)
    {
        if (HashLength != next.HashLength || Entries.Length != next.Entries.Length) return null;
        var mask = new byte[(Entries.Length + 7) / 8];
        int before = 0, after = 0;
        foreach (string path in changed)
        {
            if (FindStages(Entries, path, ref before).Length != 1 ||
                FindStages(next.Entries, path, ref after).Length != 1 || before != after)
                return null;
            int pos = before - 1;
            mask[pos >> 3] |= (byte)(1 << (pos & 7));
        }
        return mask;
    }

    // The two indexes bound this delta and already own the names.
    // Skip stat-only edits even when Git also staged structural changes.
    internal IReadOnlyList<PathChange>? DirectoryChanges(GitIndex next, HashSet<string> changed)
    {
        if (HashLength != next.HashLength) return null;
        int before = 0, after = 0;
        int delta = next.Entries.Length - Entries.Length;
        var dirty = new List<PathChange>(Math.Min(changed.Count, Math.Abs(delta)));
        foreach (string path in changed)
        {
            var old = FindStages(Entries, path, ref before);
            var current = FindStages(next.Entries, path, ref after);
            if (old.IsEmpty && current.IsEmpty) return null;
            delta -= current.Length - old.Length;
            if (old.Length == current.Length && SameDirectoryInput(old, next, current))
                continue;
            dirty.Add(new(path, old.IsEmpty ? ChangeKind.Added :
                current.IsEmpty ? ChangeKind.Removed : ChangeKind.Modified));
        }
        return delta == 0 ? dirty : null;
    }

    // Consecutive edits usually arrive in index order. The cursor is a
    // hint only. A sparse or unordered set can seek either way.
    private static ReadOnlySpan<IndexEntry> FindStages(IndexEntry[] entries,
        string path, ref int cursor)
    {
        if (cursor == entries.Length || entries[cursor].Path != path)
        {
            int first = 0, last = entries.Length;
            while (first < last)
            {
                int mid = first + ((last - first) >> 1);
                if (GitPath.Compare(entries[mid].Path, path) < 0)
                    first = mid + 1;
                else
                    last = mid;
            }
            cursor = first;
        }
        int start = cursor;
        while (cursor < entries.Length && entries[cursor].Path == path) cursor++;
        return entries.AsSpan(start, cursor - start);
    }

    private bool SameDirectoryInput(ReadOnlySpan<IndexEntry> old, GitIndex next,
        ReadOnlySpan<IndexEntry> current)
    {
        string path = old[0].Path;
        var name = path.AsSpan(path.LastIndexOf('/') + 1);
        const StringComparison cmp = StringComparison.OrdinalIgnoreCase;
        bool rule = name.Equals(".gitignore", cmp) || name.Equals(".gitattributes", cmp) ||
            name.Equals(".gitmodules", cmp);
        for (int i = 0; i < old.Length; i++)
        {
            ref readonly var a = ref old[i];
            ref readonly var b = ref current[i];
            if (((a.Mode ^ b.Mode) & 0xf000) != 0 || a.Stage != b.Stage ||
                a.AssumeValid != b.AssumeValid || a.SkipWorktree != b.SkipWorktree ||
                a.IntentToAdd != b.IntentToAdd ||
                ((rule || a.Mode == 0xe000) && !ObjectId(a).SequenceEqual(next.ObjectId(b))))
                return false;
        }
        return true;
    }

    private static bool VerifyChecksum(ReadOnlySpan<byte> body, ReadOnlySpan<byte> expected)
    {
        if (!expected.ContainsAnyExcept((byte)0))
            return false; // index.skipHash

        Span<byte> actual = stackalloc byte[expected.Length];
        if (expected.Length == 20)
            SHA1.HashData(body, actual);
        else
            SHA256.HashData(body, actual);
        if (!actual.SequenceEqual(expected))
            throw new InvalidDataException("Git index checksum mismatch.");
        return true;
    }

    private static uint ReadMode(ReadOnlySpan<byte> entry, int offset)
    {
        uint mode = ReadUInt32BigEndian(entry[24..]);
        if (mode == 0x4000)
            throw new NotSupportedException(
                "Sparse directory entries require Git.");
        if (mode is not (0x81a4 or 0x81ed or 0xa000 or 0xe000))
            throw new InvalidDataException(
                $"Invalid Git index mode at {offset}.");
        return mode;
    }

    private static int ReadEntries(ReadOnlySpan<byte> body, int version, int fixedLength, IndexEntry[] entries)
    {
        int position = HeaderLength;
        ReadOnlySpan<byte> previous = default;
        byte[] buffer = [];

        for (int i = 0; i < entries.Length; i++)
        {
            int offset = position;
            var entry = body[offset..];
            if (entry.Length < fixedLength)
                throw new InvalidDataException($"Truncated Git index entry at {offset}.");

            uint mode = ReadMode(entry, offset);

            int flags = ReadUInt16BigEndian(entry[(fixedLength - 2)..]);
            int stage = (flags >> 12) & 3;
            int extra = 0;
            position += fixedLength;
            if ((flags & Extended) != 0)
            {
                if (version == 2 || body.Length - position < 2)
                    throw new InvalidDataException($"Invalid extended flags at {offset}.");
                extra = ReadUInt16BigEndian(body[position..]);
                if ((extra & ~0x6000) != 0)
                    throw new NotSupportedException($"Unknown Git index flags at {offset}.");
                position += 2;
            }

            int prefix = version == 4 ? previous.Length - ReadVariableInt(body, ref position, previous.Length) : 0;
            int suffixLength = body[position..].IndexOf((byte)0);
            int length = prefix + suffixLength;
            if (suffixLength < 0 || (flags & NameMask) != Math.Min(length, NameMask))
                throw new InvalidDataException($"Invalid Git index path length at {offset}.");
            if (length > 3 * 32767)
                throw new NotSupportedException("Git index path exceeds the Windows path limit.");

            var suffix = body.Slice(position, suffixLength);
            position += suffixLength + 1;
            // v4 共享前缀可能在 UTF-8 字符中间结束. 先按无符号字节比较, 再覆盖前一条的后缀.
            int order = previous[prefix..].SequenceCompareTo(suffix);
            if (order > 0 || (order == 0 && length != 0 &&
                (entries[i - 1].Stage == 0 || entries[i - 1].Stage >= stage)))
                throw new InvalidDataException($"Unordered or duplicate Git index entry at {offset}.");

            if (version == 4)
            {
                if (buffer.Length < length)
                    Array.Resize(ref buffer, Math.Max(length, Math.Max(256, buffer.Length * 2)));
                suffix.CopyTo(buffer.AsSpan(prefix));
                previous = buffer.AsSpan(0, length);
            }
            else
            {
                int padding = (offset - position) & 7;
                if (body.Length - position < padding || body.Slice(position, padding).ContainsAnyExcept((byte)0))
                    throw new InvalidDataException($"Invalid Git index padding at {offset}.");
                position += padding;
                previous = suffix;
            }

            string path = length == 0 ? string.Empty : order == 0 ? entries[i - 1].Path : DecodePath(previous, offset);
            entries[i] = new IndexEntry(path, offset, mode, stage, (flags & 0x8000) != 0,
                (extra & 0x4000) != 0, (extra & 0x2000) != 0);
        }
        return position;
    }

    internal static int ReadVariableInt(ReadOnlySpan<byte> body, ref int position, int maxValue)
    {
        // Git OFS_DELTA 每遇到一个后续字节, 先给已解码的高位加一.
        long result = 0;
        while ((uint)position < (uint)body.Length)
        {
            int value = body[position++];
            result = (result << 7) + (value & 0x7f);
            if (result > maxValue)
                break;
            if (value < 0x80)
                return (int)result;
            result++;
        }
        throw new InvalidDataException("Invalid Git variable-length integer.");
    }

    private static string DecodePath(ReadOnlySpan<byte> bytes, int offset)
    {
        string path;
        try
        {
            path = Utf8.GetString(bytes);
        }
        catch (DecoderFallbackException error)
        {
            throw new NotSupportedException($"Non-UTF-8 Git index path at {offset}.", error);
        }

        var name = path.AsSpan();
        if (name.Length > 32767 || name.ContainsAny(InvalidNameChars) || name.ContainsAnyInRange('\0', '\x1f'))
            throw new NotSupportedException($"Unsupported Windows path at {offset}.");
        foreach (var range in name.Split('/'))
        {
            var component = name[range];
            if (component.IsEmpty || component is "." or ".." || component.Equals(".git", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Invalid Git index path at {offset}.");
            if (component[^1] is ' ' or '.' || component.Equals("git~1", StringComparison.OrdinalIgnoreCase) ||
                IsDeviceName(component))
                throw new NotSupportedException($"Ambiguous Windows path at {offset}.");
        }
        return path;
    }

    private static bool IsDeviceName(ReadOnlySpan<char> component)
    {
        if (component.Length < 3 || (component[0] | 32) is not ('a' or 'c' or 'l' or 'n' or 'p'))
            return false;

        int dot = component.IndexOf('.');
        var stem = (dot < 0 ? component : component[..dot]).TrimEnd(' ');
        const StringComparison ignoreCase = StringComparison.OrdinalIgnoreCase;
        return stem.Length switch
        {
            3 => stem.Equals("aux", ignoreCase) || stem.Equals("con", ignoreCase) ||
                 stem.Equals("nul", ignoreCase) || stem.Equals("prn", ignoreCase),
            4 => stem[3] is >= '1' and <= '9' or '\u00b9' or '\u00b2' or '\u00b3' &&
                 (stem[..3].Equals("com", ignoreCase) || stem[..3].Equals("lpt", ignoreCase)),
            6 => stem.Equals("conin$", ignoreCase),
            7 => stem.Equals("conout$", ignoreCase),
            _ => false
        };
    }

    private static IndexExtension[] ReadExtensions(ReadOnlySpan<byte> body, int start, int hashLength,
        int version, IndexEntry[] entries)
    {
        List<IndexExtension> extensions = [];
        for (int offset = start; offset < body.Length;)
        {
            var header = body[offset..];
            if (header.Length < 8 || ReadUInt32BigEndian(header[4..]) > header.Length - 8)
                throw new InvalidDataException($"Truncated Git index extension at {offset}.");

            string signature = Encoding.Latin1.GetString(header[..4]);
            if (header[0] is < (byte)'A' or > (byte)'Z')
                throw new NotSupportedException($"Required Git index extension {signature} needs Git.");
            if (signature is "TREE" or "REUC" or "UNTR" or "FSMN" or "IEOT" or "EOIE" &&
                extensions.Any(extension => extension.Signature == signature))
                throw new InvalidDataException($"Duplicate Git index extension {signature}.");
            int length = (int)ReadUInt32BigEndian(header[4..]);
            var payload = header.Slice(8, length);
            if (signature == "EOIE")
            {
                if (length != 4 + hashLength || header.Length != 8 + length || ReadUInt32BigEndian(payload) != start)
                    throw new InvalidDataException("Invalid Git index EOIE offset or size.");
                using var hash = IncrementalHash.CreateHash(hashLength == 20 ? HashAlgorithmName.SHA1 : HashAlgorithmName.SHA256);
                foreach (var extension in extensions)
                    hash.AppendData(body.Slice(extension.Offset, 8));
                if (!payload[4..].SequenceEqual(hash.GetHashAndReset()))
                    throw new InvalidDataException("Git index extension header checksum mismatch.");
            }
            else if (signature == "IEOT")
            {
                VerifyOffsetTable(payload, body, entries, version, hashLength);
            }
            extensions.Add(new IndexExtension(signature, offset, length));
            offset += 8 + length;
        }
        return extensions.ToArray();
    }

    private static void VerifyOffsetTable(ReadOnlySpan<byte> payload, ReadOnlySpan<byte> body,
        IndexEntry[] entries, int version, int hashLength)
    {
        if (payload.Length < 12 || (payload.Length - 4) % 8 != 0)
            throw new InvalidDataException("Invalid Git index IEOT size.");
        if (ReadUInt32BigEndian(payload) != 1)
            throw new NotSupportedException("Unsupported Git index IEOT version.");

        int first = 0;
        for (int i = 4; i < payload.Length; i += 8)
        {
            uint offset = ReadUInt32BigEndian(payload[i..]);
            uint count = ReadUInt32BigEndian(payload[(i + 4)..]);
            if (first == entries.Length || offset != entries[first].Offset || count > entries.Length - first)
                throw new InvalidDataException("Invalid Git index IEOT block.");

            // Git 可并行读取 IEOT 块, 因此每块首个路径必须可以独立解码.
            if (version == 4 && first > 0)
            {
                int flags = (int)offset + StatLength + hashLength;
                int position = flags + ((ReadUInt16BigEndian(body[flags..]) & Extended) != 0 ? 4 : 2);
                int previousLength = Utf8.GetByteCount(entries[first - 1].Path);
                if (ReadVariableInt(body, ref position, previousLength) != previousLength)
                    throw new InvalidDataException("Compressed Git index path crosses an IEOT block.");
            }
            first += (int)count;
        }
        if (first != entries.Length)
            throw new InvalidDataException("Incomplete Git index IEOT coverage.");
    }
}
