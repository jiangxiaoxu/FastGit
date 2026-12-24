using static FastGit.Observation;

namespace FastGit;

[Collection("Volume journal")]
public sealed class ObservationTests
{
    [Fact]
    public void LinkHistoryProbeOnlyNeedsUnmatchedNonMetadataParents()
    {
        PathChange[] queued = [new("Cache/name", ChangeKind.Added),
            new(".git/index", ChangeKind.Modified), new("src/deep/file", ChangeKind.Removed)];
        Assert.False(MissingParents(["Cache", "src/deep", "Cache", ".git/refs"], queued));
        Assert.True(MissingParents(["Cache", "src"], queued));
        Assert.True(MissingParents(["cache"], queued));
        Assert.True(MissingParents([""], queued));
        Assert.False(MissingParents([""], [new("leaf", ChangeKind.Modified)]));
    }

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

    [Theory]
    [InlineData(8192, 0)]
    [InlineData(1, 65537)]
    public void LargeBatchesCompactOnlyTheRemovedSubtree(int deleted, int created)
    {
        var paths = new List<PathChange>(deleted + created + 3);
        for (int i = 0; i < deleted; i++)
            paths.Add(new($"Cache/Output/{i}", ChangeKind.Removed));
        paths.Add(new("Cache/Output", ChangeKind.Removed));
        paths.Add(new("Code/edited", ChangeKind.Modified));
        for (int i = 0; i < created; i++)
            paths.Add(new($"Cache/New{i}", ChangeKind.Added));
        var expected = paths.Skip(deleted).ToList();
        expected.Add(new("Cache", ChangeKind.Modified));
        Assert.True(Scope(paths, new JournalFence.DeletedTree(
            "Cache", deleted + 1, Created: created, DirectCreated: created)));
        Assert.Equal(expected, paths);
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
                var result = fence.Drain(parents, out _, out var trees, out _);
                if (result.Outcome != DrainOutcome.Complete && result.Gap != GapReason.DeletedDirectory)
                {
                    gaps.Add(result.Gap?.Text(result.Error) ?? result.Outcome.ToString());
                    continue;
                }
                Assert.Equal(DrainOutcome.Complete, result.Outcome);
                Assert.Contains("Scratch", parents);
                Assert.Contains("", parents);
                Assert.Equal(new JournalFence.DeletedTree("Scratch", 2,
                    Created: 2, DirectCreated: 1), Assert.Single(trees!));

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
        var tree = new JournalFence.DeletedTree("Tools", 3, Created: 3, DirectCreated: 1);
        Assert.False(Scope([.. changes], tree with { Created = 2 }));
        Assert.False(Scope([.. changes, new("Tools/Generated", ChangeKind.Added)], tree));
        Assert.True(Scope(changes, tree));
        Assert.Equal(4, changes.Count);
        Assert.Contains(new("Tools/Generated", ChangeKind.Removed), changes);
        Assert.Contains(new("Tools", ChangeKind.Modified), changes);
    }

    [Fact]
    public void NewSiblingsAndTemporaryFilesMustMatchTheirOwnParent()
    {
        var changes = Removal("Tools");
        changes.Insert(0, new("Tools/Generated/group/file", ChangeKind.Added));
        changes.AddRange(Removal("Scratch"));
        List<PathChange> kept =
        [
            new("Tools/Generated2", ChangeKind.Added),
            new("Tools/Generated2", ChangeKind.Modified),
            new("Scratch/New", ChangeKind.Added),
            new("Code/old", ChangeKind.Removed),
            new("Code/file", ChangeKind.Removed),
            new("Code/file", ChangeKind.Added),
            new("Code/file", ChangeKind.Modified)
        ];
        changes.AddRange(kept);
        var first = new JournalFence.DeletedTree("Tools", 3, Created: 2, DirectCreated: 1);
        var second = new JournalFence.DeletedTree("Scratch", 3, Created: 1, DirectCreated: 1);
        Assert.False(Scope([.. changes], first with { Created = 1 }, second with { Created = 2 }));
        Assert.False(Scope([.. changes], first with { DirectCreated = 2 },
            second with { DirectCreated = 0 }));
        Assert.True(Scope(changes, first, second));
        Assert.Equal([new("Tools/Generated", ChangeKind.Removed),
            new("Scratch/Generated", ChangeKind.Removed), .. kept,
            new("Tools", ChangeKind.Modified), new("Scratch", ChangeKind.Modified)], changes);
    }

    [Fact]
    public void AWriteToASiblingCannotBeExplainedByALaterCreation()
    {
        var changes = Removal("Tools");
        changes.Add(new("Tools/New", ChangeKind.Modified));
        changes.Add(new("Tools/New", ChangeKind.Added));
        Assert.False(Scope(changes, new JournalFence.DeletedTree("Tools", 3,
            Created: 1, DirectCreated: 1)));
    }

