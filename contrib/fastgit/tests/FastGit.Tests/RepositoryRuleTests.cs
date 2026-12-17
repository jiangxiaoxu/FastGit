namespace FastGit;

public sealed class RepositoryRuleTests
{
    private const string Standard = "xdg/git/ignore";
    private static readonly string Home =
        Path.GetFullPath(Path.Combine(Path.GetTempPath(), "test-home"));

    private static string[] Simple(string? value) =>
        RepositoryLayout.RuleFiles(value, Home, [Standard],
            _ => throw new InvalidOperationException());

    [Theory]
    [InlineData("config", null)]
    [InlineData("ignore", "")]
    [InlineData("attributes", null)]
    public void WatchesBothWindowsDefaultsUnlessXdgIsSet(string name, string? xdg)
    {
        string appData = Path.Combine(Home, "AppData", "Roaming");
        string windows = Path.Combine(appData, "Git", name);
        string user = Path.Combine(Home, ".config", "git", name);
        var files = RepositoryLayout.DefaultFiles(name, Home, xdg, appData);
        Assert.Equal([windows, user], files);
        Assert.Equal([user], RepositoryLayout.DefaultFiles(name, Home, xdg, ""));
        Assert.Equal([Path.Combine("xdg", "git", name)],
            RepositoryLayout.DefaultFiles(name, Home, "xdg", appData));
        Assert.Equal(["rules", windows, user], RepositoryLayout.RuleFiles(
            ":(optional)rules", Home, files, _ => throw new InvalidOperationException()));
    }

    [Theory]
    [InlineData("cmd")]
    [InlineData("bin")]
    [InlineData("ucrt64/bin")]
    [InlineData("ucrt64/libexec/git-core")]
    public void LocatesSharedSystemRules(string directory) =>
        Assert.Equal(Path.Combine(Home, "etc"), RepositoryLayout.SystemDirectory(
            Path.Combine(Home, directory, "git.exe")));

    [Fact]
    public void WatchesDefaultAndMissingOptionalCandidates()
    {
        const string path = "Generated/rules";
        Assert.Equal([Standard], Simple(null));
        Assert.Equal([path], Simple(path));
        Assert.Equal([path, Standard], Simple(":(optional)" + path));
        var file = Path.Combine(Home, "rules");
        Assert.Equal([file], Simple("~/rules"));
        Assert.Equal([file, Standard], Simple(":(optional)~/rules"));
    }

    [Theory]
    [InlineData("%(prefix)/etc/gitignore")]
    [InlineData("~someone/rules")]
    public void ExpandsTheCandidateEvenBeforeItExists(string path)
    {
        var files = RepositoryLayout.RuleFiles(":(optional)" + path,
            Home, [Standard], candidate =>
            {
                Assert.Equal(path, candidate);
                return "expanded/file";
            });
        Assert.Equal(["expanded/file", Standard], files);
    }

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
