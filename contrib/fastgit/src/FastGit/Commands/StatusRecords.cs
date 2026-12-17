using System.Buffers;
using System.Globalization;
using System.Text;

namespace FastGit;

internal enum StatusFormat { V1, V2, Short }

internal sealed class StatusRecords
{
    internal const int ByteLimit = 64 * 1024 * 1024;
    private const int PathLimit = 128;

    // Prefix 包括路径前最后一个空格. v2 的模式, 对象 ID 和相似度按原文输出.
    private readonly record struct Change(string Prefix, string? Source);

    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly SearchValues<char> Hex = SearchValues.Create("0123456789abcdef");
    private static readonly IComparer<string> PathOrder = Comparer<string>.Create(GitPath.Compare);
    private readonly SortedDictionary<string, Change> _changes = new(PathOrder);
    private readonly HashSet<string> _renamePaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _others = [];
    private HashSet<string>? _directoryReplacements;
    private bool _hasWorktreeDestination;
    private int _hashWidth;
    private byte[]? _v2Z;
    private (bool Computed, string? Names) _untrackedKey;

    public bool HasUntracked => _others.Count > 0;
    public IReadOnlyList<string> Untracked => _others;
    // An exact, bounded identity for a Git-formatted untracked list.
    // A path cannot contain NUL. No lossy hash or path normalization.
    // This identity stays in memory. Fits() separately bounds the
    // compacted pathspec that actually goes on Git's command line.
    public string? UntrackedKey
    {
        get
        {
            // Cache an over-budget result too. A large list can survive
            // many requests without a single untracked change.
            if (!_untrackedKey.Computed)
                _untrackedKey = (true, BuildUntrackedKey());
            return _untrackedKey.Names;
        }
    }

    private string? BuildUntrackedKey()
    {
        // Reserve one UTF-16 code unit per terminator before joining.
        int remaining = 256 * 1024 - _others.Count;
        foreach (string path in _others)
        {
            if (path.Length > remaining) return null;
            remaining -= path.Length;
        }
        return string.Join('\0', _others);
    }

    public bool CanExpand => !HasDirectoryReplacements &&
        _changes.Values.All(c => c.Prefix[0] != 'u' &&
            c.Prefix[5] == 'N' && c.Prefix[3] is '.' or 'M');
    public bool HasDirectoryReplacements => _directoryReplacements != null;
    public bool Native { get; private set; }

    public IEnumerable<string> TrackedPaths(bool worktreeOnly = false)
    {
        foreach (var (path, change) in _changes)
        {
            if (worktreeOnly && change.Prefix[0] != 'u' &&
                change.Prefix[3] == '.') continue;
            yield return path;
            if (change.Source != null) yield return change.Source;
        }
    }

    // Stock Git also reports staged changes for the selected names.
    // Only the worktree column can invalidate a content match.
    internal void CollectModified(HashSet<string> requested, HashSet<string> modified)
    {
        if (HasUntracked) throw new NotSupportedException("unexpected untracked files");
        foreach (var (path, change) in _changes)
        {
            if (change.Prefix[0] == '1' && change.Prefix[3] == '.') continue;
            if (change.Prefix[0] != '1' || change.Prefix[3] != 'M' ||
                change.Prefix[5] != 'N' || !requested.Contains(path))
                throw new NotSupportedException("ambiguous clean filter status");
            modified.Add(path);
        }
    }

    public string[]? FormattingPaths(GitIndex index)
    {
        // A verified Git baseline is useful even without a writable stat
        // plan. Keep complex pairings and submodules with the full query.
        if (_directoryReplacements != null || !Native &&
            (!index.CanScopeStatus || !_changes.Values.All(CanFormat)))
            return null;
        if (_changes.Count + _others.Count == 0)
            return index.Entries.Length == 0 ? null : [index.Entries[0].Path];
        return Compact(TrackedPaths().Concat(_others), maxRoots: 512);

        // TrackedPaths includes both sides of a staged rename. Do not
        // narrow copies, conflicts or worktree rename candidates.
        static bool CanFormat(Change c) => c.Prefix[5] == 'N' &&
            (c.Prefix[0] == '1' && c.Prefix[3] is not ('A' or 'C' or 'R')
             || c.Prefix.StartsWith("2 R. ", StringComparison.Ordinal));
    }

