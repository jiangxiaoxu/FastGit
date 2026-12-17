using System.Text;
using static FastGit.IndexFixture;

namespace FastGit;

public sealed class LsFilesTests
{
    private const string Oid = "0102030405060708090a0b0c0d0e0f1011121314";

    private static GitIndex Example() => GitIndex.Parse(Create(3,
    [
        Entry("-s"),
        Entry("Script-old"),
        Entry("Script.last"),
        Entry("Script/a file.as", version: 3, mode: 0x81ed, extra: 0x4000),
        Entry("Script/中文.as", assumeValid: true),
        Entry("Script0", version: 3, extra: 0x2000),
        Entry("link", mode: 0xa000),
        Entry("mod", mode: 0xe000),
        Entry("z", stage: 1),
        Entry("z", stage: 2),
        Entry("z", stage: 3),
    ]));

    private static void Check(string expected, GitIndex index, string[] args, bool quotePath = true)
    {
        Assert.False(Assert.IsType<LsFiles.Options>(LsFiles.Parse(args)).UseGit);
        byte[]? result = LsFiles.Render(index, args, quotePath);
        Assert.NotNull(result);
        Assert.Equal(Encoding.UTF8.GetBytes(expected), result);
    }

    [Fact]
    public void PreservesIndexOrderAndAllStagesByDefault()
    {
        const string expected = "-s\nScript-old\nScript.last\nScript/a file.as\n"
            + "\"Script/\\344\\270\\255\\346\\226\\207.as\"\nScript0\nlink\nmod\nz\nz\nz\n";
        var index = Example();
        Check(expected, index, []);
        Check(expected, index, ["--cached", "--full-name", "--", "."]);
        Check("", GitIndex.Parse(Create(2, [])), ["-svz"]);
    }

    [Fact]
    public void RendersStageModeAndTagsWithoutEscapingNulDelimitedPaths()
    {
        string expected = $"S 100755 {Oid} 0\tScript/a file.as\0"
            + $"h 100644 {Oid} 0\tScript/中文.as\0H 100644 {Oid} 0\tScript0\0"
            + $"H 120000 {Oid} 0\tlink\0H 160000 {Oid} 0\tmod\0";
        Check(expected, Example(), ["-csvz", "--", "mod", "link", "Script0", "Script/"]);
        Check("S Script/a file.as\nH Script/中文.as\n", Example(), ["-t", "--", "Script"], quotePath: false);
    }

    [Fact]
    public void SupportsSha256AndFullObjectNames()
    {
        var index = GitIndex.Parse(Create(2, [Entry("a", hashLength: 32)], hashLength: 32), hashLength: 32);
        string expected = $"100644 {Oid}15161718191a1b1c1d1e1f20 0\ta\n";
        Check(expected, index, ["--stage"]);
        Check(expected, index, ["-s", "--abbrev=0"]);
        Check(expected, index, ["-s", "--abbrev=64"]);
        Check(expected, index, ["-s", "--abbrev=8", "--no-abbrev"]);
        Assert.Null(LsFiles.Render(index, ["-s", "--abbrev=40"]));
        Check($"100644 {Oid} 0\t-s\n", Example(), ["-s", "--abbrev=40", "--", "-s"]);
        Assert.Null(LsFiles.Parse(["-u", "--no-abbrev", "--abbrev=8"]));
    }

    [Fact]
    public void UnmergedImpliesStageAndDeduplicationRespectsTags()
    {
        string expected = $"M 100644 {Oid} 1\tz\nM 100644 {Oid} 2\tz\nM 100644 {Oid} 3\tz\n";
        var index = Example();
        Check(expected, index, ["--cached", "--unmerged", "--deduplicate", "-t"]);
        Check(expected, index, ["-uv", "--", "z"]);
        Check("z\n", index, ["--deduplicate", "z"]);
        Check("M z\n", index, ["--deduplicate", "-v", "z"]);
        Check("M z\nM z\nM z\n", index, ["--deduplicate", "-t", "z"]);
    }

    [Fact]
    public void MatchesLiteralFilesAndDirectoriesWithoutPrefixCollisions()
    {
        var index = Example();
        Check("Script/a file.as\0Script/中文.as\0", index,
            ["-z", "--error-unmatch", "--", "Script/中文.as", "./Script/", "Script", "Script/"]);
        Check("Script/a file.as\n", index, ["--", Path.Combine(".", "Script", "a file.as")]);
        Check("-s\nmod\n", index, ["--", "link/", "mod/", "-s"]);
        Check("", index, ["--", "Script/a file.as/", "missing", "script/"]);
        Check("z\nz\nz\n", index, ["--", "z", "z"]);
    }

