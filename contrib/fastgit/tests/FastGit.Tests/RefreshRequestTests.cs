namespace FastGit;

public sealed class RefreshRequestTests
{
    [Fact]
    public void FlagsApplyAtTheRefreshCallback()
    {
        Assert.Equal(new RefreshRequest(false, false, true),
            RefreshRequest.Parse(["--ignore-missing", "--refresh", "--no-ignore-missing", "-q", "--"]));
        Assert.Equal(new RefreshRequest(true, true, false),
            RefreshRequest.Parse(["-zqq", "--unmerged", "--ignore-missing", "--no-ignore-missing",
                "--really-refresh", "--ignore-submodules", "--verbose"]));
    }

    [Fact]
    public void OtherWritesAndInvalidArgumentsStayNative()
    {
        foreach (var args in new string[][] {
            [], ["-q"], ["--refresh", "--refresh"], ["--refresh", "--really-refresh"],
            ["--", "--refresh"], ["--refresh", "--", "--"], ["--refresh", "--", "-q"],
            ["--refresh", "file"], ["--refresh", "-"], ["--refresh", ""],
            ["--refresh", "--stdin"], ["--refresh", "--index-info"], ["--refresh", "-qg"],
            ["--refresh", "--add"], ["--remove", "--refresh"], ["--refresh", "--force-write-index"],
            ["--no-refresh"], ["--quiet", "--refresh"], ["--ignore-submodules=all", "--refresh"]
        })
            Assert.Null(RefreshRequest.Parse(args));
    }
}
