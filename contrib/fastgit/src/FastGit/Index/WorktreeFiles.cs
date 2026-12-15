using System.Buffers;
using System.Security.Cryptography;
using System.Text;

namespace FastGit;

internal sealed class WorktreeFiles(RepositoryLayout layout, GitIndex index, Git git, Observation watch)
{
    private enum Conversion { Raw, Git, Lfs }
    private Dictionary<string, Conversion> conversions = new(StringComparer.Ordinal);
    public WorktreeFiles AfterRefresh(GitIndex updated) =>
        new(layout, updated, git, watch) { conversions = this.conversions };
    private readonly long indexSeconds = new DateTimeOffset(watch.IndexStamp.Modified).ToUnixTimeSeconds();
    private readonly Dictionary<string, FileCheck> checkedPaths = new(StringComparer.Ordinal);

    public bool TryFind(string path, out IndexEntry entry,
        bool includeUnmerged = false)
    {
        int first = 0, last = index.Entries.Length - 1;
        while (first <= last)
        {
            int middle = first + ((last - first) >> 1);
            entry = index.Entries[middle];
            int order = GitPath.Compare(entry.Path, path);
            if (order < 0) first = middle + 1;
            else if (order > 0) last = middle - 1;
            else return includeUnmerged || entry.Stage == 0;
        }
        entry = default;
        return false;
    }

    public bool IsRegular(IndexEntry e) => layout.SimpleStat && e.Stage == 0 &&
        e.Mode is 0x81a4 or 0x81ed && !e.IntentToAdd && !e.AssumeValid && !e.SkipWorktree;

    // 某些 Git for Windows 版本按秒而非纳秒判定 racy. 整秒范围保守交回 Git 处理.
    public bool IsRacy(uint mtime) => mtime >= indexSeconds;
    private static readonly byte[] EmptySha1 = SHA1.HashData("blob 0\0"u8);
    private static readonly byte[] EmptySha256 = SHA256.HashData("blob 0\0"u8);

    // Git may zero the cached size of a racily clean non-empty blob.
    internal static bool IsSmudged(GitIndex index, in IndexEntry entry) =>
        entry.Size == 0 && !index.ObjectId(entry).SequenceEqual(
            index.HashLength == 20 ? EmptySha1 : EmptySha256);

    public readonly record struct FileCheck(Stamp Stamp, bool Dirty, StatUpdate? Update);

    // A null Dirty value still needs an index-aware content check.
    // No file bytes or filter results enter a background preview.
    internal readonly record struct Probe(
        Stamp Stamp, bool? Dirty, StatUpdate? Update);