    internal static bool Fits(HashSet<string> paths) => Fits(paths, PathLimit);

    private static bool Fits(HashSet<string> paths, int maxPaths) =>
        paths.Count <= maxPaths && paths.Sum(x => x.Length + 3) <= 16000;

    // Passing both a directory and a descendant makes Git descend
    // into a directory that normal status would otherwise fold.
    internal static void RemoveDescendants(HashSet<string> paths)
    {
        if (paths.Count < 2) return;
        var names = paths.GetAlternateLookup<ReadOnlySpan<char>>();
        paths.RemoveWhere(path =>
        {
            int slash = path.IndexOf('/');
            while (slash > 0)
            {
                if (names.Contains(path.AsSpan(0, slash))) return true;
                slash = path.IndexOf('/', slash + 1);
            }
            return false;
        });
    }

    // An explicit directory pathspec covers all its descendants. Retain
    // every root file and never expand an over-budget set to ".".
    internal static string[]? Compact(IEnumerable<string> source) => Compact(source, PathLimit);

    private static string[]? Compact(IEnumerable<string> source, int maxRoots)
    {
        var paths = new HashSet<string>(source, StringComparer.Ordinal);
        RemoveDescendants(paths);
        if (Fits(paths)) return [.. paths];
        // Git matches pathspecs linearly for each index entry. Prefer
        // fewer scopes, but keep literal names if widening saves none.
        var literals = paths.Count > PathLimit && paths.Count <= maxRoots ? paths : null;
        var parents = new HashSet<string>(StringComparer.Ordinal);
        foreach (string path in paths)
        {
            int slash = path.LastIndexOf('/');
            parents.Add(slash > 0 ? path[..slash] : path);
        }
        RemoveDescendants(parents);
        if (Fits(parents)) return [.. parents];
        var roots = new HashSet<string>(StringComparer.Ordinal);
        foreach (string path in parents)
        {
            int slash = path.IndexOf('/');
            roots.Add(slash > 0 ? path[..slash] : path);
        }
        if (literals != null && literals.Count == roots.Count && Fits(literals, maxRoots))
            return [.. literals];
        if (parents.Count > PathLimit && parents.Count == roots.Count && Fits(parents, maxRoots))
            return [.. parents];
        return Fits(roots, maxRoots) ? [.. roots] : null;
    }

    // Keep each mode's own directory folding. A later event can mutate
    // either snapshot, so only share immutable names and read-only bytes.
    public StatusRecords WithTracked(byte[] porcelain)
    {
        var next = Parse(porcelain);
        if (next.HasUntracked)
            throw new InvalidDataException("Unexpected untracked record.");
        if (HasUntracked)
        {
            next._others.AddRange(_others);
            next._untrackedKey = _untrackedKey;
            next._v2Z = null;
        }
        next.Native = true;
        return next;
    }

    public StatusRecords CopyTracked()
    {
        var copy = new StatusRecords
        {
            Native = Native,
            _hashWidth = _hashWidth,
            _directoryReplacements = _directoryReplacements,
            _hasWorktreeDestination = _hasWorktreeDestination,
            _v2Z = HasUntracked ? null : _v2Z
        };
        foreach (var (path, change) in _changes)
            copy._changes.Add(path, change);
        copy._renamePaths.UnionWith(_renamePaths);
        return copy;
    }

    public bool DirectoryReplacementChanged(List<PathChange> paths) =>
        _directoryReplacements != null &&
        paths.Any(change => _directoryReplacements.Contains(change.Path));

