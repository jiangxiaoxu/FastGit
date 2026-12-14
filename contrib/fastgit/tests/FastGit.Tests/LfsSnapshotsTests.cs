using static FastGit.ChangeKind;

namespace FastGit;

public sealed class LfsSnapshotsTests : IDisposable
{
    private static readonly uint[] Ntfs = [0x100, 0x102, 0x80000102, 0x80000200];
    private static readonly uint[] ReFS = [0x100, 0x102, 0x103, 0x80000103, 0x80000200];
    private static readonly UInt128 Other = ((UInt128)1 << 96) | 1;
    private const FileAttributes Archive = FileAttributes.Archive;
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("fastgit-lfs-");
    private readonly string directory;
    private readonly FileIdentity identity;

    public LfsSnapshotsTests()
    {
        directory = root.CreateSubdirectory("tmp").FullName;
        if (OperatingSystem.IsWindows()) identity = FileIdentity.At(directory)!.Value;
    }

    public void Dispose() => root.Delete(recursive: true);

    private static string Complete(LfsSnapshots snapshots)
    {
        string token = snapshots.NextToken()!;
        Assert.Matches("^[0-9a-f]{32}$", token);
        snapshots.Completed(token);
        return $"lfs/tmp/fastgit-{token}-1234567890";
    }

    private static void Notifications(LfsSnapshots snapshots, string path,
        bool reFS = false, bool parent = false)
    {
        Assert.True(snapshots.Accept(path, Added));
        Assert.True(snapshots.Accept(path, Modified));
        if (reFS) Assert.True(snapshots.Accept(path, Modified));
        Assert.True(snapshots.Accept(path, Removed));
        if (parent) Assert.True(snapshots.Accept("lfs/tmp", Modified));
    }

    private LfsSnapshots Start(out string path)
    {
        var snapshots = new LfsSnapshots(directory, identity);
        path = Complete(snapshots);
        return snapshots;
    }

    private LfsSnapshots Watched()
    {
        var snapshots = Start(out var path);
        Notifications(snapshots, path);
        return snapshots;
    }

