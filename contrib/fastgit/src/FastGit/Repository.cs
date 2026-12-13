using System.ComponentModel;
using System.Text;

namespace FastGit;

// 一次只处理一个工作树请求. 不在空闲时扫描或写索引.
internal sealed partial class Repository(string root) : IDisposable
{
    private readonly Git git = new(root);
    private RepositoryLayout layout = null!;
    private Observation? watch;
    private GitIndex? index;
    private WorktreeFiles? files;
    private UntrackedPaths? untracked;
    private RefreshPlan? refresh;
    private readonly Dictionary<string, StatusRecords> records = new();
    private readonly Dictionary<string, Result> exact = new();
    private (string Key, byte[] Data)? listing;
    private long hits, misses, fullScans, nativeScans, incrementalScans, overflows, indexWrites, generation, forwarded;
    private long indexTransitions;
    private bool scopedStatus;
    private string? scanFallback;
    private int scannedDirectories, untrackedCandidates;
    private DateTime? observedAt, verifiedAt;
    private string? lastFallback;
    private string? lastGap;
    private string? lastInvalidation;
    private long retryJournalAt;
    private bool writing;

    public bool IsAttached(FileIdentity rootId) => watch == null
        ? FileIdentity.At(root) == rootId
        : watch.RootIdentity == rootId && watch.StillWatchingOriginalPaths();

