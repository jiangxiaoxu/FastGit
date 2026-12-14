using Updater = FastGit.Update.Program;

namespace FastGit;

public sealed class UpdateOptionsTests
{
    [Fact]
    public void SetupMarkerMatchesInnoUppercaseAndUnicodeHash()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.Equal(@"Global\FastGit.full-setup." +
            "7B42DE4A60E8C6F717A0FFEE850BB45D4BC6CF81586434F6C78C5D44D9BDFC9C",
            Updater.SetupMarker(@"C:\Program Files\Git\"));
        Assert.NotEqual(Updater.SetupMarker(@"C:\é\Git"), Updater.SetupMarker(@"C:\É\Git"));
    }

    [Theory]
    [InlineData("--check")]
    [InlineData("--apply")]
    [InlineData("--cleanup")]
    [InlineData("--recover")]
    public void AutomaticSelectionAndExplicitScopeAreDistinct(string action)
    {
        const string root = @"D:\Programs\Git Install";
        Assert.Equal(new Updater.Options(action, null, null), Updater.Parse([action]));
        Assert.Equal(new Updater.Options(action, root, null),
            Updater.Parse([action, "--dir", root]));
        Assert.Equal(new Updater.Options(action, root, true),
            Updater.Parse([action, "--dir", root, "--machine"]));
        Assert.Equal(new Updater.Options(action, root, false),
            Updater.Parse([action, "--dir", root, "--user"]));
    }

    [Fact]
    public void RejectsConflictingAndIncompleteArguments()
    {
        string[][] invalid =
        [
            [], ["--force"], ["--apply", "--cleanup"], ["--apply", "--dir"],
            ["--apply", "--dir", ""], ["--check", "--machine"],
            ["--apply", "--dir", "root", "--portable"],
            ["--apply", "--dir", "root", "--machine", "--user"]
        ];
        foreach (var args in invalid)
            Assert.Throws<ArgumentException>(() => Updater.Parse(args));
    }
}
