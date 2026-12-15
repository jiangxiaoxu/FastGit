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
    private readonly FileIdentity identity, storage;

    public LfsSnapshotsTests()
    {
        directory = root.CreateSubdirectory("tmp").FullName;
        if (OperatingSystem.IsWindows())
        {
            identity = FileIdentity.At(directory)!.Value;
            storage = FileIdentity.At(root.FullName)!.Value;
        }
    }

    public void Dispose() => root.Delete(recursive: true);

    private const string First = "lfs/tmp/123";
    private const string Second = "lfs/tmp/456";

    private static void Notifications(LfsSnapshots snapshots, string path,
        bool reFS = false, bool parent = false)
    {
        Assert.Null(snapshots.ObservePath(path, Added));
        Assert.Null(snapshots.ObservePath(path, Modified));
        if (reFS) Assert.Null(snapshots.ObservePath(path, Modified));
        Assert.Null(snapshots.ObservePath(path, Removed));
        if (parent) Assert.Null(snapshots.ObservePath("lfs/tmp", Modified));
    }

    private LfsSnapshots Watched()
    {
        var snapshots = new LfsSnapshots(directory, identity, storage);
        Notifications(snapshots, First);
        return snapshots;
    }

    private void Journal(LfsSnapshots snapshots, UInt128 file, uint[] reasons)
    {
        foreach (uint reason in reasons)
            snapshots.Observe(identity.Id, file, reason, Archive, 0);
    }

    [Fact]
    public void ChecksNeedBothStreamsInTheSameBatch()
    {
        if (!OperatingSystem.IsWindows()) return;
        var snapshots = new LfsSnapshots(directory, identity, storage);
        snapshots.Observe(Other, 1, 0x102, Archive, 0);
        Assert.False(snapshots.Active);
        Journal(snapshots, 1, Ntfs);
        Assert.True(snapshots.Active);
        Assert.NotNull(snapshots.Check());
        Notifications(snapshots, "lfs/tmp/0", true, true);
        Assert.Null(snapshots.Check());
        Notifications(snapshots, "lfs/tmp/4294967295");
        Assert.NotNull(snapshots.Check());
        Journal(snapshots, Other, ReFS);
        Assert.Null(snapshots.Check());

        snapshots = snapshots.NextBatch();
        Assert.False(snapshots.Active);
        Notifications(snapshots, "lfs/tmp/1");
        Assert.True(snapshots.Active);
        Assert.NotNull(snapshots.Check());
        Assert.NotNull(snapshots.ObservePath("lfs/tmp/1", Added));
    }

    [Theory]
    [InlineData("lfs/tmp/")]
    [InlineData("lfs/tmp/01")]
    [InlineData("lfs/tmp/4294967296")]
    [InlineData("lfs/tmp/+1")]
    [InlineData("lfs/tmp/1a")]
    [InlineData("lfs/tmp/1\0")]
    [InlineData("lfs/tmp/00000000000")]
    [InlineData("lfs/tmp/1 ")]
    [InlineData("lfs/tmp/fastgit-0123456789abcdef0123456789abcdef-1")]
    [InlineData("lfs/tmp/1/2")]
    [InlineData("lfs/TMP/1")]
    [InlineData("lfs/objects/1")]
    public void ChecksRequireDecimalTemporaryNames(string path)
    {
        var snapshots = new LfsSnapshots(directory, identity, storage);
        Assert.NotNull(snapshots.ObservePath(path, Added));
    }

    [Fact]
    public void FailedLocalChecksCannotBeCoveredByOtherWorktrees()
    {
        if (!OperatingSystem.IsWindows()) return;
        var snapshots = Watched();
        snapshots.BeginCheck();
        Journal(snapshots, 1, Ntfs);
        snapshots.BeginCheck();
        snapshots.EndCheck();
        Assert.Equal("unfinished check", snapshots.Check());
        snapshots.EndCheck();
        Assert.Null(snapshots.Check());

        // A stat match can avoid invoking the filter altogether.
        snapshots = snapshots.NextBatch();
        snapshots.BeginCheck();
        snapshots.EndCheck();
        Assert.False(snapshots.Active);
    }

    [Fact]
    public void TwoWorktreesCanInterleaveBothStreams()
    {
        if (!OperatingSystem.IsWindows()) return;
        var snapshots = new LfsSnapshots(directory, identity, storage);
        Journal(snapshots, 1, ReFS[..2]);
        Journal(snapshots, Other, Ntfs[..1]);
        Journal(snapshots, 1, ReFS[2..^1]);
        Journal(snapshots, Other, Ntfs[1..]);
        Journal(snapshots, 1, ReFS[^1..]);
        Assert.Null(snapshots.ObservePath(First, Added));
        Assert.Null(snapshots.ObservePath(Second, Added));
        Assert.Null(snapshots.ObservePath(First, Modified));
        Assert.Null(snapshots.ObservePath(Second, Modified));
        Assert.Null(snapshots.ObservePath(Second, Removed));
        Assert.Equal("incomplete temporary file", snapshots.Check());
        Assert.Null(snapshots.ObservePath(First, Removed));
        Assert.Null(snapshots.Check());
        Assert.Equal("temporary notifications", snapshots.ObservePath(Second, Added));
    }

    [Fact]
    public void InterleavingCannotHideAMissingStepOrReuseAnId()
    {
        if (!OperatingSystem.IsWindows()) return;
        var snapshots = Watched();
        Notifications(snapshots, Second);
        Journal(snapshots, 1, Ntfs[..2]);
        Journal(snapshots, Other, Ntfs);
        Journal(snapshots, 1, Ntfs[^1..]);
        Assert.Equal("temporary journal", snapshots.Check());

        snapshots = Watched();
        Notifications(snapshots, Second);
        Journal(snapshots, 1, Ntfs);
        Journal(snapshots, 1, ReFS);
        Assert.Equal("temporary journal", snapshots.Check());
    }

    [Fact]
    public void ChecksRejectIncompleteDeletesAndPublication()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string file = "lfs/tmp/123";
        var snapshots = new LfsSnapshots(directory, identity, storage);
        Journal(snapshots, 1, Ntfs);
        Assert.Null(snapshots.ObservePath(file, Added));
        Assert.Null(snapshots.ObservePath(file, Modified));
        Assert.NotNull(snapshots.Check());
        Assert.NotNull(snapshots.ObservePath(file, RenamedFrom));

        snapshots = snapshots.NextBatch();
        Notifications(snapshots, file);
        Journal(snapshots, 1, [.. ReFS[..^1], 0x1000]);
        snapshots.Observe(Other, 1, 0x2000, Archive, 0);
        snapshots.Observe(Other, 1, 0x80002000, Archive, 0);
        Assert.NotNull(snapshots.Check());

        snapshots = snapshots.NextBatch();
        Notifications(snapshots, file);
        Journal(snapshots, 1, Ntfs);
        snapshots.Observe(identity.Id, Other, 0x102, Archive, 0);
        Assert.NotNull(snapshots.Check());
    }

    [Fact]
    public void ATemporaryRenameNeedsIndependentProofOfTheDestination()
    {
        if (!OperatingSystem.IsWindows()) return;
        var snapshots = Watched();
        Journal(snapshots, 1, [.. Ntfs[..^1], 0x1000]);
        snapshots.Observe(Other, 1, 0x2000, Archive, 0);
        Assert.True(snapshots.IsUnlinkSource(identity.Id, Other));
        Assert.False(snapshots.IsUnlinkSource(identity.Id, Other + 1));
        Assert.False(snapshots.IsUnlinkSource(Other, Other));
        snapshots.ConfirmUnlinks(Other + 1);
        Assert.Equal("temporary journal", snapshots.Check());

        Journal(snapshots, 2, [.. Ntfs[..^1], 0x1000]);
        snapshots.Observe(Other, 2, 0x2000, Archive, 0);
        snapshots.Observe(Other, 1, 0x80002200, Archive, 0);
        Assert.Equal("temporary journal", snapshots.Check());
        snapshots.ConfirmUnlinks(Other);
        Assert.Equal("incomplete temporary file", snapshots.Check());
        Notifications(snapshots, Second);
        Assert.Null(snapshots.Check());
        Assert.False(snapshots.NextBatch().Active);
    }

    [Fact]
    public void AScanProbeDoesNotShareAnInProgressBatch()
    {
        if (!OperatingSystem.IsWindows()) return;
        var active = Watched();
        active.BeginCheck();
        var probe = active.ForProbe();
        Assert.False(probe.Active);
        Journal(probe, 1, [.. Ntfs[..^1], 0x1000]);
        probe.Observe(Other, 1, 0x2000, Archive, 0);
        Assert.True(probe.IsUnlinkSource(identity.Id, Other));
        Assert.False(active.IsUnlinkSource(identity.Id, Other));
        active.EndCheck();
        Journal(active, 1, Ntfs);
        Assert.Null(active.Check());
    }

    [Fact]
    public void AConfirmedUnlinkCannotCoverAnUnrelatedMoveOrPublication()
    {
        if (!OperatingSystem.IsWindows()) return;
        foreach (var reason in new uint[] { 0x2000, 0x80002000, 0x80002200, 0x10000 })
        {
            var snapshots = Watched();
            Journal(snapshots, 1, [.. Ntfs[..^1], 0x1000]);
            snapshots.Observe(Other, 1, 0x2000, Archive, 0);
            snapshots.Observe(Other + 1, 1, reason, Archive, 0);
            Assert.False(snapshots.IsUnlinkSource(identity.Id, Other));
            snapshots.ConfirmUnlinks(Other);
            Assert.NotNull(snapshots.Check());
        }
    }

    [Fact]
    public void OnlyUnrelatedVolumeLinksCanCoexistWithATemporaryFile()
    {
        if (!OperatingSystem.IsWindows()) return;
        const uint link = 0x80010000;
        var snapshots = Watched();
        // Matching low 64 bits do not make these the same ReFS file.
        snapshots.Observe(9, Other, link, Archive, 0);
        Journal(snapshots, 1, Ntfs[..2]);
        snapshots.Observe(9, 2, link, Archive, 0);
        Journal(snapshots, 1, Ntfs[2..]);
        Assert.Null(snapshots.Check());
        snapshots.Observe(9, 1, link, Archive, 0);
        Assert.NotNull(snapshots.Check());

        foreach (uint earlier in new uint[] { 0, 1 })
        {
            snapshots = Watched();
            snapshots.Observe(9, earlier, link, Archive, 0);
            Journal(snapshots, 1, Ntfs);
            Assert.NotNull(snapshots.Check());
        }
    }

    [Fact]
    public void LinkEvidenceIsBoundedAndExpiresWithTheBatch()
    {
        if (!OperatingSystem.IsWindows()) return;
        var snapshots = new LfsSnapshots(directory, identity, storage);
        for (uint i = 2; i <= LfsSnapshots.Limit + 1; i++)
            snapshots.Observe(Other, i, 0x80010000, Archive, 0);
        snapshots.Observe(Other, LfsSnapshots.Limit + 1u, 0x80010000, Archive, 0);
        Notifications(snapshots, "lfs/tmp/123");
        Journal(snapshots, 1, Ntfs);
        Assert.Null(snapshots.Check());
        snapshots.Observe(Other, LfsSnapshots.Limit + 2u, 0x80010000, Archive, 0);
        Assert.Equal("link evidence limit", snapshots.Check());

        snapshots = snapshots.NextBatch();
        snapshots.Observe(Other, 1, 0x80010000, Archive, 0);
        Assert.False(snapshots.Active);
        snapshots = snapshots.NextBatch();
        Notifications(snapshots, "lfs/tmp/123");
        Journal(snapshots, 1, Ntfs);
        Assert.Null(snapshots.Check());
    }

    [Fact]
    public void ChecksAreBoundedPerBatch()
    {
        if (!OperatingSystem.IsWindows()) return;
        var snapshots = new LfsSnapshots(directory, identity, storage);
        for (uint i = 1; i <= LfsSnapshots.Limit; i++)
        {
            Journal(snapshots, i, Ntfs);
            Notifications(snapshots, $"lfs/tmp/{i}");
        }
        Assert.Null(snapshots.Check());
        Assert.Equal("temporary file limit",
            snapshots.ObservePath($"lfs/tmp/{LfsSnapshots.Limit + 1}", Added));
        Journal(snapshots, LfsSnapshots.Limit + 1u, Ntfs);
        Assert.Equal("temporary file limit", snapshots.Check());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void MatchesEveryCompletedCheck(bool reFS, bool parent)
    {
        if (!OperatingSystem.IsWindows()) return;
        var snapshots = new LfsSnapshots(directory, identity, storage);
        Notifications(snapshots, First, reFS, parent);
        Notifications(snapshots, Second, reFS, parent);
        Journal(snapshots, 1, reFS ? ReFS : Ntfs);
        Assert.NotNull(snapshots.Check());
        Journal(snapshots, Other, reFS ? ReFS : Ntfs);
        Assert.Null(snapshots.Check());
    }

    [Fact]
    public void ADelayedTimestampDoesNotExplainAChangedDirectory()
    {
        if (!OperatingSystem.IsWindows()) return;
        var snapshots = new LfsSnapshots(directory, identity, storage);
        Assert.Null(snapshots.ObservePath("lfs/tmp", Modified));
        Assert.True(snapshots.Active);
        Assert.Null(snapshots.Check());
        snapshots.Observe(Other, identity.Id, 0x80008000, FileAttributes.Directory, 0);
        Assert.Equal("temporary directory", snapshots.Check());

        snapshots = new LfsSnapshots(directory, identity, storage);
        Assert.Null(snapshots.ObservePath("lfs/tmp", Modified));
        Assert.Null(snapshots.ObservePath("lfs/tmp", Modified));
        Assert.Null(snapshots.ObservePath("lfs/tmp", Modified));
        Assert.Equal("temporary directory", snapshots.Check());
        Assert.Equal("temporary directory", snapshots.ObservePath("lfs/tmp", Removed));
    }

    [Fact]
    public void AStorageTimestampRequiresAnUnchangedStoreAndTemporaryDirectory()
    {
        if (!OperatingSystem.IsWindows()) return;
        var snapshots = new LfsSnapshots(directory, identity, storage);
        Assert.Null(snapshots.ObservePath("lfs", Modified));
        Assert.True(snapshots.Active);
        Assert.Null(snapshots.Check());
        Assert.Equal("storage change", snapshots.ObservePath("lfs", Modified));

        snapshots = snapshots.NextBatch();
        Assert.False(snapshots.Active);
        Assert.Null(snapshots.ObservePath("lfs", Modified));
        Notifications(snapshots, First);
        Journal(snapshots, 1, [.. Ntfs[..^1], 0x1000]);
        snapshots.Observe(Other, 1, 0x2000, Archive, 0);
        Assert.True(snapshots.IsUnlinkSource(identity.Id, Other));
        snapshots.ConfirmUnlinks(Other);
        Assert.Null(snapshots.Check());

        foreach (var kind in new[] { Added, Removed, RenamedFrom, RenamedTo })
            Assert.Equal("storage change", snapshots.ForProbe().ObservePath("lfs", kind));
        Assert.Equal("storage change", snapshots.ForProbe().ObservePath("LFS", Modified));
    }

    [Fact]
    public void AStorageTimestampCannotExplainJournalActivityAtTheRoot()
    {
        if (!OperatingSystem.IsWindows()) return;
        var snapshots = new LfsSnapshots(directory, identity, storage);
        Assert.Null(snapshots.ObservePath("lfs", Modified));
        snapshots.Observe(Other, storage.Id, 0x80008000, FileAttributes.Directory, 0);
        Assert.Equal("storage change", snapshots.Check());

        var probe = snapshots.ForProbe();
        probe.Observe(storage.Id, 1, 0x100, Archive, 0);
        Assert.Equal("storage change", probe.Check());
        Assert.Null(probe.ObservePath("lfs", Modified));
        Assert.Equal("storage change", probe.Check());

        Journal(probe, 2, [.. Ntfs[..^1], 0x1000]);
        probe.Observe(Other, 2, 0x2000, Archive, 0);
        Assert.True(probe.IsUnlinkSource(identity.Id, Other));
        probe.ConfirmUnlinks(Other);
        Assert.Equal("storage change", probe.Check());

        snapshots = snapshots.NextBatch();
        snapshots.Observe(storage.Id, identity.Id, 0x80008000, FileAttributes.Directory, 0);
        Assert.Equal("temporary directory", snapshots.Check());
    }

    [Fact]
    public void AReplacementStoreCannotReuseTheOriginalTemporaryDirectory()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.Combine(root.FullName, "lfs");
        var tmp = Directory.CreateDirectory(Path.Combine(path, "tmp")).FullName;
        var original = FileIdentity.At(tmp)!.Value;
        var snapshots = new LfsSnapshots(tmp, original, FileIdentity.At(path)!.Value);
        Directory.Move(path, path + "-old");
        Directory.CreateDirectory(path);
        Directory.Move(Path.Combine(path + "-old", "tmp"), tmp);
        Assert.Equal(original, FileIdentity.At(tmp));
        Assert.Null(snapshots.ObservePath("lfs", Modified));
        Assert.Equal("storage change", snapshots.Check());
    }

    [Fact]
    public void ClassifiesStorageChangesWithoutIncludingThePath()
    {
        var snapshots = new LfsSnapshots(directory, identity, storage);
        Assert.Equal("object store", snapshots.ObservePath("lfs/objects/ab/123", Added));
        Assert.Equal("storage change", snapshots.ObservePath("lfs/incomplete/123", Added));
        Assert.Equal("temporary name", snapshots.ObservePath(
            $"lfs/tmp/fastgit-{Guid.NewGuid():N}-1", Added));
        Assert.True(LfsSnapshots.IsDetail("temporary name"));
        Assert.False(LfsSnapshots.IsDetail("lfs/tmp/123"));
    }

    [Fact]
    public void NonzeroSourceAndUnusualAttributesRejectTheJournal()
    {
        if (!OperatingSystem.IsWindows()) return;
        foreach (var sample in new[] { (Archive, 1u), (Archive | FileAttributes.Hidden, 0u) })
        {
            var snapshots = Watched();
            snapshots.Observe(identity.Id, 1, 0x100, sample.Item1, sample.Item2);
            Journal(snapshots, 1, Ntfs[1..]);
            Assert.Equal("temporary journal", snapshots.Check());
        }
    }

    [Fact]
    public void NotificationsRequireOneOrTwoWritesAndRemovalOfTheSameName()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string path = First;
        var snapshots = new LfsSnapshots(directory, identity, storage);
        Journal(snapshots, 1, Ntfs);
        Assert.NotNull(snapshots.Check());
        Assert.Null(snapshots.ObservePath(path, Added));
        Assert.Null(snapshots.ObservePath(path, Modified));
        Assert.NotNull(snapshots.Check());
        Assert.NotNull(snapshots.ObservePath(path[..^1], Removed));

        snapshots = new LfsSnapshots(directory, identity, storage);
        Assert.Null(snapshots.ObservePath(path, Added));
        Assert.NotNull(snapshots.ObservePath(path, Removed));

        snapshots = new LfsSnapshots(directory, identity, storage);
        Assert.Null(snapshots.ObservePath(path, Added));
        Assert.Null(snapshots.ObservePath(path, Modified));
        Assert.Null(snapshots.ObservePath(path, Modified));
        Assert.NotNull(snapshots.ObservePath(path, Modified));
    }

    [Fact]
    public void MissingOrExtraJournalRecordsPreventRenewal()
    {
        if (!OperatingSystem.IsWindows()) return;
        for (int i = 0; i < Ntfs.Length; i++)
        {
            var missing = Watched();
            Journal(missing, 1, [.. Ntfs[..i], .. Ntfs[(i + 1)..]]);
            Assert.NotNull(missing.Check());
        }

        var snapshots = Watched();
        Journal(snapshots, 1, Ntfs);
        Assert.Null(snapshots.Check());
        Journal(snapshots, Other, Ntfs);
        Assert.NotNull(snapshots.Check());

        snapshots = Watched();
        Journal(snapshots, 1, [0x100, 0x102, 0x80000102, 0x1000]);
        snapshots.Observe(Other, 1, 0x2000, Archive, 0);
        Assert.NotNull(snapshots.Check());
    }

    [Fact]
    public void JournalRequiresDistinctStableIdsWithoutOtherLinks()
    {
        if (!OperatingSystem.IsWindows()) return;
        var snapshots = Watched();
        Journal(snapshots, 1, Ntfs[..^1]);
        snapshots.Observe(identity.Id, Other, Ntfs[^1], Archive, 0);
        Assert.NotNull(snapshots.Check());

        snapshots = Watched();
        Notifications(snapshots, Second);
        Journal(snapshots, 1, Ntfs);
        Journal(snapshots, 1, Ntfs);
        Assert.NotNull(snapshots.Check());

        snapshots = Watched();
        Journal(snapshots, 1, Ntfs);
        snapshots.Observe(Other, 1, 0x102, Archive, 0);
        Assert.NotNull(snapshots.Check());

        snapshots = Watched();
        Journal(snapshots, 1, [0x100, 0x102, 0x10000, 0x80000102, 0x80000200]);
        Assert.NotNull(snapshots.Check());
    }

    [Fact]
    public void ReplacingTheTemporaryDirectoryInvalidatesTheMatch()
    {
        if (!OperatingSystem.IsWindows()) return;
        var snapshots = Watched();
        Journal(snapshots, 1, Ntfs);
        Assert.Null(snapshots.Check());
        Directory.Move(directory, Path.Combine(root.FullName, "old"));
        Directory.CreateDirectory(directory);
        Assert.NotNull(snapshots.Check());
    }
}
