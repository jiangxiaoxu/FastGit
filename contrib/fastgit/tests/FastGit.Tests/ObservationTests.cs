using static FastGit.Observation;

namespace FastGit;

[Collection("Volume journal")]
public sealed class ObservationTests
{
    private static List<PathChange> Removal(string parent)
    {
        string top = parent + "/Generated";
        return
            [new(top + "/group/file", ChangeKind.Removed),
             new(top + "/group", ChangeKind.Modified),
             new(top + "/group", ChangeKind.Removed),
             new(top, ChangeKind.Modified), new(top, ChangeKind.Removed)];
    }

    private static bool Scope(List<PathChange> paths, params JournalFence.DeletedTree[] trees)
    {
        bool rules = false;
        bool success = ScopeDeletions(trees, paths, ref rules);
        Assert.False(rules);
        return success;
    }

    [Theory]
    [InlineData("Tools", true)]
    [InlineData("Tools/nested", true)]
    [InlineData("Code/Generated", true)]
    [InlineData("Code", true)]
    [InlineData(".git", false)]
    [InlineData("Tools/.GIT/refs", false)]
    [InlineData("Tools/../Code", false)]
    public void InvalidatesTheSurvivingParentWithoutAnIndexOrIgnoreScan(string parent, bool expected)
    {
        var paths = Removal(parent);
        Assert.Equal(expected, Scope(paths, new JournalFence.DeletedTree(parent, 3)));
        if (expected) Assert.Equal([new(parent + "/Generated", ChangeKind.Removed),
            new(parent, ChangeKind.Modified)], paths);
        else Assert.Equal(5, paths.Count);
    }

    [Fact]
    public void LargeDeletionsKeepOnlyTheRemovedRootAndTheSurvivingParent()
    {
        const int count = 8192;
        var paths = new List<PathChange>();
        for (int i = 0; i < count; i++)
            paths.Add(new($"Cache/Output/{i}", ChangeKind.Removed));
        paths.Add(new("Cache/Output", ChangeKind.Removed));
        paths.Add(new("Code/edited", ChangeKind.Modified));
        Assert.True(Scope(paths, new JournalFence.DeletedTree("Cache", count + 1)));
        Assert.Equal([new("Cache/Output", ChangeKind.Removed),
            new("Code/edited", ChangeKind.Modified), new("Cache", ChangeKind.Modified)], paths);
    }

    [Theory]
    [InlineData(0, "Tools/Generated/group/file", (int)ChangeKind.Added)]
    [InlineData(0, "Tools/Generated/group/file", (int)ChangeKind.RenamedTo)]
    [InlineData(0, "Tools/Generated/group/file", (int)ChangeKind.RenamedFrom)]
    [InlineData(0, "Tools/Generated/Group/file", (int)ChangeKind.Removed)]
    [InlineData(0, "Tools/Generated/group", (int)ChangeKind.Removed)]
    [InlineData(0, "Tools/Generated/.git", (int)ChangeKind.Removed)]
    [InlineData(0, "Tools/sibling", (int)ChangeKind.Removed)]
    [InlineData(0, "Code/file", (int)ChangeKind.Removed)]
    [InlineData(1, "Tools/sibling", (int)ChangeKind.Modified)]
    [InlineData(4, "Tools/Generated", (int)ChangeKind.Modified)]
    [InlineData(4, "tools/Generated", (int)ChangeKind.Removed)]
    public void RequiresOneExactRemovedTree(
        int position, string path, int kind)
    {
        var paths = Removal("Tools");
        paths[position] = new(path, (ChangeKind)kind);
        Assert.False(Scope(paths, new JournalFence.DeletedTree("Tools", 3)));
    }

