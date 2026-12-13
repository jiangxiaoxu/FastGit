using System.ComponentModel;

namespace FastGit;

public sealed class DirectoryWatchTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("fastgit-watch-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void OnlyRefsAndObjectsAllowRecheckingWithoutADiskScan(
        bool refs, bool objects)
    {
        var changed = new Changes(false, false, [], null, false, refs,
            objects, default);
        Assert.True(changed.Any);
        Assert.True(changed.RefsOrObjectsOnly);
        var empty = changed with { Refs = false, Objects = false };
        Assert.False(empty.Any);
        Assert.False(empty.RefsOrObjectsOnly);
        Assert.False((changed with { Index = true }).RefsOrObjectsOnly);
        Assert.False((changed with { Lost = true }).RefsOrObjectsOnly);
        Assert.False((changed with { Metadata = true }).RefsOrObjectsOnly);
        var edit = new PathChange("tracked", ChangeKind.Modified);
        Assert.False((changed with { Paths = [edit] }).RefsOrObjectsOnly);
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
        File.Delete(file);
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
