namespace FastGit;

public sealed class PathQueryTests
{
    [Theory]
    [InlineData("check-ignore", "src/file")]
    [InlineData("check-ignore", "-q", "--", "--stdin")]
    [InlineData("check-ignore", "-nv", "--", "a", "b")]
    [InlineData("check-ignore", "--verbose", "--non-matching", "a")]
    [InlineData("check-attr", "--cached", "tag", "file", "other")]
    [InlineData("check-attr", "-z", "--cached", "a.b", "x-y", "builtin_objectmode", "--", "a")]
    [InlineData("check-attr", "--cached", "--all", "a")]
    [InlineData("check-attr", "--cached", "-az", "--", "--source", "--stdin", "--")]
    public void AcceptsArgvPaths(string command, params string[] args) =>
        Assert.True(PathQuery.Accepts(command, args));

    [Theory]
    [InlineData("check-ignore", "--stdin")]
    [InlineData("check-ignore", "-v", "file", "--stdin")]
    [InlineData("check-ignore", "--no-index", "file")]
    [InlineData("check-ignore", "-z", "file")]
    [InlineData("check-ignore", "-n", "file")]
    [InlineData("check-ignore", "-vq", "file")]
    [InlineData("check-ignore", "--quiet", "file", "other")]
    [InlineData("check-ignore", "--")]
    [InlineData("check-ignore", "--", ":(glob)*")]
    [InlineData("check-ignore", "--", "dir/../other")]
    [InlineData("check-attr", "tag", "--", "file")]
    [InlineData("check-attr", "--cached", "--stdin", "tag")]
    [InlineData("check-attr", "--cached", "tag", "--stdin", "file")]
    [InlineData("check-attr", "--cached", "tag", "--source=HEAD", "--", "file")]
    [InlineData("check-attr", "--source", "HEAD", "--cached", "tag", "--", "file")]
    [InlineData("check-attr", "--cached", "--no-cached", "tag", "file")]
    [InlineData("check-attr", "--cached", "tag")]
    [InlineData("check-attr", "--cached", "tag", "--")]
    [InlineData("check-attr", "--cached", "--", "file")]
    [InlineData("check-attr", "--cached", "-a", "tag", "--", "file")]
    [InlineData("check-attr", "--cached", "bad+name", "file")]
    [InlineData("check-attr", "--cached", "-a", "--", ".git/config")]
    [InlineData("check-attr", "--cached", "-a", "--", "C:/outside")]
    public void ForwardsAllOtherInputs(string command, params string[] args) =>
        Assert.False(PathQuery.Accepts(command, args));
}