    public Result? Execute(Route route, bool sameEnvironment)
    {
        writing = false;
        try
        {
            if (watch != null && !sameEnvironment &&
                layout.NeedsExactEnvironment &&
                route.Operation != Operation.Self)
                return Fallback("external filter environment changed");
            if (route.Operation == Operation.Self)
                return Self(route.Args, sameEnvironment);
            if (route.Operation == Operation.Forward) return null;
            // ReFS 可在基线读取期间补送父目录的 Modified 事件. 最多重建一次只读快照,
            // 持续写入则直接交给 Git. 此循环从不跨越写入点.
            for (int attempt = 0; ; ++attempt)
            {
                EnsureFresh();
                if (!sameEnvironment && layout.NeedsExactEnvironment) return Fallback("external filter environment changed");
                if (route.Terminal && layout.HasPager) return Fallback("configured pager");
                var result = Query(route);
                if (result == null) return Fallback("unsupported output or arguments");
                var concurrent = DrainChanges();
                if (!concurrent.Any)
                {
                    if (route.Operation == Operation.Status && route.OptionalLocks && !route.Args.Contains("--") ||
                        route.Operation == Operation.Refresh)
                        return Refresh(route, result);
                    return result;
                }
                // Recheck late refs or abbreviated object names. An
                // intervening index can change which files are untracked,
                // even if its bytes are later restored.
                if (attempt == 0 && concurrent.RefsOrObjectsOnly &&
                    !layout.NeedsExactEnvironment)
                {
                    pending = concurrent;
                    continue;
                }
                string reason = "working tree changed during query: " +
                    concurrent.Reason;
                Reset(reason);
                if (attempt != 0) return Fallback(reason);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or
            NotSupportedException or ArgumentException or Win32Exception or OverflowException)
        {
            Reset();
            if (writing || route.Operation == Operation.Self || e is UnconfirmedDeletionException)
                return Result.Failure(e.Message, 128);
            return Fallback(e.Message);
        }
    }

    private Result? Fallback(string reason)
    {
        lastFallback = reason;
        forwarded++;
        return null;
    }

    private Changes DrainChanges()
    {
        var changes = watch!.Drain(cachedOutput: exact.Count != 0);
        if (changes.Lost)
        {
            overflows++;
            lastGap = changes.Reason;
        }
        if (prefetched != null &&
            (changes.Index || changes.Metadata || changes.Lost))
        {
            spare = prefetched.Index;
            prefetched = null;
        }
        if (pending == null) return changes;

        // Writer probes can observe several commands before the next
        // status. Preserve all invalidations since the cached snapshot.
        var first = pending;
        pending = null;
        bool large = first.Paths.Count + changes.Paths.Count > 512;
        if (!large) first.Paths.AddRange(changes.Paths);
        return new Changes(first.Metadata || changes.Metadata || large,
            first.Lost || changes.Lost, large ? [] : first.Paths,
            changes.Reason ?? first.Reason, first.Index || changes.Index,
            first.Refs || changes.Refs, first.Objects || changes.Objects,
            first.PreviousIndex);
    }

    private void EnsureFresh()
    {
        if (watch != null)
        {
            var changes = DrainChanges();
            if (changes.Metadata || changes.Lost)
                Reset(changes.Reason);
            else if (!watch.WithinLifetime(git))
                Reset("snapshot renewal unavailable");
            // Moving the replacement directory out can produce just one
            // event for the tracked name, none for its untracked children.
            else if (changes.Paths.Count != 0 && records.Values.Any(
                view => view.DirectoryReplacementChanged(changes.Paths)))
                Reset("tracked path was a directory");
            else if (changes.Index || changes.Refs)
            {
                exact.Clear();
                if (!Advance(changes))
                    Reset("index or reference needs full validation");
            }
            else if (changes.Paths.Count > 0)
            {
                exact.Clear();
                if (!Incremental(changes.Paths) && !Advance(changes))
                {
                    records.Clear();
                    refresh = null;
                    files = null;
                    observedAt = null;
                    scopedStatus = false;
                }
                generation++;
            }
            else if (changes.Objects)
                exact.Clear();
        }
        if (watch != null) return;
        layout = new RepositoryLayout(root, git);
        watch = new Observation(layout,
            Environment.TickCount64 >= retryJournalAt);
        generation++;
    }

    private GitIndex Index => index ??= GitIndex.Read(layout.IndexPath, layout.HashLength);
    private WorktreeFiles Files => files ??= new(layout, Index, git, watch!.IndexStamp);

    private bool Incremental(List<PathChange> changes)
    {
        if (index is null || changes.Count > 512 || (records.Count == 0 && refresh == null)) return false;
        var entries = new Dictionary<string, IndexEntry>(StringComparer.Ordinal);
        var scopes = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in changes)
        {
            if (Path.GetFileName(item.Path).ToLowerInvariant() is ".gitignore" or ".gitattributes" or ".gitmodules" or ".git")
                return false;
            if (Files.TryFind(item.Path, out var entry))
            {
                if (item.Kind != ChangeKind.Modified || !Files.IsRegular(entry)) return false;
                entries[item.Path] = entry;
            }
            else
            {
                var boundary = (untracked ??= new UntrackedPaths(index)).Boundary(item.Path);
                if (boundary == null) return false;
                scopes.Add(boundary);
            }
        }
        if (scopes.Count > 0)
            foreach (var (mode, snapshot) in records)
                if (!UntrackedPaths.Refresh(git, snapshot, mode, scopes)) return false;
        if (entries.Count > 1) Files.LoadAttributes(entries.Keys);
        foreach (var entry in entries.Values)
        {
            Files.Forget(entry.Path);
            var state = Files.Inspect(entry);
            foreach (var snapshot in records.Values)
                if (!snapshot.TrySetModified(Index, entry, state.Dirty)) return false;
            refresh?.Set(entry, state);
            if (state.Update.HasValue) scopedStatus = false;
        }
        incrementalScans++;
        observedAt = DateTime.UtcNow;
        return true;
    }

    private Result? Query(Route route)
    {
        string[] args = route.Args;
        switch (route.Operation)
        {
            case Operation.Refresh:
                return Result.Ok([]);
            case Operation.Diff:
                return Exact(route, [route.Command, .. args]);
            case Operation.Files:
            {
                string key = string.Join('\0', args);
                if (listing is { } last && last.Key == key)
                {
                    hits++;
                    return Result.Ok(last.Data);
                }
                misses++;
                var bytes = LsFiles.Render(Index, args, layout.QuotePath);
                if (bytes is null || bytes.Length > 256 * 1024 * 1024) return null;
                if (bytes.Length <= 96 * 1024 * 1024) listing = (key, bytes);
                return Result.Ok(bytes);
            }
            case Operation.Others:
                return Result.Ok(Records("all").Others(args.Contains("-z"), layout.QuotePath));
            case Operation.Status:
            {
                var request = StatusRequest.Parse(args, layout.Untracked, route.Terminal);
                // The permitted overrides do not change the native file set.
                // Keep rendering and the output cache specific to the options.
                if (route.Config.Length == 0 && request.Format is { } format && layout.CanRender)
                    return Result.Ok(Records(request.Mode).Render(format, request.Nul, layout.QuotePath));
                return Exact(route, ["status", .. args], request);
            }
            default: return null;
        }
    }

