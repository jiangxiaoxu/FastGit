using System.Diagnostics;

namespace FastGit;

public sealed class DaemonProcessTests
{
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