    [Theory]
    [InlineData("Tools/Keep", "Tools/Keep/file", true)]
    [InlineData("Tools/Keep", "Tools/Keep/file", true, (int)ChangeKind.Added)]
    [InlineData(null, "Tools/Keep/file", false)]
    [InlineData("Tools/keep", "Tools/Keep/file", false)]
    [InlineData("Tools/Keep", null, false)]
    [InlineData("Tools/Keep", "Tools/keep/file", false)]
    [InlineData("Tools/Keep", "Tools/Keep/sub/file", false)]
    [InlineData("Tools/Keep", "Tools/Other/file", false)]
    [InlineData("Tools/Keep", "Tools/Keep/file", false, (int)ChangeKind.Modified)]
    public void AModifiedSiblingNeedsItsExactJournalParentAndADirectChildChange(
        string? parent, string? child, bool accepted, int kind = (int)ChangeKind.Removed)
    {
        var tree = new JournalFence.DeletedTree("Tools", 2, Created: 1, DirectCreated: 1);
        JournalFence.FileEdits edits = default;
        if (parent != null) edits.StructuralParents = [parent];
        List<PathChange> paths =
            [new("Tools/Old/file", ChangeKind.Removed), new("Tools/Old", ChangeKind.Removed),
             new("Tools/New", ChangeKind.Added)];
        if (child != null) paths.Add(new(child, (ChangeKind)kind));
        paths.Add(new("Tools/Keep", ChangeKind.Modified));

        bool rules = false;
        var expected = paths.Skip(1).ToList();
        expected.Add(new("Tools", ChangeKind.Modified));
        if (accepted)
        {
            var wrong = (ChangeKind)kind == ChangeKind.Removed
                ? tree with { Count = 3 } : tree with { Created = 2 };
            Assert.False(ScopeDeletions([wrong], [.. paths], ref rules, edits));
        }
        Assert.Equal(accepted, ScopeDeletions([tree], paths, ref rules, edits));
        Assert.False(rules);
        if (accepted) Assert.Equal(expected, paths);
    }

    [Fact]
    public void InterleavedSiblingRemovalsCannotShareEvidence()
    {
        var tree = new JournalFence.DeletedTree("Tools", 2, Created: 1, DirectCreated: 1);
        List<string> parents = ["Tools/A", "Tools/B", "Tools/C"];
        var edits = new JournalFence.FileEdits { StructuralParents = parents };
        List<PathChange> paths =
        [
            new("Tools/A/file", ChangeKind.Removed), new("Tools/B/file", ChangeKind.Removed),
            new("Tools/A", ChangeKind.Modified), new("Tools/C/file", ChangeKind.Removed),
            new("Tools/B", ChangeKind.Modified), new("Tools/Old/file", ChangeKind.Removed),
            new("Tools/C", ChangeKind.Modified), new("Tools/Old", ChangeKind.Removed),
            new("Tools", ChangeKind.Modified), new("Tools/New", ChangeKind.Added)
        ];
        bool rules = false;
        foreach (string parent in parents)
        {
            var missing = edits with { StructuralParents = parents.FindAll(p => p != parent) };
            Assert.False(ScopeDeletions([tree], [.. paths], ref rules, missing));
            var incomplete = paths.ToList();
            Assert.True(incomplete.Remove(new(parent + "/file", ChangeKind.Removed)));
            Assert.False(ScopeDeletions([tree], incomplete, ref rules, edits));
        }

        var expected = paths.FindAll(p => p.Path is not ("Tools/Old/file" or "Tools"));
        expected.Add(new("Tools", ChangeKind.Modified));
        Assert.True(ScopeDeletions([tree], paths, ref rules, edits));
        Assert.False(rules);
        Assert.Equal(expected, paths);
    }

    [Theory]
    [InlineData("Tools/Generated", 2)]
    [InlineData("Tools/generated", 2)]
    [InlineData("Tools/Fresh", 2)]
    [InlineData("Tools/fresh", 2)]
    [InlineData("tools/Other", 2)]
    [InlineData("Code/Other", 2)]
    [InlineData("Tools/.GITATTRIBUTES", 2)]
    [InlineData("Tools/Fresh/.gitignore", 1)]
    [InlineData("Tools/Generated/other", 1)]
    [InlineData("Tools/generated/other", 1)]
    public void AddedNamesMustBeDistinctAndOutsideTheDeletedTree(string path, int direct)
    {
        var changes = Removal("Tools");
        changes.Add(new("Tools/Fresh", ChangeKind.Added));
        changes.Add(new(path, ChangeKind.Added));
        Assert.False(Scope(changes, new JournalFence.DeletedTree("Tools", 3,
            Created: direct, DirectCreated: direct)));
    }

