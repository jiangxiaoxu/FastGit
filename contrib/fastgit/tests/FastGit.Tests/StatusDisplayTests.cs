using System.Diagnostics;

namespace FastGit;

public sealed class StatusDisplayTests
{
    [Fact]
    public void OnlyTheAbsentDirectLaunchPrefixIsInterchangeable()
    {
        if (!OperatingSystem.IsWindows()) return;
        var dir = Directory.CreateTempSubdirectory("fastgit-tools-");
        try
        {
            string home = dir.FullName;
            string root = @"D:\Program Files\Git";
            string prefix = Path.Combine(home, "bin");
            string tools = root + @"\ucrt64\bin;D:\IDE";
            string path = prefix + ";" + tools;
            Assert.Equal(prefix, Service.MissingHomeBin(home, path, root));
            Assert.Null(Service.MissingHomeBin(home, tools, root));
            Assert.Null(Service.MissingHomeBin(home, "x;" + path, root));
            Assert.Null(Service.MissingHomeBin(home,
                prefix + @";D:\other;" + tools, root));
            Assert.Null(Service.MissingHomeBin(home, path, root + "-alt"));
            Assert.Null(Service.MissingHomeBin(null, path, root));
            Assert.Null(Service.MissingHomeBin(home, null, root));
            Directory.CreateDirectory(prefix);
            Assert.Null(Service.MissingHomeBin(home, path, root));
        }
        finally { dir.Delete(true); }
    }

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
    public void IgnoresOnlyToolPathsFollowingTheBundledBinaries()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string root = @"D:\Program Files\Git";
        string bin = root + @"\ucrt64\bin";
        Assert.Equal(bin, Service.ToolSearchPath(
            "\"" + bin + "\";D:\\IDE", root));
        Assert.Equal(@"D:\other;" + bin, Service.ToolSearchPath(
            @"D:\other;" + bin + @";D:\IDE", root));
        string different = bin + @"-other;D:\IDE";
        Assert.Equal(different, Service.ToolSearchPath(different, root));
    }

    [Fact]
    public void OnlyLongStatusNeedsNativeTerminalColumns()
    {
        static bool Columns(params string[] args) =>
            StatusRequest.Parse(args, false, true, false)!.MayUseColumns;
        Assert.True(Columns());
        Assert.True(Columns("--long", "-uall"));
        Assert.True(Columns("--", "-z"));
        Assert.True(Columns("--short", "--long"));
        Assert.True(Columns("--porcelain", "--long"));
        Assert.True(Columns("-sz", "--no-short", "--no-null"));
        Assert.False(Columns("--no-column"));
        Assert.False(Columns("--long", "--short"));
        Assert.False(Columns("--short", "-b"));
        Assert.False(Columns("--porcelain=v2"));
        Assert.False(Columns("-z", "-uall"));
        Assert.False(Columns("-bzunormal"));
    }

    [Fact]
    public void RecreatesOnlyKnownPresentationSettings()
    {
        var env = new Dictionary<string, string?>(
            StringComparer.OrdinalIgnoreCase)
        {
            ["Lang"] = "C.UTF-8", ["LC_ALL"] = "POSIX",
            ["TERM"] = "dumb", ["NO_COLOR"] = "1",
            ["COLUMNS"] = "160", ["HOME"] = "unrelated"
        };
        var style = Assert.IsType<StatusDisplay>(StatusDisplay.Capture(env));
        Assert.Equal("30422160", style.Key);
        Assert.False(style.RequiresExtendedTable);
        var decoded = Assert.IsType<StatusDisplay>(
            StatusDisplay.Decode(style.Key));
        Assert.True(decoded.Dumb);
        var start = new ProcessStartInfo();
        start.Environment.Clear();
        start.Environment["LC_CTYPE"] = "C";
        start.Environment["LC_MESSAGES"] = "extra";
        start.Environment["LANGUAGE"] = "previous";
        start.Environment["HOME"] = "original";
        decoded.Apply(start);
        Assert.Equal("C.UTF-8", start.Environment["LANG"]);
        Assert.Equal("POSIX", start.Environment["LC_ALL"]);
        Assert.Equal("dumb", start.Environment["TERM"]);
        Assert.Equal("1", start.Environment["NO_COLOR"]);
        Assert.Equal("160", start.Environment["COLUMNS"]);
        Assert.Equal("original", start.Environment["HOME"]);
        Assert.False(start.Environment.ContainsKey("LC_CTYPE"));
        Assert.False(start.Environment.ContainsKey("LC_MESSAGES"));
        Assert.False(start.Environment.ContainsKey("LANGUAGE"));
    }

    [Fact]
    public void LegacyMaximumsAndWidthNeedNoNegotiation()
    {
        var style = Assert.IsType<StatusDisplay>(
            StatusDisplay.Decode("666539999"));
        Assert.False(style.RequiresExtendedTable);
    }

    [Theory]
    [InlineData("LC_ALL", "zh_CN.UTF-8", "70000")]
    [InlineData("LC_CTYPE", "zh_CN.utf8", "08000")]
    [InlineData("LANG", "zh_TW.UTF-8", "00900")]
    [InlineData("TERM", "screen-256color", "00060")]
    [InlineData("TERM", "tmux-256color", "00070")]
    public void PreservesDisplaySpelling(string name, string value, string key)
    {
        var env = new Dictionary<string, string?> { [name] = value };
        var style = Assert.IsType<StatusDisplay>(StatusDisplay.Capture(env));
        Assert.Equal(key, style.Key);
        Assert.True(style.RequiresExtendedTable);
        var decoded = Assert.IsType<StatusDisplay>(StatusDisplay.Decode(key));
        var start = new ProcessStartInfo();
        start.Environment.Clear();
        decoded.Apply(start);
        Assert.Single(start.Environment);
        Assert.Equal(value, start.Environment[name]);
    }

    [Theory]
    [InlineData("LC_ALL", "fr_FR.UTF-8")]
    [InlineData("LC_MESSAGES", "zh_CN.UTF-8")]
    [InlineData("LANGUAGE", "zh_CN")]
    [InlineData("LC_TIME", "C")]
    [InlineData("COLUMNS", "65536")]
    [InlineData("COLUMNS", "01")]
    [InlineData("TERM", "other")]
    [InlineData("LANGUAGE", "en:de")]
    public void UnknownSettingsRequireMatchingEnvironments(
        string name, string value)
    {
        var env = new Dictionary<string, string?> { [name] = value };
        Assert.Null(StatusDisplay.Capture(env));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("000000")]
    [InlineData("00009")]
    [InlineData("00000-1")]
    [InlineData("0000010000")]
    [InlineData("000/0")]
    [InlineData(":0000")]
    [InlineData("00080")]
    public void RejectsInvalidKeys(string key) =>
        Assert.Null(StatusDisplay.Decode(key));
}
