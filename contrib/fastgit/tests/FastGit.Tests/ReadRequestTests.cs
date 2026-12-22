using System.Text;
using static FastGit.IndexFixture;

namespace FastGit;

public sealed class ReadRequestTests
{
    [Theory]
    [InlineData("--version")]
    [InlineData("--help")]
    [InlineData("help", "status")]
    [InlineData("-C", "dir", "-C", "", "status", "-szbuno", "--porcelain=2", "--")]
    [InlineData("-C", "self", "status", "--", "--help")]
    [InlineData("-c", "alias.test=status --short", "test")]
    [InlineData("--no-optional-locks", "status", "--ignored=matching", "--", "self", "--")]
    [InlineData("--literal-pathspecs", "add", "--", "[ab]")]
    [InlineData("--no-replace-objects", "ls-files", "--stage", "-z", "--", "self")]
    [InlineData("ls-files", "--others", "--exclude-standard", "--", "-oz", "dir/path")]
    [InlineData("diff", "--name-status", "-z", "HEAD", "--", ":(top,glob)**/*.h", "--cached")]
    [InlineData("diff-index", "--cached", "--diff-filter=ACMR", "-z", "HEAD")]
    [InlineData("diff-files", "--find-copies-harder", "--quiet")]
    [InlineData("check-attr", "--stdin", "-z", "--all")]
    [InlineData("check-ignore", "--stdin", "--verbose")]
    [InlineData("checkout-index", "-fquz", "--stdin")]
    [InlineData("update-index", "--refresh", "--", "--really-refresh")]
    [InlineData("rev-parse", "--sq-quote", "", "a \"b\"", "two words\\", "中文")]
    [InlineData("hash-object", "--stdin")]
    [InlineData("fastgit", "stats")]
    public void OrdinaryGitKeepsEveryArgumentAndStream(params string[] args)
    {
        Assert.Null(Route.Parse(args));
        var start = Git.ForwardInfo(@"C:\Tools\Git\cmd\git.exe", args);
        Assert.Equal(args, start.ArgumentList);
        Assert.Empty(start.WorkingDirectory);
        Assert.False(start.UseShellExecute);
        Assert.False(start.RedirectStandardInput);
        Assert.False(start.RedirectStandardOutput);
        Assert.False(start.RedirectStandardError);
    }

    [Fact]
    public void GitHandlesMissingArgumentsAndInvalidDirectories()
    {
        Assert.Null(Route.Parse([]));
        Assert.Null(Route.Parse(["-C"]));
        Assert.Null(Route.Parse(["-C", "bad\0path", "status"]));
        Assert.Null(Route.Parse(["-P", "--no-optional-locks"]));
    }

    [Fact]
    public void OnlyManagementResolvesChainedDirectories()
    {
        var root = Path.GetFullPath(Path.GetTempPath());
        var route = Assert.IsType<Route>(Route.Parse(["-C", root, "-P", "-C", "parent",
            "--no-optional-locks", "-C", "", "-C", "../work tree", "self", "check", "--", "-h"]));
        Assert.Equal(Path.Combine(root, "work tree"), route.Root);
        Assert.Equal(new[] { "check", "--", "-h" }, route.Args);
        Assert.False(route.Passive);
        Assert.Null(Help.Local(route));
    }

    [Theory]
    [InlineData("stats")]
    [InlineData("status")]
    [InlineData("stop")]
    [InlineData("stats", "--wait")]
    [InlineData("status", "--json", "--wait")]
    [InlineData("stats", "--wait", "--full")]
    [InlineData("status", "--wait", "--json", "--full")]
    [InlineData("stats", "--full", "--wait", "--json")]
    [InlineData("status", "--json", "--full", "--wait")]
    public void PassiveManagementWorksWithoutAnExistingRepository(params string[] args)
    {
        string missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var route = Assert.IsType<Route>(Route.Parse(["-C", missing, "self", .. args]));
        Assert.Equal(missing, route.Root);
        Assert.Equal(args, route.Args);
        Assert.True(route.Passive);
        Assert.Null(Help.Local(route));
    }