    private StatusRecords Records(string mode)
    {
        if (records.TryGetValue(mode, out var snapshot))
        {
            hits++;
            return snapshot;
        }
        misses++;
        if (TryNative(mode) is { } native) return native;
        var result = git.Worktree("status", "--porcelain=v2", "-z", $"--untracked-files={mode}");
        if (result.Code != 0 || result.Error.Length > 0 || result.Output.Length > 16 * 1024 * 1024)
            throw new NotSupportedException("Git status requires direct execution");
        snapshot = StatusRecords.Parse(result.Output);
        snapshot.ConfirmDeletions(root);
        records.Add(mode, snapshot);
        fullScans++;
        observedAt = DateTime.UtcNow;
        return snapshot;
    }

    private StatusRecords? TryNative(string mode)
    {
        StatusRecords snapshot;
        // 已经枚举全部新文件且结果为空时, normal 和 no 的普通文件状态一致.
        // 保留各自的快照, 以便后续按不同的目录折叠语义更新.
        if (mode != "all" && records.TryGetValue("all", out var all) && !all.HasUntracked &&
            !Index.Entries.Any(e => e.Mode == 0xe000))
        {
            snapshot = all.CopyTracked(layout.QuotePath);
            records.Add(mode, snapshot);
            return snapshot;
        }
        if (Index.Entries.Length > 4096 && layout.CanWrite)
        {
            try
            {
                snapshot = Discover(mode);
                records.Add(mode, snapshot);
                nativeScans++;
                fullScans++;
                observedAt = DateTime.UtcNow;
                return snapshot;
            }
            catch (Exception e) when (e is NotSupportedException || e is IOException and not UnconfirmedDeletionException)
            {
                scanFallback = e.Message;
            }
        }
        return null;
    }

    private StatusRecords Discover(string mode)
    {
        // 路径级工作树判定要求已暂存侧为空. HEAD 不可用或有暂存时保留 Git 的全局重命名语义.
        if (Index.Entries.Any(e => e.Stage != 0 || e.AssumeValid || e.IntentToAdd ||
            e.SkipWorktree || e.Mode == 0xe000 || Files.IsRacy(e.MTimeSeconds)))
            throw new NotSupportedException("special index entries");
        var head = git.Read("diff-index", "--cached", "--quiet", "--no-ext-diff", "--no-textconv", "HEAD", "--");
        if (head.Code != 0 || head.Error.Length != 0)
            throw new NotSupportedException("index differs from HEAD or HEAD unavailable");

        TreeScan? tree = mode == "no" ? null :
            TreeScan.Read(root, Index, layout.TrustCTime, new DateTimeOffset(watch!.IndexStamp.Modified).ToUnixTimeSeconds());
        scannedDirectories = tree?.Directories ?? 0;
        untrackedCandidates = tree?.Others.Length ?? 0;
        var plan = Files.Prepare(tree?.Candidates);
        var snapshot = StatusRecords.FromWorktree(Index, Files, plan);
        if (tree != null && !UntrackedPaths.Discover(git, snapshot, mode, tree.Others))
            throw new NotSupportedException("untracked scope requires full Git traversal");
        refresh = plan;
        scanFallback = null;
        return snapshot;
    }