    public Probe InspectStat(IndexEntry entry, bool refreshing = false,
        Probe? preview = null)
    {
        if (!IsRegular(entry)) throw new NotSupportedException("non-regular cache entry");
        string path = Path.Combine(layout.Root, entry.Path);
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            if (refreshing)
            {
                // FileInfo.Exists 也会吞掉权限错误. 只有明确缺失才能直接报告 needs update.
                try { _ = File.GetAttributes(path); }
                catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
                {
                    PathProbe.RequireMissing(path);
                    return new(default, true, null);
                }
            }
            throw new NotSupportedException("missing or inaccessible file");
        }
        if ((info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new NotSupportedException("non-regular file");
        var stamp = new Stamp(info.Length, info.LastWriteTimeUtc, info.CreationTimeUtc);
        if (preview is { } early && early.Stamp == stamp)
            return early;
        if (refreshing && checkedPaths.TryGetValue(entry.Path,
            out var previous) && previous.Stamp == stamp)
            return new(stamp, previous.Dirty, previous.Update);

        var next = StatScan.Current(entry, stamp.Length, stamp.Created.ToFileTimeUtc(), stamp.Modified.ToFileTimeUtc());
        bool same = StatScan.Matches(index, next, layout.TrustCTime);
        uint size = next.Size;

        if (same && !IsRacy(entry.MTimeSeconds) &&
            !IsSmudged(index, entry))
            return new(stamp, false, null);
        if (entry.Size != 0 && entry.Size != size)
            return new(stamp, true, null);
        return new(stamp, null, same ? null : next);
    }

    // Resolve size changes and clean stat hits before batching the
    // remaining attribute lookups. Re-read the file type and stamp for
    // every preview, even if no second notification has arrived.
    public IEnumerable<(IndexEntry Entry, FileCheck State)> Inspect(
        IEnumerable<IndexEntry> entries, bool refreshing,
        Dictionary<string, Probe>? previews = null, CancellationToken stop = default)
    {
        List<(IndexEntry Entry, Probe Stat)>? pending = null;
        foreach (var entry in entries)
        {
            stop.ThrowIfCancellationRequested();
            if (!refreshing) checkedPaths.Remove(entry.Path);
            var stat = InspectStat(entry, refreshing,
                previews != null && previews.TryGetValue(entry.Path,
                    out var preview) ? preview : null);
            if (stat.Dirty is { } dirty)
                yield return (entry,
                    new FileCheck(stat.Stamp, dirty, stat.Update));
            else
                (pending ??= []).Add((entry, stat));
        }
        if (pending == null) yield break;
        stop.ThrowIfCancellationRequested();
        LoadAttributes(pending.Select(x => x.Entry.Path));
        foreach (var (entry, stat) in pending)
        {
            // A filter already running must finish. Do not start the
            // next one if the service has rejected this baseline.
            stop.ThrowIfCancellationRequested();
            bool dirty = !MatchesContent(entry,
                Path.Combine(layout.Root, entry.Path), stat.Stamp, stop);
            var result = new FileCheck(stat.Stamp, dirty,
                dirty ? null : stat.Update);
            checkedPaths[entry.Path] = result;
            yield return (entry, result);
        }
    }

    private void LoadAttributes(IEnumerable<string> paths)
    {
        // 小索引首次内容复核时一次取齐, 避免连续编辑不同文件时逐个重复启动 Git.
        // 大索引只读取已变化路径, 不为几十万条记录分配属性文本.
        if (conversions.Count == 0 && index.Entries.Length <= 4096 && index.Data.Length <= 1024 * 1024)
            paths = index.Entries.Select(e => e.Path).Distinct(StringComparer.Ordinal);
        var names = paths.Where(x => !conversions.ContainsKey(x)).ToArray();
        if (names.Length == 0) return;
        byte[] input = Encoding.UTF8.GetBytes(string.Join('\0', names) + "\0");
        var check = git.Query(input, "check-attr", "-z", "--stdin", "filter", "working-tree-encoding", "text",
            "eol", "ident", "crlf");
        string[] fields = check.Utf8.Split('\0');
        if (check.Code != 0 || check.Error.Length != 0 || fields.Length != 18 * names.Length + 1)
            throw new NotSupportedException("cannot determine clean filters");
        int i = 0;
        foreach (var name in names)
        {
            bool ordinary = layout.RawText && !layout.AmbiguousFilters;
            bool lfs = fields[i + 1] == "filter" && fields[i + 2] == "lfs" && layout.StandardLfs;
            for (int j = 0; j < 6; ++j, i += 3)
            {
                if (fields[i] != name) throw new NotSupportedException("unexpected attribute path");
                ordinary &= fields[i + 2] is "unspecified" or "unset";
            }
            conversions[name] = ordinary ? Conversion.Raw : lfs ? Conversion.Lfs : Conversion.Git;
        }
    }

    private bool MatchesContent(IndexEntry entry, string path, Stamp stamp,
        CancellationToken stop)
    {
        var conversion = conversions[entry.Path];
        if (conversion != Conversion.Raw)
        {
            // CRLF 和 clean 转换可依赖当前索引. hash-object 并不保证加载相同基线.
            var snapshots = conversion == Conversion.Lfs ? watch.LfsChecks() : null;
            // A failed native scan can fall back to Git on the same watch.
            // Leave the check outstanding if Git's answer was ambiguous.
            snapshots?.BeginCheck();
            var status = git.Query(null, null, [.. Git.DiskOptions,
                "--literal-pathspecs", "status", "--porcelain=v2", "-z", "--no-renames",
                "--no-show-stash", "--untracked-files=no", "--", entry.Path]);
            if (status.Code != 0 || status.Error.Length != 0)
                throw new NotSupportedException("Git clean filter could not confirm content");
            if (status.Output.Length != 0 && (status.Output.Length <= 4 ||
                status.Output[0] != '1' ||
                status.Output.AsSpan().IndexOf((byte)0) != status.Output.Length - 1))
                throw new NotSupportedException("ambiguous clean filter status");
            snapshots?.EndCheck();
            return status.Output.Length == 0 || status.Output[3] == '.';
        }

        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
            bufferSize: 1, FileOptions.SequentialScan);
        using var digest = IncrementalHash.CreateHash(index.HashLength == 20 ? HashAlgorithmName.SHA1 : HashAlgorithmName.SHA256);
        digest.AppendData(Encoding.ASCII.GetBytes($"blob {stamp.Length}\0"));
        byte[] buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
        try
        {
            int n;
            while ((n = input.Read(buffer)) > 0)
            {
                stop.ThrowIfCancellationRequested();
                digest.AppendData(buffer, 0, n);
            }
            return digest.GetHashAndReset().AsSpan().SequenceEqual(index.ObjectId(entry));
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    public RefreshPlan Prepare(IndexEntry[]? scanned = null, CancellationToken stop = default)
    {
        if (!layout.CanWrite) throw new NotSupportedException("native hooks or repository settings");
        if (index.Extensions.Any(x => x.Signature is not ("TREE" or "REUC" or "IEOT" or "EOIE" or "UNTR" or "FSMN")))
            throw new NotSupportedException("unsupported index extension");
        foreach (ref readonly var e in index.Entries.AsSpan())
        {
            if (IsRacy(e.MTimeSeconds) || (index.Entries.Length <= 4096 && !IsRegular(e)) || e.AssumeValid || e.Stage != 0 || e.IntentToAdd)
                throw new NotSupportedException("special or racy index entry");
        }
        var plan = new RefreshPlan();
        if (index.Entries.Length <= 4096)
        {
            foreach (var (e, check) in Inspect(index.Entries, true, stop: stop))
                plan.Set(e, check);
        }
        else
        {
            var candidates = scanned ?? StatScan.Candidates(layout.Root, index, layout.TrustCTime);
            var special = candidates.Where(e => !IsRegular(e)).Select(e => e.Path).ToArray();
            if (special.Length != 0)
            {
                stop.ThrowIfCancellationRequested();
                if (special.Sum(x => x.Length + 3) > 16000)
                    throw new NotSupportedException("bulk special entries");
                var check = git.Worktree(["--literal-pathspecs", "diff-files", "--name-only", "-z", "--", .. special]);
                if (check.Code != 0 || check.Output.Length != 0 || check.Error.Length != 0)
                    throw new NotSupportedException("special file requires Git");
            }
            foreach (var (entry, state) in Inspect(
                candidates.Where(IsRegular), true, stop: stop)) plan.Set(entry, state);
        }
        return plan;
    }
}

internal sealed class RefreshPlan
{
    private readonly Dictionary<string, WorktreeFiles.FileCheck> pending = new(StringComparer.Ordinal);
    public void Set(IndexEntry entry, WorktreeFiles.FileCheck check)
    {
        if (check.Dirty || check.Update.HasValue) pending[entry.Path] = check;
        else pending.Remove(entry.Path);
    }

    public void Published(StatUpdate[] updates)
    {
        foreach (var change in updates) pending.Remove(change.Entry.Path);
    }

    public IEnumerable<KeyValuePair<string, WorktreeFiles.FileCheck>> Dirty => pending.Where(p => p.Value.Dirty);
    public int DirtyCount => Dirty.Count();
    public StatUpdate[] Updates => pending.Values.Where(x => x.Update.HasValue).Select(x => x.Update!.Value).ToArray();
    public bool StillValid(string root) => pending.All(p => Stamp.Read(Path.Combine(root, p.Key)) == p.Value.Stamp);
    public Result Report(bool quiet)
    {
        if (quiet) return Result.Ok([]);
        var names = Dirty.Select(p => p.Key).Order(Comparer<string>.Create(GitPath.Compare));
        string text = string.Concat(names.Select(name => name + ": needs update\n"));
        return new(text.Length == 0 ? 0 : 1, Encoding.UTF8.GetBytes(text), []);
    }
}
