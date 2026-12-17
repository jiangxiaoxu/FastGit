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
    public void ObjectIdsRequireAnUnambiguousComparison()
    {
        string oid = new('a', 40);
        string[] flags = ["--name-only", "-z"];
        foreach (var args in new string[][] {
            [.. flags, oid], [.. flags, "HEAD", oid, "--"],
            [.. flags, oid[..12], "--"], [.. flags, oid + "b", "--"],
            [.. flags, "--cached", oid], [.. flags, "--staged", oid, "file"],
            [.. flags, oid, "--", ":(attr:lang)file"], [.. flags, oid, "--", "../outside"],
            ["--name-only", oid, "--"], ["--quiet", "-z", oid, "--"]
        })
            Assert.Null(DiffRequest.Parse("diff", args, false));
        Assert.Null(DiffRequest.Parse("diff-index", [.. flags, oid, "--"], false));
        Assert.Null(DiffRequest.Parse("diff-files", [.. flags, oid, "--"], false));
        Assert.Equal(new DiffRequest(oid, true, true, false),
            DiffRequest.Parse("diff-index", ["--cached", "-z", oid, "--"], true));
        Assert.Equal(new DiffRequest(oid, true, false, false),
            DiffRequest.Parse("diff", ["--staged", "--name-status", oid, "--"], true));
        Assert.Equal(new DiffRequest(null, true, false, false),
            DiffRequest.Parse("diff", ["--cached", "--name-only", "--", "--exit-code"], true));
    }

    [Fact]
    public void RawPlumbingAndFilterSetsKeepGitInChargeOfDiffcore()
    {
        Assert.Equal(new DiffRequest(null, false, false, false),
            DiffRequest.Parse("diff-files", [], true));
        Assert.Equal(new DiffRequest("HEAD", false, true, false),
            DiffRequest.Parse("diff-index", ["--diff-filter=ACMR", "-z", "HEAD"], true));
        Assert.Equal(new DiffRequest(null, false, false, true),
            DiffRequest.Parse("diff", ["-M75%", "--diff-filter", "dR*", "--quiet"], false));
        Assert.Null(DiffRequest.Parse("diff", ["-M", "--diff-filter=AM"], false));
        Assert.Null(DiffRequest.Parse("diff-index", ["-z"], true));
        Assert.Null(DiffRequest.Parse("diff-files", ["--cached"], true));
        Assert.Null(DiffRequest.Parse("diff-files", ["--diff-filter=Q"], true));
        Assert.Null(DiffRequest.Parse("diff-files", ["--find-copies-harder"], true));
    }

    [Theory]
    [InlineData("--ignore-submodules=none")]
    [InlineData("--ignore-submodules=untracked")]
    [InlineData("--ignore-submodules=all")]
    [InlineData("--ignore-submodules")]
    public void WholeTreePoliciesNeedGitFormatting(string policy)
    {
        string[] args = ["--porcelain=v2", "-z", "-uall", policy];
        var request = Assert.IsType<StatusRequest>(StatusRequest.Parse(args, false, false, false));
        Assert.Equal(("all", StatusFormat.V2, true, StatusOutput.Exact),
            (request.Mode, request.Format, request.Nul, request.Output));
        Assert.True(request.Ordinary && request.ExplicitPolicy);
        Assert.Null(StatusRequest.Parse(args, true, false, false));
        Assert.Null(StatusRequest.Parse([.. args, "--", "a"], false, false, false));
    }

    [Fact]
    public void ExplicitNoIgnoredKeepsTheFilterGuardButUsesOrdinaryRecords()
    {
        string[] args = ["--porcelain=2", "-z", "--ignored=traditional", "--ignored=no"];
        foreach (bool optional in new[] { false, true })
        {
            var request = Assert.IsType<StatusRequest>(StatusRequest.Parse(args, optional, false, false));
            Assert.Equal(StatusOutput.Records, request.Output);
            Assert.True(request.ExplicitPolicy && request.Ordinary);
            Assert.Equal(StatusOutput.Exact,
                StatusRequest.Parse([.. args, "--", "one"], optional, false, false)!.Output);
        }
    }

    [Fact]
    public void FinalStatusFormatControlsDisplayAndWorkingTreeScope()
    {
        static StatusRequest? Parse(params string[] args) =>
            StatusRequest.Parse(args, false, false, false, "all");

        var mixed = Parse("-szbuno", "--porcelain=2", "--no-untracked-files")!;
        Assert.Equal(StatusFormat.V2, mixed.Format);
        Assert.Equal("all", mixed.Mode);
        Assert.True(mixed.Nul && mixed.MachineReadable && mixed.Ordinary);
        Assert.Equal(StatusOutput.WithHeaders, mixed.Output);
        var shortForm = Parse("--porcelain=2", "-vsz", "--no-null")!;
        Assert.False(shortForm.Nul || shortForm.MachineReadable);
        Assert.Equal(StatusFormat.Short, shortForm.Format);
        Assert.Equal(StatusOutput.Records, shortForm.Output);
        var scoped = Parse("src", "-zuall", "--", "-uno")!;
        Assert.True(scoped.HasPaths && scoped.Nul);
        Assert.False(scoped.Ordinary);
        Assert.Equal("all", scoped.Mode);
        Assert.Equal(StatusOutput.Exact, scoped.Output);
        Assert.Null(Parse("-usb"));
        Assert.Null(Parse("-vv", "--long"));
        Assert.Null(Parse("--long", "--null"));
        Assert.Null(Parse("--ignore-submodules=invalid"));
        Assert.Null(Parse("--unknown"));
        Assert.Null(StatusRequest.Parse(["--column"], false, true, false));
    }

    [Fact]
    public void LiteralWritersKeepTheirLockChecks()
    {
        var route = Route.Parse(["--literal-pathspecs", "add", "--", "[ab]"], false);
        Assert.Equal(Operation.Forward, route.Operation);
        Assert.True(IndexLock.MayWrite(route));
    }

    [Theory]
    [InlineData("checkout-index", "-u")]
    [InlineData("checkout-index", "--index")]
    [InlineData("checkout-index", "-fquz", "--stdin")]
    [InlineData("checkout-index", "--ind", "--", "--no-index")]
    [InlineData("checkout-index", "--no-index", "-u", "--prefix=")]
    [InlineData("checkout-index", "--temp", "--no-temp", "-u")]
    [InlineData("checkout-index", "-u", "--stage", "2")]
    [InlineData("sparse-checkout", "init")]
    [InlineData("sparse-checkout", "set")]
    [InlineData("sparse-checkout", "add")]
    [InlineData("sparse-checkout", "reapply")]
    [InlineData("sparse-checkout", "disable")]
    [InlineData("write-tree")]
    [InlineData("stash", "create")]
    [InlineData("merge-recursive", "--ours", "base", "--", "HEAD", "topic")]
    [InlineData("merge-recursive-ours", "--", "HEAD", "topic")]
    [InlineData("merge-recursive-theirs", "--", "HEAD", "topic")]
    [InlineData("merge-subtree", "base", "--", "HEAD", "topic")]
    public void IndexWritersKeepTheirLockChecks(params string[] args)
    {
        var route = Route.Parse(args, false);
        Assert.Equal(Operation.Forward, route.Operation);
        Assert.True(IndexLock.MayWrite(route));
    }

    [Theory]
    [InlineData("checkout-index")]
    [InlineData("checkout-index", "--", "-u", "--index")]
    [InlineData("checkout-index", "-uf", "--no-index")]
    [InlineData("checkout-index", "-u", "--no-ind")]
    [InlineData("checkout-index", "-u", "--temp")]
    [InlineData("checkout-index", "-u", "--prefix=dest/")]
    [InlineData("checkout-index", "-u", "--prefix", "--no-prefix")]
    [InlineData("checkout-index", "--prefix", "-u")]
    [InlineData("checkout-index", "--stage=all", "-u")]
    [InlineData("checkout-index", "-u", "--stage", "all")]
    [InlineData("checkout-index", "-u", "--te")]
    [InlineData("checkout-index", "-u", "--unknown")]
    [InlineData("sparse-checkout", "list")]
    [InlineData("sparse-checkout", "check-rules")]
    [InlineData("sparse-checkout", "clean", "--dry-run")]
    [InlineData("stash", "show")]
    [InlineData("stash", "list")]
    [InlineData("merge-ours", "--", "HEAD", "topic")]
    [InlineData("merge-recursive", "HEAD", "topic")]
    [InlineData("merge-recursive", "--", "HEAD")]
    [InlineData("merge-recursive", "--", "HEAD", "topic", "extra")]
    [InlineData("merge-recursive", "--unknown", "--", "HEAD", "topic")]
    [InlineData("merge-subtree", "--", "--", "HEAD", "topic")]
    public void ReadOnlyIndexCommandsDoNotQueue(params string[] args)
    {
        var route = Route.Parse(args, false);
        Assert.Equal(Operation.Forward, route.Operation);
        Assert.False(IndexLock.MayWrite(route));
    }

    [Fact]
    public void OptionLikeFileNamesDoNotAffectTheRequest()
    {
        var request = Assert.IsType<StatusRequest>(StatusRequest.Parse(
            ["-uno", "--", "-z", "-uall", "--ignored=no"], false, false, false));
        Assert.Equal("no", request.Mode);
        Assert.True(request.HasPaths);
        Assert.False(request.Nul || request.Ordinary || request.ExplicitPolicy);
        Assert.Equal(new WorktreeListing(null, false, false, true, false, false), WorktreeListing.Parse(
            ["--others", "--exclude-standard", "--", "-z", "dir/file"]));
        Assert.Equal(new WorktreeListing(null, false, false, true, false, false), WorktreeListing.Parse(
            ["--others", "--", "--exclude-standard", "-oz"]));
        Assert.Null(WorktreeListing.Parse(["--exclude-standard", "--", "-oz"]));
    }

    [Theory]
    [InlineData("-oz")]
    [InlineData("-zo")]
    public void OnlyMatchingWholeTreeListingsCanShareStatus(string flags)
    {
        var exact = new WorktreeListing(null, true, false, true, false, false);
        Assert.Equal(exact, WorktreeListing.Parse([flags]));
        Assert.Equal(exact, WorktreeListing.Parse([flags, "--exclude-standard", "--directory"]));
        Assert.Equal(exact, WorktreeListing.Parse([flags, "--exclude-standard", "--", "dir"]));
        Assert.Equal(new WorktreeListing("all", true, false, true, false, false), WorktreeListing.Parse(
            [flags, "--exclude-standard", "--full-name"]));
        Assert.Equal(new WorktreeListing("normal", true, false, true, false, false), WorktreeListing.Parse(
            ["--directory", flags, "--no-empty-directory", "--exclude-standard"]));
        Assert.Equal(new WorktreeListing(null, true, true, true, false, false), WorktreeListing.Parse(
            [flags, "--", "dir/file", ":(top,glob)src/**"]));
    }

    [Theory]
    [InlineData("-coz")]
    [InlineData("-ioz")]
    [InlineData("-otz")]
    [InlineData("-ovz")]
    public void MixedListingsKeepNativeOutput(string flags)
    {
        Assert.Equal(new WorktreeListing(null, true, false, true, false, false),
            WorktreeListing.Parse([flags, "--exclude-standard"]));
    }

    [Theory]
    [InlineData("-d", false, false, true)]
    [InlineData("--deleted", false, false, true)]
    [InlineData("-mdz", false, true, true)]
    [InlineData("--modified", false, true, false)]
    [InlineData("-k", true, false, false)]
    [InlineData("--killed", true, false, false)]
    [InlineData("-comz", true, true, false)]
    [InlineData("-otdk", true, false, true)]
    public void WorktreeListingsKeepTheirChecks(string flags, bool enumerate,
        bool modified, bool deleted)
    {
        var request = Assert.IsType<WorktreeListing>(
            WorktreeListing.Parse([flags, "--exclude-standard", "--", "-m"]));
        Assert.Null(request.Mode);
        Assert.Equal((enumerate, modified, deleted),
            (request.Enumerate, request.Modified, request.Deleted));
    }

    [Fact]
    public void UnsupportedListingInputsStayWithGit()
    {
        foreach (var args in new string[][] {
            ["-io"], ["-cio", "--exclude-standard"], ["-of"], ["-oz", "-"],
            ["-iom", "--exclude-standard"], ["-dci", "--exclude-standard"], ["-m", "--eol"],
            ["-oz", "--exclude-from=file"], ["-o", "--exclude-per-directory=.rules"],
            ["-o", "--exclude-standard", "--exclude-standard"], ["-oz", "--", "../file"],
            ["-oz", "--", ":(attr:lang)file"], ["-oz", "--", ".git/config"]
        })
            Assert.Null(WorktreeListing.Parse(args));
    }
}