    [Theory]
    [InlineData("stats", "--wait", "--wait")]
    [InlineData("status", "--wait", "--full", "--wait")]
    [InlineData("stats", "--full", "--wait", "--full")]
    [InlineData("status", "--json", "--wait", "--json")]
    [InlineData("stats", "--wait", "10")]
    [InlineData("status", "--wait", "--short")]
    [InlineData("stop", "--wait")]
    public void InvalidWaitOptionsFailBeforeContactingTheDaemon(params string[] args)
    {
        var route = Assert.IsType<Route>(Route.Parse(["self", .. args]));
        Assert.Equal(2, Assert.IsType<Result>(Help.Local(route)).Code);
    }

    [Fact]
    public void LocalHelpAndExplainDoNotExecuteGit()
    {
        var help = Assert.IsType<Route>(Route.Parse(["help", "self"]));
        Assert.Contains("verify", Assert.IsType<Result>(Help.Local(help)).Utf8);
        var route = Assert.IsType<Route>(Route.Parse(["self", "explain", "--", "status", "--help"]));
        Assert.Contains("Native Git", Assert.IsType<Result>(Help.Local(route)).Utf8);
        var invalid = Assert.IsType<Route>(Route.Parse(["self", "unknown"]));
        Assert.Equal(2, Assert.IsType<Result>(Help.Local(invalid)).Code);
    }