    private void Journal(LfsSnapshots snapshots, UInt128 file, uint[] reasons)
    {
        foreach (uint reason in reasons)
            snapshots.Observe(identity.Id, file, reason, Archive);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void MatchesEveryCompletedCheckInOrder(bool reFS, bool parent)
    {
        if (!OperatingSystem.IsWindows()) return;
        var snapshots = Start(out var first);
        string second = Complete(snapshots);
        Assert.NotEqual(first, second);
        Notifications(snapshots, first, reFS, parent);
        Notifications(snapshots, second, reFS, parent);
        Journal(snapshots, 1, reFS ? ReFS : Ntfs);
        Assert.False(snapshots.Confirmed());
        Journal(snapshots, Other, reFS ? ReFS : Ntfs);
        Assert.True(snapshots.Confirmed());
    }

    [Theory]
    [InlineData("lfs/tmp/123")]
    [InlineData("lfs/TMP/fastgit-TOKEN-1")]
    [InlineData("lfs/objects/fastgit-TOKEN-1")]
    [InlineData("lfs/tmp/fastgit-TOKEN-")]
    [InlineData("lfs/tmp/fastgit-TOKEN-00")]
    [InlineData("lfs/tmp/fastgit-TOKEN-4294967296")]
    [InlineData("lfs/tmp/fastgit-TOKEN-12345678901")]
    [InlineData("lfs/tmp/fastgit-TOKEN-1a")]
    [InlineData("lfs/tmp/fastgit-TOKEN-1/2")]
    public void RequiresAnExactTemporaryName(string path)
    {
        var snapshots = new LfsSnapshots(directory, identity);
        string token = snapshots.NextToken()!;
        snapshots.Completed(token);
        Assert.False(snapshots.Accept(path.Replace("TOKEN", token), Added));
    }

    [Fact]
    public void UnfinishedReplayedAndOutOfOrderTokensAreRejected()
    {
        var snapshots = new LfsSnapshots(directory, identity);
        string unfinished = $"lfs/tmp/fastgit-{snapshots.NextToken()}-7";
        Assert.False(snapshots.Accept(unfinished, Added));
        snapshots = Start(out var path);
        Notifications(snapshots, path);
        Assert.False(snapshots.Accept(path, Added));
        Assert.False(Start(out _).Accept(path, Added));
        snapshots = Start(out _);
        string second = Complete(snapshots);
        Assert.False(snapshots.Accept(second, Added));
        Assert.False(Start(out _).Accept("lfs/tmp", Modified));
    }

    [Fact]
    public void NotificationsRequireOneOrTwoWritesAndRemovalOfTheSameName()
    {
        if (!OperatingSystem.IsWindows()) return;
        var snapshots = Start(out var path);
        Journal(snapshots, 1, Ntfs);
        Assert.False(snapshots.Confirmed());
        Assert.True(snapshots.Accept(path, Added));
        Assert.True(snapshots.Accept(path, Modified));
        Assert.False(snapshots.Confirmed());
        Assert.False(snapshots.Accept(path[..^1], Removed));

        snapshots = Start(out path);
        Assert.True(snapshots.Accept(path, Added));
        Assert.False(snapshots.Accept(path, Removed));

        snapshots = Start(out path);
        Assert.True(snapshots.Accept(path, Added));
        Assert.True(snapshots.Accept(path, Modified));
        Assert.True(snapshots.Accept(path, Modified));
        Assert.False(snapshots.Accept(path, Modified));
    }

    [Fact]
    public void MissingOrExtraJournalRecordsPreventRenewal()
    {
        if (!OperatingSystem.IsWindows()) return;
        for (int i = 0; i < Ntfs.Length; i++)
        {
            var missing = Watched();
            Journal(missing, 1, [.. Ntfs[..i], .. Ntfs[(i + 1)..]]);
            Assert.False(missing.Confirmed());
        }

        var snapshots = Watched();
        Journal(snapshots, 1, Ntfs);
        Assert.True(snapshots.Confirmed());
        Journal(snapshots, Other, Ntfs);
        Assert.False(snapshots.Confirmed());

        snapshots = Watched();
        Journal(snapshots, 1, [0x100, 0x102, 0x80000102, 0x1000]);
        snapshots.Observe(Other, 1, 0x2000, Archive);
        Assert.False(snapshots.Confirmed());
    }

    [Fact]
    public void JournalRequiresDistinctStableIdsWithoutOtherLinks()
    {
        if (!OperatingSystem.IsWindows()) return;
        var snapshots = Watched();
        Journal(snapshots, 1, Ntfs[..^1]);
        snapshots.Observe(identity.Id, Other, Ntfs[^1], Archive);
        Assert.False(snapshots.Confirmed());

        snapshots = Watched();
        Notifications(snapshots, Complete(snapshots));
        Journal(snapshots, 1, Ntfs);
        Journal(snapshots, 1, Ntfs);
        Assert.False(snapshots.Confirmed());

        snapshots = Watched();
        Journal(snapshots, 1, Ntfs);
        snapshots.Observe(Other, 1, 0x102, Archive);
        Assert.False(snapshots.Confirmed());

        snapshots = Watched();
        Journal(snapshots, 1, [0x100, 0x102, 0x10000, 0x80000102, 0x80000200]);
        Assert.False(snapshots.Confirmed());
    }

    [Fact]
    public void ReplacingTheTemporaryDirectoryInvalidatesTheMatch()
    {
        if (!OperatingSystem.IsWindows()) return;
        var snapshots = Watched();
        Journal(snapshots, 1, Ntfs);
        Assert.True(snapshots.Confirmed());
        Directory.Move(directory, Path.Combine(root.FullName, "old"));
        Directory.CreateDirectory(directory);
        Assert.False(snapshots.Confirmed());
    }
}
