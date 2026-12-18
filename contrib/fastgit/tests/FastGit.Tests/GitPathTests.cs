using System.Text;
using static FastGit.IndexFixture;

namespace FastGit;

public sealed class GitPathTests
{
    [Fact]
    public void OnlyABuiltinAliasCanTrimOneMatchingExecDirectory()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string root = @"D:\Program Files\Git";
        const string exec = "D:/Program Files/Git/ucrt64/libexec/git-core";
        var env = new Dictionary<string, string?>
        {
            ["PATH"] = exec + ";" + root + @"\ucrt64\bin",
            ["GIT_EXEC_PATH"] = exec
        };
        Assert.Equal(0, Git.AliasPrefix(env, root));
        env["FASTGIT_BUILTIN_ALIAS"] = "1";
        Assert.Equal(exec.Length + 1, Git.AliasPrefix(env, root));
        Assert.Equal(0, Git.AliasPrefix(env, root + "-other"));
        env["PATH"] = exec + "-other;" + env["PATH"];
        Assert.Equal(0, Git.AliasPrefix(env, root));
    }

    [Fact]
    public void GitPathOrderingMatchesUtf8EvenAcrossTheSurrogateRange()
    {
        string[] names = ["", "a", "a/", "a/中", "a/\ue000", "a/\U00010000", "a/\U00010001", "a/\U00020000"];
        foreach (string left in names)
        foreach (string right in names)
        {
            int expected = Encoding.UTF8.GetBytes(left).AsSpan().SequenceCompareTo(Encoding.UTF8.GetBytes(right));
            Assert.Equal(Math.Sign(expected), Math.Sign(GitPath.Compare(left, right)));
        }

        var index = GitIndex.Parse(Create(2, [Entry("a/\ue000"), Entry("a/\U00010000"), Entry("a/\U00010001")]));
        Assert.Equal("a/\U00010000", index.Entries[1].Path);
    }

    [Fact]
    public void GitPathQuotesControlCharactersRegardlessOfQuotePath()
    {
        const string path = "a b/中\U00010000";
        Assert.Equal("\"a b/\\344\\270\\255\\360\\220\\200\\200\"", GitPath.Quote(path));
        Assert.Equal(path, GitPath.Quote(path, false));
        Assert.Equal("\"a b/中\U00010000\\t\"", GitPath.Quote(path + "\t", false));
        Assert.Equal("plain name", GitPath.Quote("plain name"));
        foreach (bool quotePath in new[] { true, false })
        {
            Assert.Equal("\"\\001\\a\\b\\t\\n\\v\\f\\r\\037\\\"\\\\\\177\"",
                GitPath.Quote("\u0001\a\b\t\n\v\f\r\u001f\"\\\u007f", quotePath));
        }
    }
}
