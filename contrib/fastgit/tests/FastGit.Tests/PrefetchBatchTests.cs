using static FastGit.ChangeKind;

namespace FastGit;

public sealed class PrefetchBatchTests
{
    [Theory]
    [InlineData(40)]
    [InlineData(64)]
    public void RecognizesPublicationAndLateReFSNotifications(int digits)
    {
        var batch = new PrefetchBatch();
        string hash = new('a', digits);
        string pack = "objects/pack/pack-" + hash;
        Assert.True(batch.Accept("objects/pack", Modified));
        Assert.True(batch.Accept(pack + ".keep", Added));
        foreach (string suffix in new[] { "pack", "rev", "idx" })
        {
            string tmp = $"objects/pack/tmp_{suffix}_Ab1cD2";
            Assert.True(batch.Accept(tmp, Added));
            Assert.True(batch.Accept(tmp, RenamedFrom));
            Assert.True(batch.Accept(pack + "." + suffix, RenamedTo));
            Assert.True(batch.Accept(pack + "." + suffix, Modified));
        }
        Assert.True(batch.Accept(pack + ".keep", Removed));
        Assert.False(batch.Confirmed);

        const string remote = "refs/remotes/origin";
        Assert.True(batch.Accept(remote + "/HEAD.lock", Added));
        Assert.True(batch.Accept(remote + "/HEAD.lock", Removed));
        Assert.True(batch.Accept(remote, Modified));
        Assert.False(batch.Confirmed);

        const string prefetch = "refs/prefetch/remotes/origin/main";
        Assert.True(batch.Accept("refs/prefetch", Added));
        Assert.True(batch.Accept(prefetch + ".lock", RenamedFrom));
        Assert.True(batch.Accept(prefetch, RenamedTo));
        Assert.True(batch.Confirmed);

        // The same batch cannot explain a remote HEAD update, a
        // different remote or removal of the pack just published.
        Assert.False(batch.Accept(remote + "/HEAD", Modified));
        Assert.False(batch.Accept("refs/remotes/other", Modified));
        Assert.False(batch.Accept(pack + ".pack", Removed));
        Assert.False(new PrefetchBatch().Accept(pack + ".idx", Modified));
    }

    [Fact]
    public void RecognizesSplitCommitGraphReplacement()
    {
        var batch = new PrefetchBatch();
        const string dir = "objects/info/commit-graphs/";
        Assert.True(batch.Accept("objects/maintenance.lock", Added));
        Assert.True(batch.Confirmed);
        Assert.True(batch.Accept(dir + "tmp_graph_Q7rd3F", Added));
        Assert.True(batch.Accept(dir + "graph-" + new string('1', 40) +
            ".graph", RenamedTo));
        Assert.True(batch.Accept(dir + "commit-graph-chain.lock", Modified));
        Assert.True(batch.Accept(dir + "commit-graph-chain", Modified));
        Assert.True(batch.Accept(dir + "graph-" + new string('2', 40) +
            ".graph", Removed));
        Assert.True(batch.Accept("objects/maintenance.lock", Removed));
    }

    [Fact]
    public void LaterNotificationsNeedTheirOwnEvidence()
    {
        string pack = "objects/pack/pack-" + new string('b', 40) + ".pack";
        var first = new PrefetchBatch();
        Assert.True(first.Accept("objects/maintenance.lock", Added));
        Assert.True(first.Accept(pack, RenamedTo));
        Assert.True(first.Accept("refs/remotes/origin/HEAD.lock", Added));
        Assert.True(first.Confirmed);

        var next = new PrefetchBatch();
        Assert.True(next.Accept("objects/pack", Modified));
        Assert.False(next.Confirmed);
        Assert.False(next.Accept(pack, Modified));
        Assert.False(next.Accept("refs/remotes/origin", Modified));
        Assert.False(next.Accept("objects/pack", RenamedFrom));
        Assert.False(next.Accept("objects/info/commit-graphs", Removed));
    }

    [Theory]
    [InlineData("HEAD")]
    [InlineData("index")]
    [InlineData("index.lock")]
    [InlineData("config")]
    [InlineData("info/attributes")]
    [InlineData("info/exclude")]
    [InlineData("packed-refs")]
    [InlineData("refs/heads/main")]
    [InlineData("refs/heads/main.lock")]
    [InlineData("refs/prefetch-stale/main")]
    [InlineData("refs/remotes/origin/HEAD")]
    [InlineData("refs/remotes/origin/main.lock")]
    [InlineData("refs/stash")]
    [InlineData("refs/replace/original")]
    [InlineData("logs/refs/stash")]
    [InlineData("rebase-merge/git-rebase-todo")]
    [InlineData("objects/info/alternates")]
    [InlineData("objects/info/commit-graphs/graph-invalid.graph")]
    [InlineData("objects/pack/tmp_pack_other/name")]
    [InlineData("objects/pack/tmp_idx_unknown")]
    [InlineData("objects/pack/pack-bad.idx")]
    [InlineData("objects/pack/multi-pack-index")]
    [InlineData("objects/12/abcdef")]
    public void MaintenanceCannotExplainUnrelatedEvents(string path)
    {
        var batch = new PrefetchBatch();
        Assert.True(batch.Accept("objects/maintenance.lock", Added));
        foreach (var kind in Enum.GetValues<ChangeKind>())
            Assert.False(batch.Accept(path, kind));
    }
}
