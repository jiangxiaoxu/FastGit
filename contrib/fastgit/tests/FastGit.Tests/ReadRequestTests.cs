namespace FastGit;

public sealed class ReadRequestTests
{
    [Theory]
    [InlineData("--name-only")]
    [InlineData("--name-status")]
    [InlineData("--raw")]
    public void OneRevisionDisambiguatesTwoPaths(string format)
    {
        foreach (var revision in new[] { "HEAD", new string('a', 40), new string('B', 64) })
        {
            string[] args = [format, "-z", revision, "--no-renames", "--exit-code",
                "--", ":(top,glob)**/Sources/*.h", "--cached"];
            Assert.Equal(new DiffRequest(revision, false, true, true),
                DiffRequest.Parse("diff", args, false));
            Assert.Null(DiffRequest.Parse("diff", args, true));
        }
        Assert.Null(DiffRequest.Parse("diff", [format, "-z", "--", "a", "-"], false));
    }

    [Fact]
    public void ObjectIdsRequireAnExplicitWorkingTreeComparison()
    {
        string oid = new('a', 40);
        string[] flags = ["--name-only", "-z"];
        foreach (var args in new string[][] {
            [.. flags, oid], [.. flags, "HEAD", oid, "--"],
            [.. flags, oid[..12], "--"], [.. flags, oid + "b", "--"],
            [.. flags, "--cached", oid, "--"], [.. flags, "--staged", oid, "--"],
            [.. flags, oid, "--", ":(attr:lang)file"], [.. flags, oid, "--", "../outside"],
            ["--name-only", oid, "--"], ["--quiet", "-z", oid, "--"]
        })
            Assert.Null(DiffRequest.Parse("diff", args, false));
        Assert.Null(DiffRequest.Parse("diff-index", [.. flags, oid, "--"], false));
        Assert.Null(DiffRequest.Parse("diff-files", [.. flags, oid, "--"], false));
        Assert.Equal(new DiffRequest(null, true, false, false),
            DiffRequest.Parse("diff", ["--cached", "--name-only", "--", "--exit-code"], true));
    }

    [Theory]
    [InlineData("--ignore-submodules=none")]
    [InlineData("--ignore-submodules=untracked")]
    [InlineData("--ignore-submodules=all")]
    [InlineData("--ignore-submodules")]
    [InlineData("--ignored=no")]
    public void WholeTreePoliciesNeedGitFormatting(string policy)
    {
        string[] args = ["--porcelain=v2", "-z", "-uall", policy];
        Assert.Equal(new StatusRequest("all", null, true, true, true),
            StatusRequest.Parse(args, false, false, false));
        Assert.Null(StatusRequest.Parse(args, true, false, false));
        Assert.Null(StatusRequest.Parse([.. args, "--", "a"], false, false, false));
    }

    [Fact]
    public void LiteralWritersKeepTheirLockChecks()
    {
        var route = Route.Parse(["--literal-pathspecs", "add", "--", "[ab]"], false);
        Assert.Equal(Operation.Forward, route.Operation);
        Assert.True(IndexLock.MayWrite(route));
    }

    [Fact]
    public void OptionLikeFileNamesDoNotAffectTheRequest()
    {
        Assert.Equal(new StatusRequest("no", null, false, false, false),
            StatusRequest.Parse(["-uno", "--", "-z", "-uall", "--ignored=no"], false, false, false));
        Assert.Equal(OtherListings.Scope.Root, OtherListings.Parse(
            ["--others", "--exclude-standard", "--", "-z", "dir/file"]));
        Assert.Null(OtherListings.Parse(["--others", "--", "--exclude-standard"]));
    }
}
