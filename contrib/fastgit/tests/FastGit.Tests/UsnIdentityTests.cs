using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using static FastGit.UsnIdentity;

namespace FastGit;

public sealed partial class UsnIdentityTests
{
    private const string Sid = "S-1-5-21-1-2-3-1001";
    private static Token Daemon => new(new SecurityIdentifier(Sid), 2, Elevation.Limited, 0x100000007);

    [Fact]
    public void CallerNeedsTheSameLimitedInteractiveLogon()
    {
        var daemon = Daemon;
        Assert.True(daemon.Caller(Daemon)); // Equal SIDs, distinct objects.
        Assert.False(daemon.Caller(daemon with { User = new SecurityIdentifier("S-1-5-21-1-2-3-1002") }));
        Assert.False(daemon.Caller(daemon with { Session = 3 }));
        Assert.False(daemon.Caller(daemon with { Logon = 7 }));
        Assert.False(daemon.Caller(daemon with { Level = Elevation.Full }));
        Token[] invalid =
        [
            default, daemon with { User = null }, daemon with { Session = 0 }, daemon with { Logon = 0 },
            daemon with { Level = Elevation.Full }, daemon with { Level = Elevation.Default }
        ];
        foreach (var token in invalid) Assert.False(token.Caller(token));
    }

    [Fact]
    public void ALinkedLogonMustMatchBothTheAccountAndTheOppositeElevation()
    {
        var daemon = Daemon;
        var helper = Daemon with { Level = Elevation.Full, Logon = 0x200000007 };
        Assert.True(helper.Partner(daemon, daemon.Logon));
        Assert.True(daemon.Partner(helper, helper.Logon));
        Assert.False(helper.Partner(daemon, helper.Logon));
        Assert.False(daemon.Partner(helper, 0));
        Assert.False(helper.Partner(daemon with { Logon = helper.Logon }, daemon.Logon));
        Assert.False(helper.Partner(daemon with { Session = 3 }, daemon.Logon));
        Assert.False(helper.Partner(daemon with { User = new SecurityIdentifier("S-1-5-18") }, daemon.Logon));
        Assert.False(daemon.Partner(helper with { Level = Elevation.Default }, helper.Logon));
        Assert.False(daemon.Partner(daemon, daemon.Logon));
        Assert.False(helper.Partner(helper, helper.Logon));
        Assert.False((helper with { Session = 0 }).Partner(daemon with { Session = 0 }, daemon.Logon));
    }

    [Fact]
    public void OnlyAnActiveUnlockedWtsSessionIsEligible()
    {
        Assert.True(Unlocked(2, [1, -1, 2, 0, 1, 0]));
        Assert.False(Unlocked(2, [1, 0, 2, 0]));
        Assert.False(Unlocked(2, [2, 0, 2, 0, 1]));
        Assert.False(Unlocked(0, [1, 0, 0, 0, 1]));
        Assert.False(Unlocked(2, [1, 0, 3, 0, 1]));
        Assert.False(Unlocked(2, [1, 0, 2, 4, 1])); // WTSDisconnected
        Assert.False(Unlocked(2, [1, 0, 2, 0, 0])); // Locked
        Assert.False(Unlocked(2, [1, 0, 2, 0, -1]));
    }

    [Fact]
    public void CurrentProcessCanOnlyQualifyAsAnOrdinaryCaller()
    {
        using var process = Process.GetCurrentProcess();
        using var identity = WindowsIdentity.GetCurrent();
        const int elevationType = 18;
        Assert.NotEqual(0, GetTokenInformation(identity.AccessToken, elevationType,
            out int elevation, sizeof(int), out _));
        Assert.Equal(process.SessionId > 0 && elevation == 3, IsCaller(process.Id));
        Assert.False(IsCaller(0));
        Assert.False(IsCaller(-1));

        var handle = process.SafeHandle;
        long created = process.StartTime.ToFileTimeUtc();
        Assert.True(Alive(handle));
        Assert.False(ExitedNormally(handle));
        Assert.Equal(created, Created(handle));
        Assert.False(IsHelper(handle, process.Id + 1, Environment.ProcessPath!));
        Assert.False(IsHelper(handle, process.Id, Environment.ProcessPath!));
        using var wrongStart = OpenParent(process.Id, created + 1, new string('A', 64));
        Assert.Null(wrongStart);
        handle.Dispose();
        Assert.False(Alive(handle));
        Assert.False(ExitedNormally(handle));
        Assert.Equal(0, Created(handle));
    }

    [LibraryImport("advapi32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int GetTokenInformation(SafeAccessTokenHandle token, int kind,
        out int value, int size, out int length);
}