    [Fact]
    public void LocalJournalMatchesTemporaryTreeAndConcurrentTrackedEdit()
    {
        var root = Directory.CreateTempSubdirectory("fastgit-relist-");
        try
        {
            string tracked = Path.Combine(root.FullName, "tracked");
            File.WriteAllText(tracked, "initial");
            var scratch = root.CreateSubdirectory("Scratch");

            // The volume journal can also contain unrelated parents
            // that disappeared before the drain. Retry those gaps only.
            List<string> gaps = [];
            for (int attempt = 0; attempt < 8; attempt++)
            {
                using var watch = new DirectoryWatch(root.FullName, true);
                using var fence = JournalFence.TryOpen(root.FullName);
                if (fence == null) return;
                var tmp = scratch.CreateSubdirectory("Generated");
                File.WriteAllText(Path.Combine(tmp.FullName, "cache"), "x");
                watch.CollectWorktree();
                tmp.Delete(recursive: true);
                File.AppendAllText(tracked, "edit");

                HashSet<string> parents = new(StringComparer.Ordinal);
                var gap = fence.Drain(parents, out _, out var trees, out _);
                if (gap != null && gap != JournalFence.DeletedDirectory)
                {
                    gaps.Add(gap);
                    continue;
                }
                Assert.Null(gap);
                Assert.Contains("Scratch", parents);
                Assert.Contains("", parents);
                Assert.Equal(new JournalFence.DeletedTree("Scratch", 2,
                    Created: 2), Assert.Single(trees!));

                List<PathChange> changes = [];
                Assert.True(SpinWait.SpinUntil(() =>
                {
                    Assert.True(watch.Drain(changes));
                    return changes.Contains(new("tracked", ChangeKind.Modified));
                }, TimeSpan.FromSeconds(3)));
                var incomplete = changes.ToList();
                Assert.True(incomplete.Remove(new("Scratch/Generated/cache", ChangeKind.Removed)));
                Assert.False(Scope(incomplete, trees!.ToArray()));
                Assert.True(Scope(changes, trees!.ToArray()), string.Join(", ", changes));
                Assert.Contains(new("tracked", ChangeKind.Modified), changes);
                Assert.Contains(new("Scratch/Generated", ChangeKind.Removed), changes);
                Assert.Contains(new("Scratch", ChangeKind.Modified), changes);
                return;
            }
            Assert.Fail("Unable to resolve a continuous USN batch. " +
                string.Join(", ", gaps));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public void TemporaryTreesNeedEveryCreationAndRemoval()
    {
        var changes = Removal("Tools");
        changes.InsertRange(0,
        [
            new("Tools/Generated", ChangeKind.Added),
            new("Tools/Generated/group", ChangeKind.Added),
            new("Tools/Generated/group/file", ChangeKind.Added),
            new("Tools", ChangeKind.Modified),
            new("Code/file", ChangeKind.Modified),
            new("Logs/active.log", ChangeKind.Modified)
        ]);
        var tree = new JournalFence.DeletedTree("Tools", 3, Created: 3);
        Assert.False(Scope([.. changes], tree with { Created = 2 }));
        Assert.False(Scope([.. changes, new("Tools/Generated", ChangeKind.Added)], tree));
        Assert.True(Scope(changes, tree));
        Assert.Equal(4, changes.Count);
        Assert.Contains(new("Tools/Generated", ChangeKind.Removed), changes);
        Assert.Contains(new("Tools", ChangeKind.Modified), changes);
    }

    [Fact]
    public void RequiresSeparateCountsAndClosedForestsPerParent()
    {
        var changes = Removal("Tools");
        changes.AddRange(Removal("Scratch"));
        var first = new JournalFence.DeletedTree("Tools", 3);
        var second = new JournalFence.DeletedTree("Scratch", 3);
        Assert.True(Scope([.. changes], first, second));
        Assert.False(Scope([.. changes], first, first));
        Assert.False(Scope([.. changes], first with { Count = 2 }, second with { Count = 4 }));
        changes.Add(new("Tools/other", ChangeKind.Removed));
        first = first with { Count = 4 };
        Assert.False(Scope([.. changes], first, second));
        Assert.True(Scope(changes, first with { Roots = 2 }, second));
        Assert.Equal(5, changes.Count);
        Assert.Contains(new("Tools", ChangeKind.Modified), changes);
        Assert.Contains(new("Tools/Generated", ChangeKind.Removed), changes);
        Assert.Contains(new("Tools/other", ChangeKind.Removed), changes);
        Assert.Contains(new("Scratch", ChangeKind.Modified), changes);
        Assert.Contains(new("Scratch/Generated", ChangeKind.Removed), changes);
    }

    [Theory]
    [InlineData("Tools/.gitignore")]
    [InlineData("Tools/.GITATTRIBUTES")]
    [InlineData("Tools/Generated/.gitmodules")]
    [InlineData("nested/.git/index")]
    [InlineData("Tools/../outside")]
    public void ADeletedTreeCannotHideAnAmbiguousRuleEdit(string path)
    {
        var changes = Removal("Tools");
        changes.Add(new(path, ChangeKind.Modified));
        Assert.False(Scope(changes, new JournalFence.DeletedTree("Tools", 3)));
    }

    [Fact]
    public void AReportedSiblingCannotHideAnUnlinkedRuleOrDirectory()
    {
        List<PathChange> changes = [new("Code/anchor", ChangeKind.Modified)];
        Assert.False(InvalidateLinkedParents(changes, ["Code"]));
        Assert.Contains(new PathChange("Code", ChangeKind.Modified), changes);
        Assert.True(InvalidateLinkedParents(changes, ["", "Other"]));
        Assert.DoesNotContain(changes, change => change.Path.Length == 0);
    }

    private sealed class ProbeClock(int elapsed) : TimeProvider
    {
        public int Reads { get; private set; }
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Reads++ == 0 ? 0 : elapsed;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void AShortTimeoutLeavesTheBatchForTheForeground(bool expire, bool moveIndexDirectory)
    {
        if (!OperatingSystem.IsWindows()) return;
        var temp = Directory.CreateTempSubdirectory("fastgit-retry-");
        try
        {
            var root = temp.CreateSubdirectory("worktree");
            string git = temp.CreateSubdirectory("metadata").FullName;
            string index = Path.Combine(git, "index");
            File.WriteAllText(Path.Combine(root.FullName, ".git"), $"gitdir: {git}");
            File.WriteAllText(index, "original");
            var layout = new RepositoryLayout(root.FullName, git, git, index, 20);
            // Only the writes should trigger the 129th distinct parent.
            var files = Enumerable.Range(0, 130).Select(i =>
            {
                string file = Path.Combine(root.CreateSubdirectory($"d{i}").FullName, "file");
                File.WriteAllText(file, "before");
                return (Path: file, Relative: $"d{i}/file", Id: FileIdentity.At(file)!.Value.Id);
            }).ToArray();

            // Other processes can remove an unrelated parent on this volume.
            List<string> gaps = [];
            bool Retry(Changes result)
            {
                if (result.Lost && (result.Reason is "USN missing parent" or
                    "USN parent path unavailable" ||
                    result.Reason?.StartsWith("USN parent open failed:", StringComparison.Ordinal) == true))
                {
                    gaps.Add($"{result.Reason} {result.GapDetail}");
                    return true;
                }
                return false;
            }

            for (int attempt = 0; attempt < 8; attempt++)
            {
                using var watch = new Observation(layout, true, new(), null);
                if (!watch.HasJournal) return;
                var fills = new CacheFills();
                var token = fills.Begin(123, CacheKind.Tracked, "stat", false);
                foreach (var file in files) File.AppendAllText(file.Path, "edit");
                Assert.True(SpinWait.SpinUntil(() =>
                {
                    watch.Collect();
                    return watch.QueuedPaths >= files.Length;
                }, TimeSpan.FromSeconds(3)));

                int queued = watch.QueuedPaths;
                var observed = new HashSet<UInt128>();
                var clock = new ProbeClock(20);
                void Observe(UInt128 id)
                {
                    observed.Add(id);
                    fills.Observe(id);
                }

                void CheckDeferred(Changes result)
                {
                    Assert.True(result.Deferred, result.Reason);
                    Assert.False(result.Lost);
                    Assert.False(result.Index);
                    Assert.Empty(result.Paths);
                    Assert.Empty(observed);
                    Assert.True(fills.Owns(123, token));
                    Assert.Equal(queued, watch.QueuedPaths);
                }

                var first = watch.Drain(Observe, false, clock: clock);
                if (Retry(first)) continue;
                CheckDeferred(first);
                int reads = clock.Reads;
                Assert.True(reads > 1);
                Assert.False(watch.WarmJournal());
                Assert.Equal(0, watch.JournalPagesPrefetched);
                CheckDeferred(watch.Drain(Observe, false, clock: clock));
                Assert.Equal(reads, clock.Reads);

                if (moveIndexDirectory) Directory.Move(git, git + "-moved");
                var next = watch.Drain(Observe, !moveIndexDirectory,
                    clock: new ProbeClock(expire ? 40 : 0));
                Assert.False(next.Deferred);
                if (!moveIndexDirectory && Retry(next)) continue;
                if (expire || moveIndexDirectory)
                {
                    Assert.True(next.Lost);
                    Assert.Equal(expire ? "USN time limit" : "directory identity changed", next.Reason);
                    return;
                }
                Assert.False(next.Lost, next.Reason);
                Assert.False(next.Index);
                Assert.Equal(0, watch.QueuedPaths);
                fills.Observe(next.Paths);
                Assert.NotNull(fills.Take(123, token, out var ids, out var delta));
                foreach (var file in files)
                {
                    Assert.Contains(file.Id, ids);
                    Assert.Contains(new PathChange(file.Relative, ChangeKind.Modified), delta);
                }

                // A successful retry must also re-enable ordinary short reads.
                observed.Clear();
                File.AppendAllText(index, "again");
                Assert.True(watch.Signals[1].WaitOne(TimeSpan.FromSeconds(3)));
                var resumed = watch.Drain(Observe, false, clock: new ProbeClock(0));
                if (Retry(resumed)) continue;
                Assert.False(resumed.Deferred);
                Assert.False(resumed.Lost, resumed.Reason);
                Assert.True(resumed.Index);
                Assert.Contains(FileIdentity.At(index)!.Value.Id, observed);
                return;
            }
            Assert.Fail("Unable to resolve a continuous USN batch. " + string.Join(", ", gaps));
        }
        finally { temp.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyTheIndexReportedByGitInvalidatesTheIndexView(bool linked)
    {
        if (!OperatingSystem.IsWindows()) return;
        var directory = Directory.CreateTempSubdirectory("fastgit-observe-index-");
        try
        {
            string root = directory.CreateSubdirectory("worktree").FullName;
            string git = directory.CreateSubdirectory(linked ? "common" : "worktree/.git").FullName;
            string actual = linked ? directory.CreateSubdirectory("common/worktrees/test").FullName : git;
            if (linked) File.WriteAllText(Path.Combine(root, ".git"), $"gitdir: {actual}");
            string index = Path.Combine(actual, "index");
            File.WriteAllText(index, "original");
            var layout = new RepositoryLayout(root, actual, git, index, 20);
            using var watch = new Observation(layout, false, new(), null);
            var before = FileIdentity.At(index)!.Value;
            watch.SetIndex(before);
            File.WriteAllText(Path.Combine(git, "HEAD"), "another commit");
            File.WriteAllText(Path.Combine(git, "config"), "# config");
            File.WriteAllText(Path.Combine(git, "index.lock"), "staged");
            if (linked) File.WriteAllText(Path.Combine(git, "index"), "other worktree");
            File.WriteAllText(Path.Combine(root, "tracked"), "change");
            var paths = new List<PathChange>();
            Assert.True(SpinWait.SpinUntil(() =>
            {
                var delta = watch.Drain(_ => { }, false);
                Assert.False(delta.Index);
                Assert.False(delta.Lost);
                paths.AddRange(delta.Paths);
                return paths.Count > 0;
            }, TimeSpan.FromSeconds(3)));
            Assert.All(paths, item => Assert.Equal("tracked", item.Path));

            File.WriteAllText(Path.Combine(actual, "new"), "new index");
            File.Move(Path.Combine(actual, "new"), index, true);
            Assert.True(watch.Drain(_ => { }, false).Index);
            watch.SetIndex(FileIdentity.At(index)!.Value);
            Assert.True(SpinWait.SpinUntil(() => !watch.Drain(_ => { }, false).Index,
                TimeSpan.FromSeconds(3)));
            File.AppendAllText(index, "same ID");
            Assert.True(SpinWait.SpinUntil(() => watch.Drain(_ => { }, false).Index,
                TimeSpan.FromSeconds(3)));
        }
        finally { directory.Delete(recursive: true); }
    }
}
