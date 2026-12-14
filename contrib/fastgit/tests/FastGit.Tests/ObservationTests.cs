using static FastGit.Observation;

namespace FastGit;

public sealed class ObservationTests
{
    [Theory]
    [InlineData("Tools/test.txt")]
    [InlineData("Tools")]
    [InlineData(".github/workflows/build.yml")]
    [InlineData("dir/.gitignore.bak")]
    [InlineData("untracked.gitattributes")]
    [InlineData("subdir/.gitmodules-old")]
    public void OrdinaryPathsAllowPeriodicVerification(string path)
    {
        var renewal = new Renewal(true);
        renewal.ObservePath(path);
        Assert.Equal(Lifetime.Current, renewal.Decide(300_000));
        Assert.Equal(Lifetime.Verify, renewal.Decide(300_001));
        renewal.ObservePath("Tools/another.txt");
        Assert.Equal(Lifetime.Verify, renewal.Decide(310_000));
    }

    [Theory]
    [InlineData(".gitignore")]
    [InlineData("Tools/.GITIGNORE")]
    [InlineData("nested/dir/.gitattributes")]
    [InlineData(".GitModules")]
    [InlineData("nested/.git")]
    [InlineData("nested/.GIT/refs/heads/main")]
    public void RulesAndNestedRepositoriesPreventRenewal(string path)
    {
        var renewal = new Renewal(true);
        renewal.ObservePath("Tools/readme");
        renewal.ObservePath(path);
        renewal.ObservePath("Tools/other");
        Assert.Equal(Lifetime.Expired, renewal.Decide(300_001));
    }

    [Fact]
    public void OrdinaryPathsNeverReinstateAnUncertainBaseline()
    {
        var renewal = new Renewal(true);
        renewal.Block();
        renewal.ObservePath("Tools/test.txt");
        Assert.Equal(Lifetime.Current, renewal.Decide(300_000));
        Assert.Equal(Lifetime.Expired, renewal.Decide(300_001));
    }

    [Fact]
    public void WatchOnlySnapshotsStillRequireAnEarlyRebuild()
    {
        var renewal = new Renewal(false);
        renewal.ObservePath("Tools/test.txt");
        Assert.Equal(Lifetime.Current, renewal.Decide(30_000));
        Assert.Equal(Lifetime.Expired, renewal.Decide(30_001));
    }
}
