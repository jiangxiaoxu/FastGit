using System.Diagnostics;

namespace FastGit;

public sealed class DaemonProcessTests
{
    [Theory]
    [InlineData(null, 1800000)]
    [InlineData("", 1800000)]
    [InlineData("-1", 1800000)]
    [InlineData("2147483648", 1800000)]
    [InlineData("0", 0)]
    [InlineData("12000", 12000)]
    [InlineData("2147483647", int.MaxValue)]
    public void IdleTimeoutUsesNonNegativeMilliseconds(string? value, int ms) =>
        Assert.Equal(ms, DaemonProcess.IdleTimeout(value));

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
