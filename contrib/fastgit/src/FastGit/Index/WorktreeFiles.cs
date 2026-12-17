using System.Buffers;
using System.Security.Cryptography;
using System.Text;

namespace FastGit;

internal sealed class WorktreeFiles(RepositoryLayout layout, GitIndex index, Git git, Observation watch)
{
    private enum Conversion { Raw, Git, Lfs, External }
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
        if (same && !IsRacy(entry.MTimeSeconds) &&
            !IsSmudged(index, entry))
            return new(stamp, false, null);
        if (StatScan.SizeChanged(entry, stamp.Length))
            return new(stamp, true, null);
        return new(stamp, null, same ? null : next);
    }

    // Resolve size changes and clean stat hits before batching the
    // remaining attribute lookups. Re-read the file type and stamp for
    // every preview, even if no second notification has arrived.
    public bool TryInspect(
        IEnumerable<IndexEntry> entries, bool refreshing,
        Func<IndexEntry, FileCheck, bool> apply, int checks,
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
            // A file can change again after discovery. Reapply the
            // content budget before reading attributes or running Git.
            if ((stat.Stamp == default || !StatScan.SizeChanged(entry, stat.Stamp.Length)) &&
                --checks < 0) return false;
            if (stat.Dirty is { } dirty)
            {
                if (!apply(entry, new(stat.Stamp, dirty, stat.Update))) return false;
            }
            else
                (pending ??= []).Add((entry, stat));
        }
        if (pending == null) return true;
        stop.ThrowIfCancellationRequested();
        LoadAttributes(pending.Select(x => x.Entry.Path), stop);
        var modified = CheckConversions(pending, stop);
        foreach (var (entry, stat) in pending)
        {
            stop.ThrowIfCancellationRequested();
            bool dirty = conversions[entry.Path] == Conversion.Raw
                ? !MatchesContent(entry, Path.Combine(layout.Root, entry.Path), stat.Stamp, stop)
                : modified.Contains(entry.Path);
            var result = new FileCheck(stat.Stamp, dirty,
                dirty ? null : stat.Update);
            checkedPaths[entry.Path] = result;
            if (!apply(entry, result)) return false;
        }
        return true;
    }

    private void LoadAttributes(IEnumerable<string> paths, CancellationToken stop)
    {
        // 小索引首次内容复核时一次取齐, 避免连续编辑不同文件时逐个重复启动 Git.
        // 大索引只读取已变化路径, 不为几十万条记录分配属性文本.
        if (conversions.Count == 0 && index.Entries.Length <= 4096 && index.Data.Length <= 1024 * 1024)
            paths = index.Entries.Select(e => e.Path).Distinct(StringComparer.Ordinal);
        foreach (var names in paths.Where(x => !conversions.ContainsKey(x)).Chunk(4096))
        {
            stop.ThrowIfCancellationRequested();
            ReadAttributes(names);
        }
    }

    private void ReadAttributes(string[] names)
    {
        byte[] input = Encoding.UTF8.GetBytes(string.Join('\0', names) + "\0");
        var check = git.Query(input, "check-attr", "-z", "--stdin", "filter", "working-tree-encoding", "text",
            "eol", "ident", "crlf");
        string[] fields = check.Utf8.Split('\0');
        if (check.Code != 0 || check.Error.Length != 0 || fields.Length != 18 * names.Length + 1)
            throw new NotSupportedException("cannot determine clean filters");
        bool ambiguous = layout.AmbiguousFilters;
        bool raw = layout.RawText && !ambiguous;
        int i = 0;
        foreach (var name in names)
        {
            if (fields[i + 1] != "filter")
                throw new NotSupportedException("unexpected filter attribute");
            bool ordinary = raw;
            // A custom clean filter can observe our private -c settings
            // or GIT_LITERAL_PATHSPECS and falsely report a clean file.
            bool external = layout.HasCustomFilters && (ambiguous ||
                fields[i + 2] is not ("unspecified" or "unset"));
            bool lfs = fields[i + 2] == "lfs" && layout.StandardLfs;
            for (int j = 0; j < 6; ++j, i += 3)
            {
                if (fields[i] != name) throw new NotSupportedException("unexpected attribute path");
                ordinary &= fields[i + 2] is "unspecified" or "unset";
            }
            conversions[name] = external ? Conversion.External :
                ordinary ? Conversion.Raw : lfs ? Conversion.Lfs : Conversion.Git;
        }
    }

    // A running clean filter must finish before cancellation. Check
    // large assets individually and split smaller batches by total size.
    internal static bool FitsConversionBatch(int count, long bytes, long next) =>
        count == 0 || count < 512 && next <= 64 * 1024 * 1024 - bytes;

    // Preserve index-aware CRLF, encoding and clean filter semantics.
    private HashSet<string> CheckConversions(List<(IndexEntry Entry, Probe Stat)> pending,
        CancellationToken stop)
    {
        var modified = new HashSet<string>(StringComparer.Ordinal);
        var batch = new HashSet<string>(StringComparer.Ordinal);
        bool lfs = false;
        int length = 0;
        long bytes = 0;
        foreach (var (entry, stat) in pending)
        {
            var conversion = conversions[entry.Path];
            if (conversion == Conversion.Raw) continue;
            if (conversion == Conversion.External)
                throw new NotSupportedException("clean filter requires the original Git invocation");
            int cost = entry.Path.Length + 3;
            if (Git.InstallRoot == null && cost > 16000)
                throw new NotSupportedException("worktree path exceeds Git's path limit");
            if (!FitsConversionBatch(batch.Count, bytes, stat.Stamp.Length) ||
                Git.InstallRoot == null && length + cost > 16000)
                CheckBatch();
            batch.Add(entry.Path);
            lfs |= conversion == Conversion.Lfs;
            length += cost;
            bytes += stat.Stamp.Length;
        }
        if (batch.Count > 0) CheckBatch();
        return modified;

        void CheckBatch()
        {
            stop.ThrowIfCancellationRequested();
            var snapshots = lfs ? watch.LfsChecks() : null;
            // An incomplete or ambiguous response cannot renew the watch.
            snapshots?.BeginCheck();
            var status = git.TrackedStatus(batch, checkContent: true);
            if (status == null || status.Code != 0 || status.Error.Length != 0 ||
                status.Output.Length > StatusRecords.ByteLimit)
                throw new NotSupportedException("Git clean filter could not confirm content");
            StatusRecords.Parse(status.Output).CollectModified(batch, modified);
            snapshots?.EndCheck();
            batch.Clear();
            length = 0;
            bytes = 0;
            lfs = false;
        }
    }

    private bool MatchesContent(IndexEntry entry, string path, Stamp stamp,
        CancellationToken stop)
    {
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

    public RefreshPlan Prepare(Func<IndexEntry[]?>? discover = null, CancellationToken stop = default)
    {
        if (!layout.CanWrite) throw new NotSupportedException("native hooks or repository settings");
        if (index.Extensions.Any(x => x.Signature is not ("TREE" or "REUC" or "IEOT" or "EOIE" or "UNTR" or "FSMN")))
            throw new NotSupportedException("unsupported index extension");
        // StatScan can open extended paths that mingw_lstat rejects.
        // Match handle_long_path's absolute UTF-16 length limits.
        int pathLimit = (layout.LongPaths ? 4096 - 6 : 260) - layout.Root.Length -
            (Path.EndsInDirectorySeparator(layout.Root) ? 0 : 1);
        bool canScopeDiff = true;
        foreach (ref readonly var e in index.Entries.AsSpan())
        {
            if (IsRacy(e.MTimeSeconds) || e.AssumeValid || e.Stage != 0 || e.IntentToAdd ||
                index.Entries.Length <= 4096 && !IsRegular(e) ||
                discover != null && (e.SkipWorktree || e.Mode == 0xe000))
                throw new NotSupportedException(discover != null
                    ? "special index entries" : "special or racy index entry");
            if (e.Path.Length >= pathLimit)
                throw new NotSupportedException("worktree path exceeds Git's path limit");
            canScopeDiff &= IsRegular(e) && !IsSmudged(index, e);
        }
        var plan = new RefreshPlan(canScopeDiff);
        bool Include(IndexEntry entry, FileCheck check)
        {
            plan.Set(entry, check);
            return true;
        }
        if (index.Entries.Length <= 4096)
        {
            // A small explicit refresh can still check every entry.
            TryInspect(index.Entries, true, Include, index.Entries.Length, stop: stop);
        }
        else
        {
            // Only walk the tree once the index, extensions and path
            // lengths are known to support a complete refresh plan.
            stop.ThrowIfCancellationRequested();
            var scanned = discover?.Invoke();
            stop.ThrowIfCancellationRequested();
            UInt128[]? ids = scanned == null && watch.HasJournal &&
                StatScan.SupportsFileIds(layout.Root, watch.RootIdentity)
                ? new UInt128[index.Entries.Length] : null;
            var candidates = scanned ?? StatScan.Candidates(layout.Root, index, layout.TrustCTime, ids, stop);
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
            if (!TryInspect(candidates.Where(IsRegular), true, Include,
                StatScan.CandidateLimit(index.Entries.Length) - special.Length, stop: stop))
                throw new NotSupportedException("Too many stat candidates for an incremental refresh.");
            if (ids != null)
            {
                // A confirmed deletion has no ID until the name returns.
                // Do not publish a partial table after an ambiguous lookup.
                for (int i = 0; i < ids.Length; i++)
                    if (ids[i] == 0 && !plan.Missing(index.Entries[i].Path))
                    {
                        ids = null;
                        break;
                    }
                watch.Tracked = ids == null ? null : new TrackedFileIds(index, ids);
            }
        }
        return plan;
    }
}

