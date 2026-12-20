using System.ComponentModel;

namespace FastGit;

public sealed class DirectoryWatchTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("fastgit-watch-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData(false, false, 64, 8192)]
    [InlineData(false, true, 64, 8192)]
    [InlineData(true, false, 64, 8192)]
    [InlineData(true, true, 16384, 131072)]
    public void OnlyFixedRecursiveWorktreesGetLargerBuffers(
        bool recursive, bool worktree, int kb, int target)
    {
        using var watch = new DirectoryWatch(_root, recursive,
            worktree: worktree);
        bool local = new DriveInfo(_root).DriveType == DriveType.Fixed;
        Assert.Equal((local ? kb : 64) * 1024, watch.BufferBytes);
        Assert.Equal(watch.BufferBytes, watch.ReadBytes);
        Assert.Equal(local ? target : 8192, watch.QueueTarget);
        int budgetMiB = local && kb == 16384 ? 32 : 2;
        Assert.Equal(budgetMiB * 1024 * 1024, watch.ByteLimit);
        Assert.Equal(0, watch.PeakBatchBytes);
        Assert.Equal(0, watch.PeakQueueBytes);
        Assert.Null(watch.LastLoss);
    }

    [Fact]
    public void ForegroundEnforcesTimeOnlyAfterThirtyTwoBatches()
    {
        using var watch = new DirectoryWatch(_root, recursive: true);
        var limit = TimeSpan.FromMilliseconds(12);
        var before = limit - TimeSpan.FromTicks(1);

        Assert.Null(watch.BatchLoss(16, 16, 31, TimeSpan.FromSeconds(1)));
        Assert.Null(watch.BatchLoss(16, 16, 32, before));
        Assert.Null(watch.BatchLoss(16, 16, 512, before));
        Assert.Equal("watcher batch limit", watch.BatchLoss(16, 16, 32, limit)?.Text());
        Assert.Equal(GapReason.WatcherBatchLimit,
            watch.BatchLoss(16, 16, 512, TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void OnlyFullReadsCanExtendTheBudgetForSmallBursts()
    {
        using var watch = new DirectoryWatch(_root, recursive: true, worktree: true);
        if (watch.BufferBytes != 16 * 1024 * 1024) return;
        int remaining = watch.ByteLimit - 64 * 1024 + 16;
        var normal = TimeSpan.FromMilliseconds(12);
        var extended = TimeSpan.FromMilliseconds(24);
        Assert.Equal(GapReason.WatcherBatchLimit, watch.BatchLoss(16, remaining, 32, normal));
        Assert.Equal(GapReason.WatcherBatchLimit,
            watch.BatchLoss(16, remaining - 1, 32, normal, largeRead: true));
        Assert.Null(watch.BatchLoss(16, remaining, 32, normal, largeRead: true));
        Assert.Null(watch.BatchLoss(16, remaining, 128,
            extended - TimeSpan.FromTicks(1), largeRead: true));
        Assert.Equal(GapReason.WatcherBatchLimit,
            watch.BatchLoss(16, remaining, 128, extended, largeRead: true));
    }

    [Fact]
    public void NotificationAndByteChecksTakePriorityOverTime()
    {
        using var watch = new DirectoryWatch(_root, recursive: true);
        int size = watch.BufferBytes;
        var elapsed = TimeSpan.FromSeconds(1);

        Assert.Null(watch.BatchLoss(size, size, 0, elapsed));
        Assert.Equal("watcher overflow", watch.BatchLoss(0, 0, 32, elapsed)?.Text());
        Assert.Equal("invalid notification",
            watch.BatchLoss(-1, 0, 32, elapsed)?.Text());
        Assert.Equal(GapReason.InvalidNotification,
            watch.BatchLoss(size + 1, size, 32, elapsed));
        Assert.Equal("watcher byte limit",
            watch.BatchLoss(size, size - 1, 32, elapsed)?.Text());
    }

    [Fact]
    public async Task ReportsNestedWritesAndDeletesAcrossDrains()
    {
        string subtree = Directory.CreateDirectory(Path.Combine(_root, "Code")).FullName;
        string file = Path.Combine(subtree, "脚本 🌐.as");
        const string relative = "Code/脚本 🌐.as";
        File.WriteAllText(file, "first");
        using var watch = new DirectoryWatch(_root, recursive: true);
        List<PathChange> changes = [];
        Assert.True(watch.Drain(changes));
        Assert.Empty(changes);

        File.AppendAllText(file, " second");
        await Task.Run(() => Expect(watch, new PathChange(relative, ChangeKind.Modified)));
        // ReFS can omit Removed while another reader still holds the
        // file. Exercise the final close here and held unlinks separately.
        File.OpenHandle(file, FileMode.Open, FileAccess.Read, FileShare.None,
            FileOptions.DeleteOnClose).Dispose();
        Expect(watch, new PathChange(relative, ChangeKind.Removed));
        File.WriteAllText(file, "third");
        Expect(watch, new PathChange(relative, ChangeKind.Added));
    }

    [Fact]
    public void ReportsBothNamesAndReplacementOfIndex()
    {
        string index = Path.Combine(_root, "index");
        string temporary = index + ".lock";
        File.WriteAllText(index, "old");
        using var watch = new DirectoryWatch(_root, recursive: false);

        File.WriteAllText(temporary, "new");
        File.Move(temporary, index, overwrite: true);
        // ReFS 覆盖已有目标时报告锁文件移除和 index 修改. 新增目标则可能收到重命名对.
        List<PathChange> replaced = [];
        Assert.True(SpinWait.SpinUntil(() =>
        {
            Assert.True(watch.Drain(replaced));
            return replaced.Any(x => x.Path == "index.lock" && x.Kind is ChangeKind.Removed or ChangeKind.RenamedFrom)
                && replaced.Any(x => x.Path == "index" && x.Kind is ChangeKind.Modified or ChangeKind.RenamedTo or ChangeKind.Added);
        }, TimeSpan.FromSeconds(3)), string.Join(", ", replaced));

        File.Move(index, Path.Combine(_root, "renamed"));
        Expect(watch, new PathChange("index", ChangeKind.RenamedFrom),
            new PathChange("renamed", ChangeKind.RenamedTo));
    }

    [Fact]
    public void WatchesImportedDirectoryAndHonorsRecursion()
    {
        string incoming = Directory.CreateDirectory(Path.Combine(_root, "outside")).FullName;
        File.WriteAllText(Path.Combine(incoming, "old"), "before");
        string target = Directory.CreateDirectory(Path.Combine(_root, "repo")).FullName;
        using var recursive = new DirectoryWatch(target, recursive: true);
        using var shallow = new DirectoryWatch(target, recursive: false);

        string imported = Path.Combine(target, "imported");
        Directory.Move(incoming, imported);
        Expect(recursive, new PathChange("imported", ChangeKind.Added));
        Expect(shallow, new PathChange("imported", ChangeKind.Added));
        File.WriteAllText(Path.Combine(imported, "new"), "after");
        File.WriteAllText(Path.Combine(target, "marker"), "done");

        Expect(recursive, new PathChange("imported/new", ChangeKind.Added));
        var changes = Expect(shallow, new PathChange("marker", ChangeKind.Added));
        Assert.DoesNotContain(changes, x => x.Path.Contains('/'));
    }

    [Fact]
    public void BackgroundBatchesRemainOrderedWithTheForegroundTail()
    {
        using var watch = new DirectoryWatch(_root, recursive: true);
        var signal = watch.Signal;
        watch.Collect();
        foreach (string name in new[] { "first", "second" })
        {
            File.WriteAllText(Path.Combine(_root, name), "new");
            Assert.True(signal.WaitOne(TimeSpan.FromSeconds(3)));
            watch.Collect();
            Assert.True(watch.CanCollect);
            Assert.Same(signal, watch.Signal);
        }
        File.Delete(Path.Combine(_root, "first"));
        var first = new PathChange("first", ChangeKind.Added);
        var second = new PathChange("second", ChangeKind.Added);
        var removed = new PathChange("first", ChangeKind.Removed);
        var changes = Expect(watch, first, second, removed);
        Assert.True(changes.IndexOf(first) < changes.IndexOf(second));
        Assert.True(changes.IndexOf(second) < changes.IndexOf(removed));
        Assert.Single(changes, item => item == first);
        Assert.Single(changes, item => item == second);
        List<PathChange> later = [];
        Assert.True(watch.Drain(later));
        Assert.DoesNotContain(first, later);
        Assert.DoesNotContain(second, later);
    }

    [Fact]
    public void IdleCollectionFoldsEditsButRetainsRenameEndpoints()
    {
        string file = Path.Combine(_root, "original");
        File.WriteAllText(file, "text");
        using var watch = new DirectoryWatch(_root, recursive: true);
        var modified = new PathChange("original", ChangeKind.Modified);
        int removed = 0;
        for (int i = 0; i < 3; ++i)
        {
            File.AppendAllText(file, " edit");
            Assert.True(watch.Signal.WaitOne(TimeSpan.FromSeconds(3)));
            removed += watch.CollectWorktree();
        }
        Assert.True(removed > 0);
        Assert.Single(watch.CollectedPaths.ToArray(), x => x == modified);
        string moved = Path.Combine(_root, "moved");
        File.Move(file, moved);
        Assert.True(watch.Signal.WaitOne(TimeSpan.FromSeconds(3)));
        watch.CollectWorktree();
        Expect(watch, modified,
            new PathChange("original", ChangeKind.RenamedFrom),
            new PathChange("moved", ChangeKind.RenamedTo));
        File.Move(moved, file);
        File.AppendAllText(file, " again");
        Assert.True(watch.Signal.WaitOne(TimeSpan.FromSeconds(3)));
        watch.CollectWorktree();
        Expect(watch, modified);
    }

    [Fact]
    public void PreviewIncludesMetadataAndDoesNotConsumeIt()
    {
        var git = Directory.CreateDirectory(
            Path.Combine(_root, ".git")).FullName;
        using var watch = new DirectoryWatch(_root, recursive: true);
        var index = new PathChange(".git/index", ChangeKind.Added);
        File.WriteAllText(Path.Combine(git, "index"), "new");
        Assert.True(SpinWait.SpinUntil(() =>
        {
            watch.Collect();
            return watch.CollectedPaths.Contains(index);
        }, TimeSpan.FromSeconds(3)));
        Assert.True(watch.CollectedPaths.Contains(index));
        Expect(watch, index);
        Assert.True(watch.CollectedPaths.IsEmpty);
    }

    [Fact]
    public void PausedCollectionKeepsTheKernelWatchArmed()
    {
        using var watch = new DirectoryWatch(_root, recursive: true)
        {
            QueueTarget = 1
        };
        File.WriteAllText(Path.Combine(_root, "before"), "1");
        Assert.True(watch.Signal.WaitOne(TimeSpan.FromSeconds(3)));
        watch.Collect();
        Assert.False(watch.CanCollect);
        Assert.True(watch.CollectedPaths.Contains(
            new PathChange("before", ChangeKind.Added)));
        File.WriteAllText(Path.Combine(_root, "tail"), "2");
        Assert.True(watch.Signal.WaitOne(TimeSpan.FromSeconds(3)));
        watch.Collect();
        Assert.False(watch.CanCollect);
        Assert.False(watch.CollectedPaths.Contains(
            new PathChange("tail", ChangeKind.Added)));
        Expect(watch, new PathChange("before", ChangeKind.Added),
            new PathChange("tail", ChangeKind.Added));
        Assert.True(watch.CanCollect);
    }

    [Fact]
    public void BackgroundOverflowPersistsOnlyOnTheAffectedWatch()
    {
        string left = Directory.CreateDirectory(
            Path.Combine(_root, "left")).FullName;
        string right = Directory.CreateDirectory(
            Path.Combine(_root, "right")).FullName;
        using var busy = new DirectoryWatch(left, recursive: true);
        using var quiet = new DirectoryWatch(right, recursive: true);
        File.WriteAllText(Path.Combine(right, "keep"), "ok");
        Assert.True(quiet.Signal.WaitOne(TimeSpan.FromSeconds(3)));
        quiet.Collect();
        File.WriteAllText(Path.Combine(left, "before"), "ok");
        Assert.True(busy.Signal.WaitOne(TimeSpan.FromSeconds(3)));
        busy.Collect();
        string prefix = Path.Combine(left, new string('x', 160));
        for (int i = 0; i < 256; i++)
            File.Create(prefix + i).Dispose();
        Assert.True(SpinWait.SpinUntil(() =>
        {
            busy.Collect();
            return !busy.CanCollect;
        }, TimeSpan.FromSeconds(3)));
        busy.Collect();
        Assert.True(busy.CollectedPaths.IsEmpty);
        Assert.False(quiet.CollectedPaths.IsEmpty);
        var prior = new PathChange("prior", ChangeKind.Modified);
        List<PathChange> changes = [prior];
        Assert.False(busy.Drain(changes));
        Assert.Equal(GapReason.WatcherOverflow, busy.LastLoss);
        Assert.Null(quiet.LastLoss);
        Assert.Equal(prior, Assert.Single(changes));
        Assert.True(busy.CanCollect);
        Assert.True(quiet.CanCollect);
        Expect(quiet, new PathChange("keep", ChangeKind.Added));
        File.WriteAllText(Path.Combine(left, "after"), "ok");
        Expect(busy, new PathChange("after", ChangeKind.Added));
        Assert.Null(busy.LastLoss);
    }

    [Fact]
    public void ShortForegroundTransfersEndAtTheNextDrainOrBackgroundRead()
    {
        using var watch = new DirectoryWatch(_root, recursive: true,
            filter: NotifyFilters.FileName, worktree: true);
        if (watch.BufferBytes != 16 * 1024 * 1024) return;

        PrimeSmallTransfer(watch);
        Assert.Equal(GapReason.InvalidNotification, watch.BatchLoss(
            watch.ReadBytes + 1, watch.ByteLimit, 0, TimeSpan.Zero));
        File.Create(Path.Combine(_root, "next")).Dispose();
        Expect(watch, new PathChange("next", ChangeKind.Added));
        Assert.Equal(watch.BufferBytes, watch.ReadBytes);

        File.Create(Path.Combine(_root, "one")).Dispose();
        Assert.True(watch.Signal.WaitOne(TimeSpan.FromSeconds(3)));
        File.Create(Path.Combine(_root, "two")).Dispose();
        watch.CollectWorktree();
        Assert.Equal(watch.BufferBytes, watch.ReadBytes);
        Expect(watch, new PathChange("one", ChangeKind.Added),
            new PathChange("two", ChangeKind.Added));
    }

    private void PrimeSmallTransfer(DirectoryWatch watch)
    {
        File.Create(Path.Combine(_root, "first")).Dispose();
        Assert.True(watch.Signal.WaitOne(TimeSpan.FromSeconds(3)));
        File.Create(Path.Combine(_root, "second")).Dispose();
        List<PathChange> changes = [];
        Assert.True(watch.Drain(changes, largeRead: true));
        Assert.Equal([new("first", ChangeKind.Added), new("second", ChangeKind.Added)],
            changes);
        Assert.Equal(1024 * 1024, watch.ReadBytes);
    }

    [Fact]
    [Trait("Category", "Slow")]
    public void SixteenMiBWatchKeepsElevenMiBThenReportsRealOverflow()
    {
        string dir = _root;
        for (int i = 0; i < 9; i++)
            dir = Path.Combine(dir, new string('d', 180));
        Directory.CreateDirectory(dir);
        string first = Path.Combine(dir, "first");
        string second = Path.Combine(dir, "second");
        File.Create(first).Dispose();
        using var regular = new DirectoryWatch(_root, recursive: true,
            filter: NotifyFilters.FileName);
        using var large = new DirectoryWatch(_root, recursive: true,
            filter: NotifyFilters.FileName, worktree: true);
        if (large.BufferBytes != 16 * 1024 * 1024) return;
        PrimeSmallTransfer(large);

        // Four names of over 1,620 UTF-16 characters per round trip.
        void Burst(int rounds)
        {
            for (int i = 0; i < rounds; i++)
            {
                File.Move(first, second);
                File.Move(second, first);
            }
        }
        Burst(900);
        Assert.False(regular.Drain([]));
        Assert.Equal(GapReason.WatcherOverflow, regular.LastLoss);
        large.CollectWorktree();
        Assert.Equal(large.BufferBytes, large.ReadBytes);
        Assert.InRange(large.PeakBatchBytes, 11 * 1024 * 1024,
            large.BufferBytes);
        Assert.InRange(large.PeakQueueBytes, large.PeakBatchBytes,
            large.ByteLimit);
        List<PathChange> changes = [];
        Assert.True(large.Drain(changes));
        Assert.Null(large.LastLoss);
        Assert.Equal(900 * 4, changes.Count);
        Assert.Equal(ChangeKind.RenamedFrom, changes[0].Kind);
        Assert.Equal(ChangeKind.RenamedTo, changes[^1].Kind);

        Burst(1350);
        large.CollectWorktree();
        Assert.False(large.Drain(changes));
        Assert.Equal(GapReason.WatcherOverflow, large.LastLoss);
        Assert.Equal(900 * 4, changes.Count);
        File.Create(Path.Combine(_root, "after")).Dispose();
        Expect(large, new PathChange("after", ChangeKind.Added));
        Assert.Null(large.LastLoss);
    }

    [Fact]
    public void OverflowInvalidatesTheBatchAndRestartsListening()
    {
        using var watch = new DirectoryWatch(_root, recursive: true);
        // 暂不消费, 仅创建通知就超过 64 KiB 的内核缓冲区.
        string prefix = Path.Combine(_root, new string('x', 160));
        for (int i = 0; i < 256; i++)
            File.Create(prefix + i).Dispose();

        var prior = new PathChange("previous", ChangeKind.Modified);
        List<PathChange> changes = [prior];
        Assert.True(SpinWait.SpinUntil(() => !watch.Drain(changes), TimeSpan.FromSeconds(3)));
        Assert.Contains(prior, changes);
        File.WriteAllText(Path.Combine(_root, "after"), "ok");
        Expect(watch, new PathChange("after", ChangeKind.Added));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DisposingPendingOrCompletedWatchIsIdempotent(bool write)
    {
        using var watch = new DirectoryWatch(_root, recursive: false);
        if (write)
            File.WriteAllText(Path.Combine(_root, "a"), "a");
        watch.Dispose();
        watch.Dispose();
        Assert.Throws<ObjectDisposedException>(() => watch.Drain([]));
    }

    [Fact]
    public void MissingDirectoryIsAnError()
    {
        Assert.Throws<Win32Exception>(() => new DirectoryWatch(Path.Combine(_root, "missing"), true));
    }

    private static List<PathChange> Expect(DirectoryWatch watch, params PathChange[] expected)
    {
        List<PathChange> changes = [];
        bool seen = SpinWait.SpinUntil(() =>
        {
            Assert.True(watch.Drain(changes));
            return expected.All(changes.Contains);
        }, TimeSpan.FromSeconds(3));
        Assert.True(seen, $"Expected {string.Join(", ", expected.AsEnumerable())}, got {string.Join(", ", changes)}");
        return changes;
    }
}
