using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using FastGit.Update;

namespace FastGit;

[Collection("Volume journal")]
public sealed class PreviousServiceTests
{
    [Fact]
    public void OldProtocolsKeepTheOriginalAccountAndWorktreeDigest()
    {
        if (!OperatingSystem.IsWindows()) return;
        var id = new FileIdentity(0xabcd, ((UInt128)1 << 112) | 0xffff);
        string text = $"{Environment.UserDomainName}\\{Environment.UserName}\0{Git.InstallRoot}\0" +
            "C:\\REPO\0" + "000000000000ABCD0001000000000000000000000000FFFF";
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))),
            Service.PreviousDigest(@"c:\repo\", id));
    }

    [Theory]
    [InlineData("fastgit-v3-")]
    [InlineData("fastgit-v2-")]
    public async Task OnlyTheCurrentBuildSignalsTheMatchingInstallerEventWithoutSendingBytes(string prefix)
    {
        if (!OperatingSystem.IsWindows()) return;
        string digest = Guid.NewGuid().ToString("N");
        string install = Path.Combine(Path.GetTempPath(), digest);
        using var stop = new EventWaitHandle(false, EventResetMode.ManualReset,
            DaemonRetirement.StopEventName(install, Environment.ProcessId));
        using var other = new EventWaitHandle(false, EventResetMode.ManualReset,
            DaemonRetirement.StopEventName(install + "-other", Environment.ProcessId));
        using var pipe = new NamedPipeServerStream(prefix + digest, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        foreach (bool current in new[] { false, true })
        {
            var listening = pipe.WaitForConnectionAsync(limit.Token);
            Service.RetirePrevious(install, digest, null, () => current);
            await listening;
            Assert.Equal(0, await pipe.ReadAsync(new byte[1], limit.Token));
            Assert.Equal(current, stop.WaitOne(0));
            Assert.False(other.WaitOne(0));
            pipe.Disconnect();
        }
    }

    [Fact]
    public async Task OnlyExplicitStopWaitsForBusyPipesAndNeverForMissingPipes()
    {
        if (!OperatingSystem.IsWindows()) return;
        string digest = Guid.NewGuid().ToString("N");
        string install = Path.Combine(Path.GetTempPath(), digest);
        string name = "fastgit-v3-" + digest;
        // An expired budget makes any attempt to wait observable without sleeping.
        Service.RetirePrevious(install, digest, 0, () => true);
        using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut,
            PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var listening = pipe.WaitForConnectionAsync(limit.Token);
        await client.ConnectAsync(limit.Token);
        await listening;
        Service.RetirePrevious(install, digest, null, () => true);
        Assert.Throws<TimeoutException>(() => Service.RetirePrevious(install, digest, 0, () => true));
    }
}
