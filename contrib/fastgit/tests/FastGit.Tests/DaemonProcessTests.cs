using System.Diagnostics;

namespace FastGit;

public sealed class DaemonProcessTests
{
    [Fact]
    public void PrivateImagePathDoesNotDependOnTheCallersLongPathManifest()
    {
        var local = @"C:\" + new string('d', 257);
        var share = @"\\server\share\" + new string('d', 245);
        Assert.Equal(local[..259], DaemonProcess.ImagePath(local[..259]));
        Assert.Equal(@"\\?\" + local, DaemonProcess.ImagePath(local));
        Assert.Equal(@"\\?\" + local, DaemonProcess.ImagePath(local.Replace('\\', '/')));
        Assert.Equal(@"\\?\UNC\" + share[2..], DaemonProcess.ImagePath(share));
        Assert.Equal(@"\\?\" + local, DaemonProcess.ImagePath(@"\\?\" + local));
    }

    [Theory]
    [InlineData(null, 1800000, 7200000)]
    [InlineData("", 1800000, 7200000)]
    [InlineData("-1", 1800000, 7200000)]
    [InlineData("2147483648", 1800000, 7200000)]
    [InlineData("0", 0, 0)]
    [InlineData("12000", 12000, 12000)]
    [InlineData("1800000", 1800000, 1800000)]
    [InlineData("2147483647", int.MaxValue, int.MaxValue)]
    public void IdleTimeoutUsesNonNegativeMilliseconds(string? value,
        int small, int large)
    {
        Assert.Equal(small, DaemonProcess.IdleTimeout(value, 4096));
        Assert.Equal(large, DaemonProcess.IdleTimeout(value, 4097));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("unknown")]
    [InlineData("high ")]
    public void NoOverrideLeavesProcessCreationToWindows(string? value) =>
        Assert.Null(DaemonProcess.Priority(value));

    [Theory]
    [InlineData("normal", ProcessPriorityClass.Normal)]
    [InlineData("Above-Normal", ProcessPriorityClass.AboveNormal)]
    [InlineData("HIGH", ProcessPriorityClass.High)]
    public void OnlyExplicitPriorityRequestsAddAClassFlag(string value,
        ProcessPriorityClass expected) =>
        Assert.Equal(expected, DaemonProcess.Priority(value));
}
