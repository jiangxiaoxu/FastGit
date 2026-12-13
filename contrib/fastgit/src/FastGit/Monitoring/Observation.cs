namespace FastGit;

internal sealed record Changes(bool Metadata, bool Lost, List<PathChange> Paths, string? Reason)
{
    public bool Any => Metadata || Lost || Paths.Count != 0;
}

internal sealed class Observation : IDisposable
{
    private readonly RepositoryLayout layout;
    private readonly DirectoryWatch worktree;
    private readonly DirectoryWatch? repository;
    private readonly DirectoryWatch? common;
    private readonly JournalFence? journal;
    private Stamp index;
    private readonly long created = Environment.TickCount64;
    public const int WatchOnlyLifetimeMs = 30_000;
    public bool HasJournal => journal != null;
    public bool JournalBlocked => journal?.RetryLater == true;
    public Stamp IndexStamp => index;
    public FileIdentity RootIdentity => worktree.Identity;

    public Observation(RepositoryLayout layout, bool useJournal)
    {
        this.layout = layout;
        worktree = new DirectoryWatch(layout.Root, true);
        try
        {
            if (!layout.GitDir.Equals(Path.Combine(layout.Root, ".git"), StringComparison.OrdinalIgnoreCase))
                repository = new DirectoryWatch(layout.GitDir, true);
            if (!layout.CommonDir.Equals(layout.GitDir, StringComparison.OrdinalIgnoreCase))
                common = new DirectoryWatch(layout.CommonDir, true);
            if (useJournal) journal = JournalFence.TryOpen(layout.Root);
            index = Stamp.Read(layout.IndexPath);
        }
        catch { Dispose(); throw; }
    }

    public bool StillWatchingOriginalPaths() =>
        FileIdentity.At(layout.Root) == worktree.Identity &&
        (repository == null ||
            FileIdentity.At(layout.GitDir) == repository.Identity) &&
        (common == null ||
            FileIdentity.At(layout.CommonDir) == common.Identity);

    public bool AcceptPublishedIndex(byte[] published)
    {
        // 只忽略这次自写产生的 index 通知. 其余事件保持有效, 并以最终落盘字节核实所有权.
        var before = index;
        index = Stamp.Read(layout.IndexPath);
        return index.Modified >= before.Modified && !Drain(true).Any &&
            IndexWriter.Matches(layout.IndexPath, published);
    }

    public Changes Drain(bool publishing = false)
    {
        bool Relevant(string path) => !(publishing && path.Equals("index", StringComparison.OrdinalIgnoreCase))
            && Significant(path);
        // 查询时核对通知, 卷日志及元数据. 长时间空闲, 休眠或监听失效后重新建立基线.
        bool metadata = !StillWatchingOriginalPaths() ||
            Stamp.Read(layout.IndexPath) != index || layout.HasChanged ||
            Environment.TickCount64 - created >
                (HasJournal ? 300_000 : WatchOnlyLifetimeMs);
        var parents = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? reason = journal?.Drain(parents);
        bool lost = reason != null;
        List<PathChange> events = [];
        lost |= !worktree.Drain(events);
        List<PathChange> paths = [];
        foreach (var item in events)
        {
            if (item.Path.StartsWith(".git/", StringComparison.OrdinalIgnoreCase))
                metadata |= Relevant(item.Path[5..]);
            else if (item.Path.Equals(".git", StringComparison.OrdinalIgnoreCase))
                metadata |= repository != null;
            else
            {
                paths.Add(item);
                int slash = item.Path.LastIndexOf('/');
                parents.Remove(slash < 0 ? "" : item.Path[..slash]);
            }
        }
        // 卷日志有变化而工作树通知没有覆盖对应目录时, 禁止复用原结果.
        if (parents.Any(p => !p.Equals(".git", StringComparison.OrdinalIgnoreCase) &&
            !p.StartsWith(".git/", StringComparison.OrdinalIgnoreCase)))
        {
            lost = true;
            reason = "USN directory without matching notifications";
        }
        if (repository != null)
        {
            events.Clear();
            lost |= !repository.Drain(events);
            metadata |= events.Any(e => Relevant(e.Path));
        }
        if (common != null)
        {
            events.Clear();
            lost |= !common.Drain(events);
            metadata |= events.Any(e => Significant(e.Path));
        }
        reason ??= lost ? "watcher overflow" : metadata ? "Git metadata event" :
            paths.Count > 0 ? $"{paths.Count} worktree events ({paths[0].Kind} {paths[0].Path})" : null;
        return new(metadata, lost, paths, reason);
    }

    private static bool Significant(string name)
    {
        if (name.EndsWith(".lock", StringComparison.OrdinalIgnoreCase)) return false;
        if (name.Equals("logs/refs/stash", StringComparison.OrdinalIgnoreCase)) return true;
        int slash = name.IndexOf('/');
        return (slash < 0 ? name : name[..slash]).ToLowerInvariant() is
            "index" or "head" or "commondir" or "gitdir" or "config" or "config.worktree" or "hooks" or
            "packed-refs" or "info" or "refs" or "reftable" or "shallow" or "modules" or
            "merge_head" or "merge_msg" or "merge_mode" or "squash_msg" or "cherry_pick_head" or
            "revert_head" or "bisect_log" or "rebase-merge" or "rebase-apply" or "sequencer";
    }

    public void Dispose()
    {
        journal?.Dispose();
        common?.Dispose();
        repository?.Dispose();
        worktree.Dispose();
    }
}