    public void ConfirmDeletions(string root)
    {
        _directoryReplacements = null;
        foreach (var (path, change) in _changes)
        {
            // 冲突记录的 D 是合并双方的状态, 并不表示工作树文件应当缺失.
            if (change.Prefix[0] == 'u' || change.Prefix[3] != 'D') continue;
            var probe = PathProbe.RequireMissing(Path.Combine(root, path),
                allowDirectory: true);
            if (probe.IsDirectory)
            {
                _directoryReplacements ??=
                    new(StringComparer.OrdinalIgnoreCase);
                _directoryReplacements.Add(path);
            }
        }
    }
    private StatusRecords() { }

    // 仅在 Git 确认 HEAD 与 index 一致时使用. 冲突, 暂存差异及特殊模式另行完整计算.
    public static StatusRecords FromWorktree(GitIndex index, WorktreeFiles files, RefreshPlan plan)
    {
        var result = new StatusRecords { Native = true };
        foreach (var (path, check) in plan.Dirty)
        {
            if (!files.TryFind(path, out var entry) || !files.IsRegular(entry))
                throw new NotSupportedException("non-regular worktree entry");
            if (check.Stamp != default)
            {
                if (!result.TrySetModified(index, entry, true))
                    throw new NotSupportedException("unsupported worktree change");
                continue;
            }
            string mode = entry.Mode == 0x81a4 ? "100644" : "100755";
            string oid = Convert.ToHexStringLower(index.ObjectId(entry));
            result._changes.Add(path, new Change($"1 .D N... {mode} {mode} 000000 {oid} {oid} ", null));
        }
        return result;
    }

    // 输入和 Render 返回的快照均视为只读. 普通 v2 -z 查询直接复用原始字节.
    public static StatusRecords Parse(byte[] porcelainV2Z)
    {
        var result = new StatusRecords { _v2Z = porcelainV2Z };
        ReadOnlySpan<byte> data = porcelainV2Z;
        while (!data.IsEmpty)
        {
            var line = Take(ref data);
            if (line.StartsWith("? "u8))
            {
                string other = Decode(line[2..]);
                if (result._others.Count != 0 && GitPath.Compare(result._others[^1], other) >= 0)
                    throw new InvalidDataException("Unordered or duplicate untracked status path.");
                result._others.Add(other);
                continue;
            }

            string record = Decode(line);
            int start = result.ValidateHeader(record);
            string path = record[start..];
            if (record[0] != 'u' && record[3] is 'A' or 'C' or 'R')
                result._hasWorktreeDestination = true;
            string? source = null;
            if (record[0] == '2')
            {
                source = Decode(Take(ref data));
                result._renamePaths.Add(source);
                result._renamePaths.Add(path);
            }

            if (!result._changes.TryAdd(path, new Change(record[..start], source)))
                throw new InvalidDataException("Duplicate tracked status path.");
        }
        return result;
    }

    private static ReadOnlySpan<byte> Take(ref ReadOnlySpan<byte> data)
    {
        int end = data.IndexOf((byte)0);
        if (end < 0)
            throw new InvalidDataException("Truncated porcelain v2 record.");
        var field = data[..end];
        data = data[(end + 1)..];
        return field;
    }