    [Fact]
    public void BuiltinAliasesOnlyAcceptTheCurrentInstallationsExecPath()
    {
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
    public void ManagementNeedsTheMatchingInstallationLayout()
    {
        var dir = Directory.CreateTempSubdirectory("fastgit-cli-");
        try
        {
            string CreateFile(string relative)
            {
                string file = Path.Combine(dir.FullName, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                File.WriteAllBytes(file, Array.Empty<byte>());
                return file;
            }

            string launcher = CreateFile(@"cmd\git.exe");
            Assert.Null(Git.BundleRoot(launcher));
            CreateFile(@"ucrt64\bin\fastgit-client.dll");
            string service = CreateFile(@"ucrt64\libexec\fastgit\fastgit-daemon.exe");
            Assert.Null(Git.BundleRoot(launcher));
            CreateFile(@"ucrt64\libexec\fastgit\fastgit-daemon.build");
            Assert.Equal(dir.FullName, Git.BundleRoot(launcher));
            Assert.Equal(dir.FullName, Git.BundleRoot(service));
            foreach (string path in new[] { @"bin\git.exe", @"ucrt64\bin\git.exe",
                @"ucrt64\libexec\git-core\git.exe" })
                Assert.Equal(dir.FullName, Git.BundleRoot(CreateFile(path).Replace('\\', '/')));
            Assert.Null(Git.BundleRoot(CreateFile(@"third-party\bin\git.exe")));
        }
        finally { dir.Delete(true); }
    }

    [Theory]
    [InlineData("add")]
    [InlineData("stage")]
    [InlineData("rm")]
    [InlineData("mv")]
    [InlineData("checkout-index")]
    public void EarlyLockWritersLeaveOptionParsingToGit(string name) =>
        Assert.True(IndexLock.NativeIndex.EarlyLock(name));

    [Theory]
    [InlineData("reset", "--", "[ab]")]
    [InlineData("update-index", "--refresh")]
    [InlineData("update-index", "--really-refresh", "--", "file")]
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
    public void ExplicitNativeWritersKeepTheirLockChecks(params string[] args) =>
        Assert.True(IndexLock.MayWrite(args[0], args[1..]));

    [Theory]
    [InlineData("status")]
    [InlineData("pull", "--dry-run")]
    [InlineData("update-index", "--show-index-version")]
    [InlineData("update-index", "--show-index-v")]
    [InlineData("update-index", "--test-untracked-cache")]
    [InlineData("update-index", "--test-u")]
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
    public void ReadOnlyNativeCommandsDoNotQueue(params string[] args) =>
        Assert.False(IndexLock.MayWrite(args[0], args[1..]));

    [Theory]
    [InlineData("--fsmonitor")]
    [InlineData("--fsmonitor-v")]
    [InlineData("--no-fsmonitor")]
    [InlineData("--no-fsmonitor-valid")]
    public void MonitorFlagEditsLeaveUnrelatedEntriesAlone(string option)
    {
        Assert.True(IndexLock.EditsMonitorFlags(["-q", option, "file"]));
        Assert.False(IndexLock.EditsMonitorFlags(["--refresh", "--", option]));
        Assert.False(IndexLock.EditsMonitorFlags(["--force-write-index", "--no-ignore-missing"]));
    }

    [Theory]
    [InlineData(20)]
    [InlineData(32)]
    public void VerifyChecksEachGitIndexFieldAndTheCompleteListing(int size)
    {
        const string name = "dir/文件 [1]";
        var index = GitIndex.Parse(Create(2, [Entry(name, hashLength: size, stage: 1),
            Entry(name, hashLength: size, stage: 3, mode: 0x81ed)], size), size);
        string id = Convert.ToHexStringLower(Enumerable.Range(1, size).Select(i => (byte)i).ToArray());
        byte[] listing = Encoding.UTF8.GetBytes($"100644 {id} 1\t{name}\0" +
            $"100755 {id} 3\t{name}\0");
        Assert.True(Matches(index, listing));
        Assert.False(Matches(index, listing[..^1]));
        Assert.False(Matches(index, [.. listing, 0]));
        Assert.False(Matches(index, []));
        foreach (int pos in new[] { 0, 6, 7, 8, 7 + size * 2, 8 + size * 2, 9 + size * 2,
            10 + size * 2, listing.Length - 2 })
        {
            listing[pos] ^= 1;
            Assert.False(Matches(index, listing));
            listing[pos] ^= 1;
        }
    }

    [Fact]
    public void VerificationReadsLongUtf8PathsAcrossShortPipeReads()
    {
        string path = string.Concat(Enumerable.Repeat("dir/", 300)) + "末尾";
        var index = GitIndex.Parse(Create(4, [Entry(path, 4)], skipHash: true));
        const string id = "0102030405060708090a0b0c0d0e0f1011121314";
        byte[] listing = Encoding.UTF8.GetBytes($"100644 {id} 0\t{path}\0");
        using var stream = new ShortReads(listing);
        Assert.True(Inspection.MatchesIndex(index, stream));
    }

    private sealed class ShortReads(byte[] bytes) : MemoryStream(bytes)
    {
        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(7, buffer.Length)]);
    }

    [Fact]
    public void AVerifiedEmptyIndexCannotHideEntries()
    {
        Assert.True(Matches(null, []));
        Assert.False(Matches(null, "file\0"u8.ToArray()));
        var index = GitIndex.Parse(Create(2, []));
        Assert.True(Matches(index, []));
        Assert.False(Matches(index, "file\0"u8.ToArray()));
    }

    private static bool Matches(GitIndex? index, byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        return Inspection.MatchesIndex(index, stream);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(131072, true)]
    [InlineData(131073, false)]
    [InlineData(524288, false)]
    public async Task InspectionDrainsBothSmallAndOversizedReplies(int size, bool fits)
    {
        const int limit = 131072;
        using var source = new MemoryStream(new byte[size]);
        using var output = new MemoryStream();
        Assert.Equal(fits, await Git.Capture(source, output, limit));
        Assert.Equal(source.Length, source.Position);
        Assert.True(output.Length <= limit);
        if (fits) Assert.Equal(source.Length, output.Length);
    }
}
