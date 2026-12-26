using System.Security.AccessControl;
using FastGit.Update;
using MachineImage = FastGit.Update.UsnImage;

namespace FastGit;

public sealed class UsnProvisionTests
{
    [Fact]
    public void OnlyCanonicalPackageHashesSelectAnImage()
    {
        string digest = new('A', 64);
        Assert.True(UsnImage.IsDigest(digest));
        Assert.True(MachineImage.IsDigest(digest));
        foreach (string invalid in new[] { "", digest[1..], digest + "0", digest.ToLowerInvariant(),
            digest[1..] + "G", @"..\" + digest[3..] })
        {
            Assert.False(UsnImage.IsDigest(invalid));
            Assert.Throws<InvalidDataException>(() => MachineImage.PathFor(invalid));
        }
        if (!OperatingSystem.IsWindows()) return;
        string path = UsnImage.PathFor(digest);
        Assert.Equal(path, MachineImage.PathFor(digest));
        Assert.EndsWith($@"\FastGit\USN\{digest}\fastgit-usn.exe", path);
    }

    [Fact]
    public void ProtectedRootsCanDelegateRightsOnlyOnTheirChildren()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string installer = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";
        var root = new RawSecurityDescriptor($"O:{installer}D:(A;;FA;;;{installer})" +
            "(A;OICIIO;GA;;;CO)(A;;FRFX;;;BU)");
        Assert.True(UsnImage.IsProtected(root));
        var child = new RawSecurityDescriptor(
            "O:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;FRFX;;;BU)");
        Assert.True(UsnImage.IsProtected(child));
        Assert.False(UsnImage.IsProtected(new RawSecurityDescriptor("O:BUD:(A;;FRFX;;;BU)")));
        Assert.False(UsnImage.IsProtected(new RawSecurityDescriptor("O:BA")));
    }

    [Theory]
    [InlineData("GW")]
    [InlineData("GA")]
    [InlineData("FW")]
    [InlineData("0x40")]   // FILE_DELETE_CHILD
    [InlineData("0x100")]  // FILE_WRITE_ATTRIBUTES
    [InlineData("SD")]
    [InlineData("WD")]
    [InlineData("WO")]
    public void AnyUntrustedModificationRightRejectsTheImage(string rights)
    {
        if (!OperatingSystem.IsWindows()) return;
        var descriptor = new RawSecurityDescriptor($"O:BAD:(A;;FA;;;BA)(A;ID;{rights};;;AU)");
        Assert.False(UsnImage.IsProtected(descriptor));
    }

    [Fact]
    public void UserUpdatesNeverAttemptProvisioning()
    {
        var git = new UpdateResult(true, 0);
        Assert.Same(git, UsnProvision.AfterCommit(git, false, false,
            () => throw new InvalidOperationException("Machine storage must not be opened.")));
        Assert.Same(git, UsnProvision.AfterCommit(git, true, false, () => null));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ComponentFailurePreservesTheGitCommitAndSameVersionCanRetry(bool requested)
    {
        var git = new UpdateResult(true, 2, "Old daemon still running.");
        var failed = UsnProvision.AfterCommit(git, true, requested,
            () => throw new UnauthorizedAccessException("Image is unprotected."));
        Assert.True(failed.Changed);
        Assert.Equal(git.PendingCleanup, failed.PendingCleanup);
        Assert.Equal(git.DaemonWarning, failed.DaemonWarning);
        Assert.Equal(requested, failed.UsnRequiredFailed);
        Assert.Contains("FastGit USN helper unavailable.", failed.UsnMessage);
        Assert.Contains("/HOTUPDATE /FASTGITUSN", failed.UsnMessage);

        const string ready = "FastGit USN helper ready.";
        var retry = UsnProvision.AfterCommit(new UpdateResult(false, 0), true, true, () => ready);
        Assert.False(retry.Changed);
        Assert.False(retry.UsnRequiredFailed);
        Assert.Equal(ready, retry.UsnMessage);
    }
}
