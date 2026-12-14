using static FastGit.ChangeKind;

namespace FastGit;

public sealed class IndexPublicationTests
{
    private static readonly FileIdentity GitDir = new(1, (UInt128)1 << 70);
    private static readonly FileIdentity Previous = new(1, 2);
    private static readonly FileIdentity Next = new(1, (UInt128)1 << 71);
    private static readonly PublishedIndex Published = new([], Previous, Next);
    private const string Linked = "worktrees/test";

    private static void Journal(IndexPublication write, int skip = -1)
    {
        uint[] reasons = [0x100, 0x102, 0x80000200, 0x1102, 0x2102, 0x80002102];
        for (int i = 0; i < reasons.Length; i++)
        {
            if (i == skip) continue;
            write.Observe(GitDir.Id, i == 2 ? Previous.Id : Next.Id,
                reasons[i]);
        }
    }

    private static void Notifications(IndexPublication write, bool reFS,
        bool common = false, bool parent = true)
    {
        bool Accept(string path, ChangeKind kind, bool publishing = true)
        {
            if (common) path = path == "" ? Linked : Linked + "/" + path;
            return write.Accept(path, kind, publishing, common);
        }
        Assert.True(Accept("index.lock", Added, false));
        if (parent) Assert.True(Accept("", Modified, false));
        Assert.True(Accept("index.lock", Modified, false));
        if (reFS)
        {
            Assert.True(Accept("index.lock", Removed));
            Assert.True(Accept("index", Modified));
        }
        else
        {
            Assert.True(Accept("index", Removed));
            Assert.True(Accept("index.lock", RenamedFrom));
            Assert.True(Accept("index", RenamedTo));
        }
        if (parent) Assert.True(Accept("", Modified));
        if (reFS) Assert.True(Accept("index", Modified));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void RequiresThePublishedIdentityAndBothLinkedWatches(
        bool reFS, bool linked)
    {
        var write = new IndexPublication(GitDir, Previous, linked ? Linked : null);
        Journal(write);
        Notifications(write, reFS, parent: !linked);
        if (linked)
        {
            Assert.False(write.Confirmed(Published));
            Notifications(write, reFS, common: true);
        }
        Assert.True(write.Confirmed(Published));
        Assert.False(write.Confirmed(Published with { Previous = null }));
        Assert.False(write.Confirmed(Published with { Identity = null }));
        Assert.False(write.Confirmed(Published with { Previous = Next }));
        Assert.False(write.Confirmed(Published with { Identity = Previous }));
        Assert.False(write.Confirmed(Published with
        {
            Identity = Next with { Volume = 2 }
        }));
        Assert.False(write.Confirmed(Published with
        {
            Identity = Next with { Id = (ulong)Next.Id }
        }));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void MissingJournalRecordsPreventRenewal(int skip)
    {
        var write = new IndexPublication(GitDir, Previous, null);
        Notifications(write, false);
        Journal(write, skip);
        Assert.False(write.Confirmed(Published));
    }

    [Fact]
    public void ExtraOrMixedChangesCannotStandInForTheWrite()
    {
        var write = new IndexPublication(GitDir, Previous, null);
        Notifications(write, true);
        write.Observe(42, Next.Id, 0x100);
        Journal(write);
        Assert.True(write.Confirmed(Published));
        write.Observe(GitDir.Id, 42, 0x100);
        Assert.False(write.Confirmed(Published));

        write = new IndexPublication(GitDir, Previous, null);
        Notifications(write, false);
        write.Observe(GitDir.Id, 42, 0x100);
        Journal(write, skip: 0);
        Assert.False(write.Confirmed(Published));
    }

    [Theory]
    [InlineData("index")]
    [InlineData("index.lock")]
    [InlineData("worktrees/other/index.lock")]
    [InlineData("worktrees/TEST/index.lock")]
    [InlineData("worktrees/test/index.lock.lock")]
    [InlineData("worktrees/test/sub/index.lock")]
    [InlineData("worktrees/test1/index.lock")]
    public void CommonWatchRequiresThisWorktreesExactName(string path)
    {
        var write = new IndexPublication(GitDir, Previous, Linked);
        Assert.False(write.Accept(path, Added, false, true));
    }

    [Fact]
    public void LockAndPublicationHaveDistinctWindows()
    {
        var write = new IndexPublication(GitDir, Previous, null);
        Assert.False(write.Accept("index.lock", Added, true, false));
        write = new IndexPublication(GitDir, Previous, null);
        Assert.True(write.Accept("index.lock", Added, false, false));
        Assert.True(write.Accept("index.lock", Modified, false, false));
        Assert.False(write.Accept("index", Removed, false, false));
        write = new IndexPublication(GitDir, Previous, null);
        Notifications(write, false);
        Assert.False(write.Accept("index.lock", Added, true, false));
    }

    [Fact]
    public void ParentTimestampsNeedAMatchingChildAndAnUnchangedDirectory()
    {
        var write = new IndexPublication(GitDir, Previous, null);
        Assert.False(write.Accept("", Modified, false, false));
        Assert.True(write.Accept("index.lock", Added, false, false));
        Assert.True(write.Accept("", Modified, false, false));
        Assert.False(write.Accept("", Modified, false, false));
        Assert.False(write.Accept("", Removed, true, false));

        write = new IndexPublication(GitDir, Previous, null);
        Notifications(write, true);
        Journal(write);
        write.Observe(42, GitDir.Id, 0x80008000);
        Assert.False(write.Confirmed(Published));
    }
}
