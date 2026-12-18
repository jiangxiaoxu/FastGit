namespace FastGit;

public sealed class RepositoryRuleTests
{
    private static readonly string Home =
        Path.GetFullPath(Path.Combine(Path.GetTempPath(), "test-home"));

    [Theory]
    [InlineData("Code/file.txt", true)]
    [InlineData("Saved/data.lock", true)]
    [InlineData("Saved/.gitignore.bak", true)]
    [InlineData(".github/workflow", true)]
    [InlineData("nested/.GIT/HEAD", false)]
    [InlineData("nested/git~1/index", false)]
    [InlineData("folder/.gitignore", false)]
    [InlineData(".GITATTRIBUTES", false)]
    [InlineData("parent/.gitmodules", false)]
    [InlineData("folder//child", false)]
    [InlineData("folder/../child", false)]
    [InlineData("file:alternate", false)]
    [InlineData("trailing. ", false)]
    public void OrdinaryWritesNeverCoverRulesOrAmbiguousNames(string path, bool expected) =>
        Assert.Equal(expected, RepositoryLayout.OrdinaryPath(path));

    [Theory]
    [InlineData("Generated/sub/rules", "Generated/sub/rules")]
    [InlineData("Generated/../rules", "rules")]
    [InlineData(".gitignore", ".gitignore")]
    [InlineData(".git", null)]
    [InlineData(".GIT", null)]
    [InlineData(".", null)]
    [InlineData("..", null)]
    [InlineData("../test-home-copy/rules", null)]
    public void MatchesOnlyWorktreeInputs(string input, string? expected)
    {
        string path = Path.GetFullPath(input, Home);
        Assert.Equal(expected, RepositoryLayout.WorktreeInput(Home, path));
    }
}