    private static string Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
            throw new InvalidDataException("Empty porcelain v2 field.");
        try
        {
            return Utf8.GetString(bytes);
        }
        catch (DecoderFallbackException error)
        {
            throw new NotSupportedException("Non-UTF-8 status path.", error);
        }
    }

    private int ValidateHeader(ReadOnlySpan<char> record)
    {
        int count = record[0] switch
        {
            '1' => 9,
            '2' => 10,
            'u' => 11,
            _ => throw new NotSupportedException("Unsupported porcelain v2 record.")
        };

        // 仅切分固定字段. 路径可以有前导空格, 换行或制表符.
        Span<Range> fields = stackalloc Range[11];
        if (record.Split(fields[..count], ' ') != count || record[fields[0]].Length != 1 ||
            record[fields[count - 1]].IsEmpty)
            throw new InvalidDataException("Malformed porcelain v2 record.");

        var xy = record[fields[1]];
        var sub = record[fields[2]];
        if (sub is not ("N..." or ['S', '.' or 'C', '.' or 'M', '.' or 'U']))
            throw new InvalidDataException("Invalid porcelain v2 submodule state.");
        bool conflict = record[0] == 'u';
        if (conflict)
        {
            if (xy is not ("DD" or "AU" or "UD" or "UA" or "DU" or "AA" or "UU"))
                throw new InvalidDataException("Invalid porcelain v2 conflict.");
        }
        else
        {
            if (xy.Length != 2 || xy is ".." || xy.ContainsAnyExcept(".MADTRC") ||
                xy.ContainsAny('R', 'C') != (record[0] == '2'))
                throw new InvalidDataException("Invalid porcelain v2 change.");
            if (record[0] == '2')
            {
                var score = record[fields[8]];
                if (score.Length is < 2 or > 4 || score[0] is not ('R' or 'C') || !xy.Contains(score[0]) ||
                    !byte.TryParse(score[1..], NumberStyles.None, CultureInfo.InvariantCulture, out byte value) || value > 100)
                    throw new InvalidDataException("Invalid porcelain v2 similarity.");
            }
        }

        int firstHash = conflict ? 7 : 6;
        for (int i = 3; i < firstHash; ++i)
        {
            var mode = record[fields[i]];
            if (mode.Length != 6 || mode.ContainsAnyExceptInRange('0', '7'))
                throw new InvalidDataException("Invalid porcelain v2 mode.");
        }
        for (int i = firstHash; i < firstHash + (conflict ? 3 : 2); ++i)
        {
            var hash = record[fields[i]];
            if (_hashWidth == 0)
                _hashWidth = hash.Length;
            if (hash.Length is not (40 or 64) || hash.Length != _hashWidth || hash.ContainsAnyExcept(Hex))
                throw new InvalidDataException("Invalid porcelain v2 object ID.");
        }
        return fields[count - 1].Start.Value;
    }

    public bool TrySetModified(GitIndex index, IndexEntry entry, bool modified)
    {
        // 不改动已暂存, 类型变化, 冲突, 复制或重命名涉及的任一端.
        if (entry.Stage != 0 || entry.AssumeValid || entry.SkipWorktree || entry.IntentToAdd ||
            entry.Mode is not (0x81a4 or 0x81ed) || (_hashWidth != 0 && _hashWidth != index.HashLength * 2) ||
            _renamePaths.Contains(entry.Path) || _others.BinarySearch(entry.Path, PathOrder) >= 0)
            return false;

        bool present = _changes.TryGetValue(entry.Path, out var previous);
        // status.renames=copies 时增减 .M 会改变候选源, 例如另一条 .A 可能变成 .C.
        if (present != modified && _hasWorktreeDestination)
            return false;
        if (!present && !modified)
            return true;

        string mode = entry.Mode == 0x81a4 ? "100644" : "100755";
        string oid = Convert.ToHexStringLower(index.ObjectId(entry));
        string prefix = $"1 .M N... {mode} {mode} {mode} {oid} {oid} ";
        if (present && previous.Prefix != prefix)
            return false;
        if (present == modified)
            return true;

        if (modified)
        {
            _hashWidth = index.HashLength * 2;
            _changes.Add(entry.Path, new Change(prefix, null));
        }
        else
            _changes.Remove(entry.Path);
        _v2Z = null;
        return true;
    }

    public byte[] Render(StatusFormat format, bool nul, bool quotePath)
    {
        if (format == StatusFormat.V2 && nul && _v2Z != null)
            return _v2Z;

        var output = new ArrayBufferWriter<byte>();
        ReadOnlySpan<byte> end = nul ? "\0"u8 : "\n"u8;
        if (format == StatusFormat.V2)
        {
            // v2 先输出普通变更再输出冲突. v1 和 short 则按路径混排.
            for (int group = 0; group < 2; group++)
            {
                foreach (var (path, change) in _changes)
                {
                    if ((change.Prefix[0] == 'u') != (group == 1))
                        continue;
                    Utf8.GetBytes(change.Prefix, output);
                    WritePath(output, path, nul, quotePath, false);
                    if (change.Source is { } source)
                    {
                        output.Write(nul ? "\0"u8 : "\t"u8);
                        WritePath(output, source, nul, quotePath, false);
                    }
                    output.Write(end);
                }
            }
        }
        else if (format is StatusFormat.V1 or StatusFormat.Short)
        {
            foreach (var (path, change) in _changes)
            {
                string prefix = change.Prefix;
                char x = prefix[2], y = prefix[3];
                if (format == StatusFormat.Short && prefix[0] != 'u' && prefix[5] == 'S')
                    y = prefix[6] == 'C' ? 'M' : prefix[7] == 'M' ? 'm' : prefix[8] == 'U' ? '?' : y;
                var status = output.GetSpan(3);
                status[0] = (byte)(x == '.' ? ' ' : x);
                status[1] = (byte)(y == '.' ? ' ' : y);
                status[2] = (byte)' ';
                output.Advance(3);

                if (change.Source != null)
                {
                    WritePath(output, nul ? path : change.Source, nul, quotePath, true);
                    output.Write(nul ? "\0"u8 : " -> "u8);
                }
                WritePath(output, nul && change.Source != null ? change.Source : path, nul, quotePath, true);
                output.Write(end);
            }
        }
        else
            throw new NotSupportedException("Unsupported status format.");

        WriteOthers(output, format, nul, quotePath);
        var result = output.WrittenSpan.ToArray();
        if (format == StatusFormat.V2 && nul)
            _v2Z = result;
        return result;
    }

    public bool ReplaceUntracked(HashSet<string>? scopes, string[] found)
    {
        if (scopes == null)
        {
            if (_others.Count == 0 && found.Length == 0) return true;
            _others.Clear();
            _others.AddRange(found);
            _others.Sort(PathOrder);
            _v2Z = null;
            _untrackedKey = default;
            return true;
        }

        var selected = scopes.GetAlternateLookup<ReadOnlySpan<char>>();
        bool Selected(string path)
        {
            if (scopes.Contains(path)) return true;
            for (int slash = path.IndexOf('/'); slash >= 0;
                slash = path.IndexOf('/', slash + 1))
                if (selected.Contains(path.AsSpan(0, slash))) return true;
            return false;
        }

        if (!found.All(Selected)) return false;
        if (_others.RemoveAll(Selected) == 0 && found.Length == 0) return true;
        _others.AddRange(found);
        _others.Sort(PathOrder);
        _v2Z = null;
        _untrackedKey = default;
        return true;
    }

    public byte[] Others(bool nul, bool quotePath, bool allowDirectories)
    {
        // Both nested repositories and folded directories end in '/'.
        if (!allowDirectories && _others.Any(x => x.EndsWith('/')))
            throw new NotSupportedException("Folded untracked directory.");
        var output = new ArrayBufferWriter<byte>();
        WriteOthers(output, null, nul, quotePath);
        return output.WrittenSpan.ToArray();
    }

    private void WriteOthers(ArrayBufferWriter<byte> output, StatusFormat? format, bool nul, bool quotePath)
    {
        foreach (string path in _others)
        {
            if (format != null)
                output.Write(format == StatusFormat.V2 ? "? "u8 : "?? "u8);
            WritePath(output, path, nul, quotePath, format is StatusFormat.V1 or StatusFormat.Short);
            output.Write(nul ? "\0"u8 : "\n"u8);
        }
    }

    private static void WritePath(ArrayBufferWriter<byte> output, string path, bool nul, bool quotePath, bool quoteSpaces)
    {
        string text = nul ? path : GitPath.Quote(path, quotePath);
        bool wrap = !nul && quoteSpaces && text == path && path.Contains(' ');
        if (wrap)
            output.Write("\""u8);
        Utf8.GetBytes(text, output);
        if (wrap)
            output.Write("\""u8);
    }
}