internal sealed class RefreshPlan(bool canScopeDiff)
{
    private readonly Dictionary<string, WorktreeFiles.FileCheck> pending = new(StringComparer.Ordinal);
    public void Set(IndexEntry entry, WorktreeFiles.FileCheck check)
    {
        if (check.Dirty || check.Update.HasValue) pending[entry.Path] = check;
        else pending.Remove(entry.Path);
    }

    public void Published(StatUpdate[] updates)
    {
        foreach (var change in updates)
        {
            // A newly zeroed size may look smudged to Git.
            if (change.Size == 0 && change.Entry.Size != 0) canScopeDiff = false;
            pending.Remove(change.Entry.Path);
        }
    }

    public IReadOnlyCollection<string>? DiffPaths(GitIndex index)
    {
        // diff-files also sees stat-only changes. Let Git decide which
        // of these pairs survive diffcore, even on a clean worktree.
        if (!canScopeDiff || index.Entries.Length <= Math.Max(1, pending.Count))
            return null;
        if (pending.Count == 0) return [index.Entries[0].Path];
        return Git.InstallRoot == null ? StatusRecords.Compact(pending.Keys) : pending.Keys;
    }

    public IEnumerable<KeyValuePair<string, WorktreeFiles.FileCheck>> Dirty => pending.Where(p => p.Value.Dirty);
    public bool Missing(string path) => pending.TryGetValue(path, out var check) &&
        check.Dirty && check.Stamp == default;
    public int DirtyCount => Dirty.Count();
    public bool HasUpdates => pending.Values.Any(p => p.Update.HasValue);
    public StatUpdate[] Updates => pending.Values.Where(x => x.Update.HasValue).Select(x => x.Update!.Value).ToArray();
    public bool StillValid(string root) => pending.All(p => Stamp.Read(Path.Combine(root, p.Key)) == p.Value.Stamp);
    public Result Report(RefreshRequest request, string root)
    {
        // Only a confirmed deletion has a default stamp. On EINVAL,
        // --really-refresh forces a rewrite even if no stat changed.
        if (request.Really && !HasUpdates && Dirty.Any(p => p.Value.Stamp != default))
            throw new NotSupportedException("really-refresh requires an index rewrite");
        if (request.Quiet) return Result.Ok([]);
        // .NET also reports a missing child for ENOTDIR. Git only
        // suppresses ENOENT, so let it resolve an uncertain prefix.
        if (request.IgnoreMissing)
            foreach (var (path, check) in Dirty)
                if (check.Stamp == default && path.Contains('/') &&
                    !Directory.Exists(Path.GetDirectoryName(Path.Combine(root, path))))
                    throw new NotSupportedException("missing or non-directory parent");
        var names = Dirty.Where(p => !request.IgnoreMissing || p.Value.Stamp != default)
            .Select(p => p.Key).Order(Comparer<string>.Create(GitPath.Compare));
        string text = string.Concat(names.Select(name => name + ": needs update\n"));
        return new(text.Length == 0 ? 0 : 1, Encoding.UTF8.GetBytes(text), []);
    }
}