    [Fact]
    public void MissingRequiredPathsDelegateToGitIncludingUnmergedFilter()
    {
        var index = Example();
        Assert.Null(LsFiles.Render(index, ["--error-unmatch", "--", "mod", "missing"]));
        Assert.Null(LsFiles.Render(index, ["-u", "--error-unmatch", "--", "Script/", "z"]));
        Check("mod\n", index, ["--error-unmatch", "--", "mod/"]);
    }

    [Theory]
    [InlineData(":(icase)*.as")]
    [InlineData("Script/*.as")]
    [InlineData(":(top,glob,icase)**/*.as")]
    [InlineData(":(literal)Script/[a].as")]
    [InlineData(":(exclude)Script/")]
    [InlineData(":!Script/")]
    [InlineData(":^Script/")]
    [InlineData(":/Script/")]
    public void ComplexIndexPathsUseGitWithoutPartialRendering(string path)
    {
        string[] args = ["-sz", "--", "mod", path];
        Assert.True(Assert.IsType<LsFiles.Options>(LsFiles.Parse(args)).UseGit);
        Assert.Null(LsFiles.Render(Example(), args));
    }

    [Fact]
    public void LiteralAndQuotePoliciesKeepTheOriginalArguments()
    {
        string[] args = ["-sz", "--", "Script/"];
        Assert.False(LsFiles.Parse(args, ["--no-replace-objects"])!.UseGit);
        Assert.True(LsFiles.Parse(args, ["--literal-pathspecs"])!.UseGit);
        Assert.True(LsFiles.Parse(args, ["-c", "core.quotePath=false"])!.UseGit);
        Assert.True(LsFiles.Parse(["--", ":(glob)*"], ["--literal-pathspecs"])!.UseGit);
    }

    [Fact]
    public void FormatAtomsMustOnlyReadTheIndex()
    {
        const string format = "%(objectmode) %(objectname) %(stage)%x09%(objecttype) %(path)%n%%";
        Assert.True(LsFiles.Parse(["-cz", "--format=" + format])!.UseGit);
        Assert.True(LsFiles.Parse(["--format", format, "--", "*.as"])!.UseGit);
        Assert.True(LsFiles.Parse(["-u", "--format=" + format])!.UseGit);
        Assert.True(LsFiles.Parse(["-v", "--format=" + format])!.UseGit);
        Assert.True(LsFiles.Parse(["--format=%%(objectsize)"])!.UseGit);
        Assert.False(LsFiles.Parse(["--", "--format=%(objectsize)"])!.UseGit);
        Assert.Null(LsFiles.Parse(["--format"]));
        Assert.Null(LsFiles.Parse(["--format=" + format, "--abbrev=8"]));
        foreach (var atom in new[] { "objectsize", "objectsize:padded", "eolinfo:index",
            "eolinfo:worktree", "eolattr", "unknown" })
            Assert.Null(LsFiles.Parse(["--format=%(path)%x00%%%(" + atom + ")"]));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(131072, true)]
    [InlineData(131073, false)]
    [InlineData(524288, false)]
    public async Task LargeRepliesAreDrainedEvenWhenTheyCannotBeReturned(int size, bool fits)
    {
        const int limit = 131072;
        using var source = new MemoryStream(new byte[size]);
        using var output = new MemoryStream();
        Assert.Equal(fits, await Git.Capture(source, output, limit));
        Assert.Equal(source.Length, source.Position);
        Assert.True(output.Length <= limit);
        if (fits) Assert.Equal(source.Length, output.Length);
    }

    [Theory]
    [InlineData("-m")]
    [InlineData("-d")]
    [InlineData("-f")]
    [InlineData("-of")]
    [InlineData("--eol")]
    [InlineData("--debug")]
    [InlineData("--recurse-submodules")]
    [InlineData("--others")]
    [InlineData("--abbrev=8")]
    [InlineData("--abbrev=")]
    [InlineData("--abbrev=0x40")]
    [InlineData("--format=%(path)")]
    [InlineData(":(top,attr:lang)*.as")]
    [InlineData(":(prefix:1)Script/")]
    [InlineData(":(literal,glob)Script/")]
    [InlineData(":(icase)../Script/")]
    [InlineData(":(icase)/Script/")]
    [InlineData(":(glob)C:/Script/")]
    [InlineData("../outside")]
    [InlineData("/Script")]
    [InlineData("C:\\Script\\file")]
    [InlineData("Script/../file")]
    [InlineData("")]
    public void UnsupportedCallsAreNeverPartiallyRendered(string arg)
    {
        string[] args = ["-s", arg];
        Assert.Null(LsFiles.Parse(args));
        Assert.Null(LsFiles.Render(Example(), args));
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
        Check("a/\U00010000\0", index, ["-z", "--", "a/\U00010000"]);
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