    private Result? Exact(Route route, string[] command, StatusRequest? status = null)
    {
        string key = (route.Terminal ? "tty" : "pipe") + "\0" +
            string.Join('\0', route.Config) + "\0" + string.Join('\0', command);
        if (exact.TryGetValue(key, out var output))
        {
            hits++;
            return output;
        }
        misses++;
        // 传输管道会改变 isatty. 自动配色取决于调用者的终端, 显式配置由 Git 解释.
        string[] color = route.Terminal && layout.AutoColor && Environment.GetEnvironmentVariable("TERM") != "dumb"
            ? ["-c", "color.status=always"] : [];
        bool narrowed = false;
        if (status != null && !route.Args.Any(x => x == "--" || x.StartsWith("--ignored", StringComparison.Ordinal))
            && File.Exists(layout.IndexPath))
        {
            var view = records.TryGetValue(status.Mode, out var known) ? known : TryNative(status.Mode);
            if (view?.FormattingPaths(Index) is { } paths)
            {
                command = ["--literal-pathspecs", .. command, "--", .. paths];
                narrowed = true;
            }
        }
        // The final disk-validation options also disable stale FSMonitor
        // bits for clients which explicitly enabled the built-in monitor.
        var result = git.Read([.. route.Config, .. Git.DiskOptions, .. color, .. command]);
        bool difference = route.Operation == Operation.Diff && result.Code == 1 &&
            command.TakeWhile(x => x != "--").Any(x => x is "--quiet" or "--exit-code");
        if ((result.Code != 0 && !difference) || result.Error.Length > 0) return null;
        // Objects in alternate stores can change abbreviations without
        // generating a notification under either watched Git directory.
        if (result.Output.Length <= 4 * 1024 * 1024 &&
            !File.Exists(Path.Combine(layout.CommonDir, "objects", "info",
                "alternates")))
        {
            if (exact.Count == 8) exact.Clear();
            exact.Add(key, result);
        }
        if (!narrowed) fullScans++;
        observedAt = DateTime.UtcNow;
        return result;
    }

    private Result? Refresh(Route route, Result status)
    {
        bool optional = route.Operation == Operation.Status;
        // The scoped check did not create a complete stat plan. A later
        // explicit refresh still prepares and verifies the whole index.
        if (optional && scopedStatus && refresh == null) return status;
        if (!optional && File.Exists(layout.IndexPath + ".lock")) return new(Service.WaitForIndex, [], []);
        try { refresh ??= Files.Prepare(); }
        catch (NotSupportedException e) when (optional && layout.MonitorConfigured)
        {
            // 原生可选写回不可用时, 不能让一次带旧 FSMonitor 位图的重查覆盖已核验状态.
            lastFallback = "optional write skipped: " + e.Message;
            return status;
        }
        Result reply = optional ? status : refresh.Report(route.Args.Contains("-q"));
        var updates = refresh.Updates;
        if (DrainChanges().Any || !refresh.StillValid(root))
        {
            Reset();
            return Fallback("refresh baseline changed");
        }
        if (updates.Length == 0) return reply;

        writing = true;
        var outcome = IndexWriter.Commit(layout.IndexPath, Index, out var data, updates,
            () => !DrainChanges().Any && refresh.StillValid(root));
        if (outcome == WriteResult.Written)
        {
            indexWrites++;
            // 核对自写后继续使用同一工作树基线. 已成功发布, 即便缓存不能沿用也不能重放写入.
            try
            {
                if (watch!.AcceptPublishedIndex(data!))
                {
                    var updated = GitIndex.Parse(data!, Index.HashLength);
                    files = Files.AfterRefresh(updated, watch.IndexStamp);
                    index = updated;
                    refresh.Published(updates);
                    if (updates.Any(u => files.IsRacy(u.MTimeSeconds)))
                        refresh = null;
                    exact.Clear(); // diff-files 等直接依赖磁盘 stat.
                    generation++;
                }
                else Reset();
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException
                or Win32Exception or NotSupportedException)
            {
                Reset();
            }
            return reply;
        }
        // Git permits status on a readable worktree with a read-only
        // Git directory. Explicit refresh still needs the native error.
        if (outcome == WriteResult.Unavailable && optional) return status;
        if (outcome == WriteResult.Busy) return new(Service.WaitForIndex, [], []);
        Reset();
        // 尚未提交任何字节. 由 Git 保留原生锁错误或基于新索引重新判断.
        return Fallback($"index {outcome}");
    }

    private void Reset(string? reason = null)
    {
        if (watch != null) lastInvalidation = reason ?? "cache cleared";
        // A busy volume or a protected parent can break every attempt
        // to cross-check USN. Discard this baseline first. Rebuild from
        // disk with a new directory watch and its shorter expiry.
        if (watch?.JournalBlocked == true)
            retryJournalAt = Environment.TickCount64 +
                Observation.WatchOnlyLifetimeMs;
        watch?.Dispose();
        watch = null;
        pending = null;
        prefetched = null;
        spare = null;
        files = null;
        untracked = null;
        index = null;
        listing = null;
        scopedStatus = false;
        refresh = null;
        records.Clear();
        exact.Clear();
        observedAt = null;
    }

    public void Dispose() => Reset();
}