    [Theory]
    [InlineData("Assets")]
    [InlineData("assets")]
    [InlineData("Assets/Tools")]
    [InlineData("Assets/tools")]
    public void ReplacingASurvivingParentOrAncestorBreaksTheMatch(string path)
    {
        var changes = Removal("Assets/Tools");
        changes.Add(new("Assets/Tools/New", ChangeKind.Added));
        changes.Add(new(path, ChangeKind.Removed));
        changes.Add(new(path, ChangeKind.Added));
        Assert.False(Scope(changes, new JournalFence.DeletedTree("Assets/Tools", 3,
            Created: 1, DirectCreated: 1)));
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
    public void AStructuralChangeAtTheRootRelistsAllDirectoriesWithoutAnEmptyPath()
    {
        var changes = Removal("Tools");
        changes.Add(new("other", ChangeKind.Added));
        var edits = new JournalFence.FileEdits { StructuralParents = [""] };
        bool rules = false;
        Assert.True(ScopeDeletions([new("Tools", 3)], changes, ref rules, edits));
        Assert.True(rules);
        Assert.Equal([new("Tools/Generated", ChangeKind.Removed),
            new("other", ChangeKind.Added), new("Tools", ChangeKind.Modified)], changes);
    }

    [Fact]
    public void AReportedSiblingCannotHideAnUnlinkedRuleOrDirectory()
    {
        List<PathChange> changes = [new("Code/anchor", ChangeKind.Modified)];
        Assert.False(RelistParents(changes, ["Code"]));
        Assert.Contains(new PathChange("Code", ChangeKind.Modified), changes);
        Assert.True(RelistParents(changes, ["", "Other"]));
        Assert.DoesNotContain(changes, change => change.Path.Length == 0);
    }

    [Fact]
    public void TheReadBudgetExcludesOnlyTopLevelGitMetadata()
    {
        PathChange[] queued =
        [
            new(".git", ChangeKind.Modified), new(".GIT", ChangeKind.Modified),
            new(".git/index.lock", ChangeKind.Added), new(".Git/refs/main", ChangeKind.Removed),
            new(".github/workflow", ChangeKind.Added), new(".gitignore", ChangeKind.Modified),
            new("Nested/.git", ChangeKind.Modified),
            new("Code/file", ChangeKind.Removed), new("Code/file", ChangeKind.Added)
        ];
        Assert.Equal(0, WorktreeChanges(queued.AsSpan(0, 4)));
        Assert.Equal(5, WorktreeChanges(queued));
    }

    private sealed class ProbeClock(int elapsed) : TimeProvider
    {
        public int Reads { get; private set; }
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Reads++ == 0 ? 0 : elapsed;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyANewIndexIdentityEndsTheScanAndTheDrainStillSeesIt(bool external)
    {
        if (!OperatingSystem.IsWindows()) return;
        var temp = Directory.CreateTempSubdirectory("fastgit-index-signal-");
        try
        {
            var root = temp.CreateSubdirectory("work");
            string git = external ? temp.CreateSubdirectory("metadata").FullName :
                root.CreateSubdirectory(".git").FullName;
            string index = Path.Combine(git, "index");
            File.WriteAllText(index, "before");
            var original = FileIdentity.At(index)!.Value;
            using var watch = new Observation(new(root.FullName, git, git, index, 20), false, new(), null);
            var signal = watch.Signals[^1];

            File.AppendAllText(index, " in place");
            Assert.True(signal.WaitOne(TimeSpan.FromSeconds(3)));
            watch.Collect(original, out bool changed);
            Assert.False(changed);
            Assert.True(watch.Drain(_ => { }, true).Index);

            File.WriteAllText(index + ".lock", "after");
            File.Move(index + ".lock", index, true);
            Assert.True(SpinWait.SpinUntil(() =>
            {
                watch.Collect(original, out bool replaced);
                return replaced;
            }, TimeSpan.FromSeconds(3)));
            watch.SetIndex(FileIdentity.At(index)!.Value);
            var result = watch.Drain(_ => { }, true);
            Assert.Equal(DrainOutcome.Complete, result.Outcome);
            Assert.True(result.Index);
        }
        finally { temp.Delete(true); }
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
            // 136 queued writes give a busy foreground read its first extra millisecond.
            var files = Enumerable.Range(0, 136).Select(i =>
            {
                string file = Path.Combine(root.CreateSubdirectory($"d{i}").FullName, "file");
                File.WriteAllText(file, "before");
                return (Path: file, Relative: $"d{i}/file", Id: FileIdentity.At(file)!.Value.Id);
            }).ToArray();

            // Other processes can remove an unrelated parent on this volume.
            List<string> gaps = [];
            bool Retry(Changes result)
            {
                if (result.Result.Gap is GapReason.MissingParent or
                    GapReason.ParentPathUnavailable or GapReason.ParentOpenFailed)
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
                    watch.Collect(null, out _);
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
                    clock: new ProbeClock(expire ? 1000 : 40));
                Assert.False(next.Deferred);
                if (!moveIndexDirectory && Retry(next)) continue;
                if (expire || moveIndexDirectory)
                {
                    Assert.True(next.Lost);
                    Assert.Equal(expire ? "USN time limit" : "directory identity changed", next.Reason);
                    if (expire)
                    {
                        var gap = Assert.IsType<GapContext>(next.GapContext);
                        Assert.True(gap.UsnFirst <= gap.UsnStart && gap.UsnStart < gap.UsnEnd);
                        Assert.True(gap.UsnCursorAgeMs >= 0);
                        Assert.Equal(queued, gap.QueuedWorktreePaths);
                        Assert.Equal(0, gap.QueuedIndexPaths);
                    }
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
