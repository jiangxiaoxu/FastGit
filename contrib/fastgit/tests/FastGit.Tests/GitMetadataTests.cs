using static FastGit.ChangeKind;

namespace FastGit;

public sealed class GitMetadataTests
{
    [Theory]
    [InlineData("COMMIT_EDITMSG")]
    [InlineData("tools/editor/state")]
    [InlineData("rr-cache/123/preimage")]
    [InlineData("worktrees/peer/index")]
    [InlineData("worktrees/peer/index.lock")]
    [InlineData("worktrees/peer/tools/editor")]
    [InlineData("logs/refs/heads/main")]
    [InlineData("refs-backup/test")]
    [InlineData("index.backup")]
    public void UnrelatedNamesDoNotAffectOrdinaryGitInputs(string path)
    {
        foreach (var kind in new[] { Added, Modified, Removed, RenamedFrom, RenamedTo })
            Assert.Equal(GitChange.None, GitMetadata.Classify(path, kind, false, false));
    }

    [Fact]
    public void TheCurrentIndexAndTheMainIndexHaveDifferentOwners()
    {
        Assert.Equal(GitChange.Index, GitMetadata.Classify("INDEX", Modified, false, false));
        Assert.Equal(GitChange.Lock, GitMetadata.Classify("index.lock", Removed, false, false));
        Assert.Equal(GitChange.Layout, GitMetadata.Classify("sharedindex.abcd", Added, false, false));
        foreach (string path in new[] { "index", "index.lock", "sharedindex.abcd" })
            Assert.Equal(GitChange.None, GitMetadata.Classify(path, Modified, true, false));
    }

    [Fact]
    public void KeepReferencesAndDependentMetadata()
    {
        foreach (string path in new[] { "HEAD", "refs/heads/main", "logs/HEAD",
            "logs/refs/stash", "logs/refs", "logs", "BISECT_START", "ORIG_HEAD",
            "rebase-merge/done", "sequencer/todo" })
            Assert.Equal(GitChange.Refs, GitMetadata.Classify(path, RenamedFrom, false, false));
        foreach (string path in new[] { "config", "info/attributes", "hooks/post-index-change.exe",
            "branches/main", "remotes/origin", "BISECT_LOG" })
            Assert.Equal(GitChange.Layout, GitMetadata.Classify(path, Modified, false, false));
        Assert.Equal(GitChange.Objects, GitMetadata.Classify("objects/pack/p.idx", Added, false, false));
        Assert.Equal(GitChange.Lfs, GitMetadata.Classify("lfs/tmp/2", Added, false, false));
        foreach (string path in new[] { "FETCH_HEAD", "worktrees/other/HEAD",
            new string('A', 40), new string('f', 64) })
        {
            Assert.Equal(GitChange.Header, GitMetadata.Classify(path, Modified, false, false));
            Assert.Equal(GitChange.Refs, GitMetadata.Classify(path, Modified, false, true));
        }
        Assert.Equal(GitChange.Refs, GitMetadata.Classify("logs/refs/heads/main", Added, false, true));
    }

    [Fact]
    public void RootNotificationsMustAccountForEveryIdOnTheSameVolume()
    {
        UInt128 second = ((UInt128)1 << 96) | 7;
        var changes = new GitMetadataBatch(new(1, 4));
        changes.Observe(4, 7, 0x102);
        changes.Observe(4, 7, 0x80000102);
        changes.Observe(4, second, 1);
        changes.Observe(10, 11, 1);
        Assert.False(changes.Match(null));
        Assert.False(changes.Match(new(2, second)));
        Assert.False(changes.Match(new(1, 7)));
        Assert.False(changes.Match(new(1, 7)));
        Assert.True(changes.NeedsNames);
        Assert.True(changes.Match(new(1, second)));
        Assert.False(changes.NeedsNames);
    }

    [Theory]
    [InlineData(0x200u)]
    [InlineData(0x800u)]
    [InlineData(0x1000u)]
    [InlineData(0x2000u)]
    [InlineData(0x10000u)]
    [InlineData(0x100000u)]
    public void AConflictingEventCannotBeExplainedByALiveName(uint reason)
    {
        var changes = new GitMetadataBatch(new(1, 4));
        changes.Observe(4, 7, 1);
        changes.Observe(4, 7, reason);
        Assert.False(changes.Match(new(1, 7)));
    }

    [Fact]
    public void AttributeSourcesAndGitlinksCanDependOnOtherWorktrees()
    {
        foreach (var name in new[] { "NOTES_MERGE_REF", "BISECT_EXPECTED_REV",
            "MERGE_AUTOSTASH", "AUTO_MERGE", "NOTES_MERGE_PARTIAL", "ORIG_HEAD" })
        {
            Assert.Equal(GitChange.Refs, GitMetadata.Classify(name, Modified, false, true));
            Assert.Equal(GitChange.Header, GitMetadata.Classify("worktrees/peer/" + name,
                Modified, false, false));
        }
        Assert.Equal(GitChange.Layout, GitMetadata.Classify("worktrees/peer/index",
            Modified, false, false, true));
        Assert.Equal(GitChange.Layout, GitMetadata.Classify("index", Modified, true, false, true));
    }

    [Fact]
    public void UnrelatedChildrenCannotExplainAChangeToASensitiveSibling()
    {
        foreach (string path in new[] { "logs", "logs/refs" })
            Assert.Equal(GitChange.Refs, GitMetadata.ChildImpact(path));
        foreach (string path in new[] { "worktrees", "worktrees/peer" })
            Assert.Equal(GitChange.Header, GitMetadata.ChildImpact(path));
        foreach (string path in new[] { "tools", "logs/other", "worktrees/peer/tools" })
            Assert.Equal(GitChange.None, GitMetadata.ChildImpact(path));
        var changes = new GitMetadataBatch(new(1, 4));
        var parent = new JournalFence.ParentId(6, true) { FirstChild = 9 };
        Assert.True(changes.MatchesChild(parent, new(1, 9)));
        Assert.False(changes.MatchesChild(parent, new(1, 8)));
        Assert.False(changes.MatchesChild(parent, new(2, 9)));
        Assert.False(changes.MatchesChild(parent, null));
        Assert.False(changes.MatchesChild(parent with { FirstChild = 0 }, new(1, 0)));
        Assert.False(changes.MatchesChild(parent with { Ambiguous = true }, new(1, 9)));
        Assert.False(changes.MatchesChild(parent with { DeletedSubtree = true }, new(1, 9)));
    }
}
