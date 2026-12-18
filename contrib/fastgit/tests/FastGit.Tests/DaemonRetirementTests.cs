using FastGit.Update;

namespace FastGit;

public sealed class DaemonRetirementTests
{
    private static readonly string Current = new('A', 64);
    private static readonly string Old = new('B', 64);

    [Fact]
    public void StopEventUsesTheUnicodeInstallationHashAndPid()
    {
        if (!OperatingSystem.IsWindows()) return;
        // Service.StopEventName uppercases the whole path, unlike Inno's setup marker.
        string name = DaemonRetirement.StopEventName(@"C:\é\Git\", 42);
        Assert.Equal(@"Global\FastGit.stop." +
            "4CCA2A1D9034AEACD933A003E0C088B770D22758A9727889517E40C103A4CA35.42", name);
        Assert.Equal(name, DaemonRetirement.StopEventName(@"c:\É\git", 42));
        Assert.NotEqual(name, DaemonRetirement.StopEventName(@"D:\é\Git", 42));
        Assert.NotEqual(name, DaemonRetirement.StopEventName(@"C:\é\Git", 43));
    }

    [Fact]
    public void OnlyADifferentValidRuntimeHashIdentifiesAnOldBuild()
    {
        static string Image(string hash) =>
            $@"C:\Users\Other\AppData\Local\FastGit\runtime\{hash}\fastgit-daemon.exe";

        Assert.True(DaemonRetirement.IsOldImage(Image(Old).ToLowerInvariant(), Current));
        Assert.False(DaemonRetirement.IsOldImage(Image(Current), Current.ToLowerInvariant()));
        Assert.False(DaemonRetirement.IsOldImage(Image(Old[1..]), Current));
        Assert.False(DaemonRetirement.IsOldImage(Image(Old + "1"), Current));
        Assert.False(DaemonRetirement.IsOldImage(Image(Old[1..] + "X"), Current));
    }

    [Fact]
    public void OtherExecutablesAndLookalikeRuntimePathsAreExcluded()
    {
        Assert.False(DaemonRetirement.IsOldImage($@"C:\FastGit\runtime\{Old}\git.exe", Current));
        Assert.False(DaemonRetirement.IsOldImage($@"C:\OtherFastGit\runtime\{Old}\fastgit-daemon.exe", Current));
        Assert.False(DaemonRetirement.IsOldImage($@"C:\FastGit\other\{Old}\fastgit-daemon.exe", Current));
        Assert.False(DaemonRetirement.IsOldImage(
            @"C:\Git\ucrt64\libexec\fastgit\fastgit-daemon.exe", Current));
    }
}
