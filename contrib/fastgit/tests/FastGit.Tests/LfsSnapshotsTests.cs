namespace FastGit;

public sealed class LfsSnapshotsTests : IDisposable
{
    private static readonly uint[] Move = [0x100, 0x102, 0x80000102, 0x1000];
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

    private LfsSnapshots Watch() => new(directory, identity, storage);

    private void Unlink(LfsSnapshots batch, UInt128 file, uint[]? reasons = null)
    {
        foreach (uint reason in reasons ?? Move)
            batch.Observe(identity.Id, file, reason, Archive, 0);
        batch.Observe(Other, file, 0x2000, Archive, 0);
    }

    [Fact]
    public void ATemporaryRenameNeedsIndependentProofOfTheDestination()
    {
        if (!OperatingSystem.IsWindows()) return;
        var batch = Watch();
        Unlink(batch, 1);
        Assert.True(batch.IsUnlinkSource(identity.Id, Other));
        Assert.False(batch.IsUnlinkSource(identity.Id, Other + 1));
        Assert.False(batch.IsUnlinkSource(Other, Other));
        Unlink(batch, 2, [0x100, 0x102, 0x103, 0x80000103, 0x1000]);
        batch.Observe(Other, 1, 0x80002200, Archive, 0);
        Assert.Equal(2, batch.PendingUnlinks);
        Assert.True(batch.IsUnlinkSource(identity.Id, Other));
        Assert.False(batch.NextBatch().IsUnlinkSource(identity.Id, Other));
    }

    [Fact]
    public void StartupReplayDoesNotShareAnInProgressBatch()
    {
        if (!OperatingSystem.IsWindows()) return;
        var active = Watch();
        var probe = active.ForProbe();
        Unlink(probe, 1);
        Assert.True(probe.IsUnlinkSource(identity.Id, Other));
        Assert.False(active.IsUnlinkSource(identity.Id, Other));
    }

    [Fact]
    public void AConfirmedUnlinkCannotCoverAnUnrelatedMoveOrPublication()
    {
        if (!OperatingSystem.IsWindows()) return;
        foreach (var reason in new uint[] { 0x2000, 0x80002000, 0x80002200, 0x10000 })
        {
            var batch = Watch();
            Unlink(batch, 1);
            batch.Observe(Other + 1, 1, reason, Archive, 0);
            Assert.False(batch.IsUnlinkSource(identity.Id, Other));
        }
    }

    [Fact]
    public void OnlyUnrelatedVolumeLinksCanCoexistWithATemporaryFile()
    {
        if (!OperatingSystem.IsWindows()) return;
        const uint link = 0x80010000;
        var batch = Watch();
        batch.Observe(9, Other, link, Archive, 0);
        Unlink(batch, 1);
        Assert.True(batch.IsUnlinkSource(identity.Id, Other));
        batch.Observe(9, 1, link, Archive, 0);
        Assert.False(batch.IsUnlinkSource(identity.Id, Other));
        foreach (uint earlier in new uint[] { 0, 1 })
        {
            batch = Watch();
            batch.Observe(9, earlier, link, Archive, 0);
            Unlink(batch, 1);
            Assert.False(batch.IsUnlinkSource(identity.Id, Other));
        }
    }

    [Theory]
    [InlineData(4096)]
    [InlineData(4097)]
    public void EveryTemporaryFileRemainsSensitiveToLaterLinks(int count)
    {
        if (!OperatingSystem.IsWindows()) return;
        var batch = Watch();
        for (uint i = 1; i <= count; i++)
            Unlink(batch, Other + i);
        Assert.Equal(count, batch.PendingUnlinks);
        Assert.True(batch.IsUnlinkSource(identity.Id, Other));
        batch.Observe(Other, Other + (uint)count, 0x80010000, Archive, 0);
        Assert.False(batch.IsUnlinkSource(identity.Id, Other));
    }

    [Theory]
    [InlineData(4096)]
    [InlineData(4097)]
    public void EveryEarlierLinkIsRememberedUntilTheBatchEnds(int count)
    {
        if (!OperatingSystem.IsWindows()) return;
        var batch = Watch();
        for (uint i = 1; i <= count; i++)
            batch.Observe(Other, Other + i, 0x80010000, Archive, 0);
        var last = Other + (uint)count;
        batch.Observe(Other, last, 0x80010000, Archive, 0);
        Unlink(batch, 1);
        Assert.True(batch.IsUnlinkSource(identity.Id, Other));
        Unlink(batch, last);
        Assert.False(batch.IsUnlinkSource(identity.Id, Other));

        batch = batch.NextBatch();
        batch.Observe(Other, 1, 0x80010000, Archive, 0);
        batch = batch.NextBatch();
        Unlink(batch, 1);
        Assert.True(batch.IsUnlinkSource(identity.Id, Other));
    }

    [Fact]
    public void MissingStepsAndIdReuseAreNotValidUnlinks()
    {
        if (!OperatingSystem.IsWindows()) return;
        for (int i = 0; i < Move.Length; i++)
        {
            var missing = Watch();
            Unlink(missing, 1, [.. Move[..i], .. Move[(i + 1)..]]);
            Assert.False(missing.IsUnlinkSource(identity.Id, Other));
        }
        var batch = Watch();
        Unlink(batch, 1);
        Unlink(batch, 1);
        Assert.False(batch.IsUnlinkSource(identity.Id, Other));
    }

    [Fact]
    public void NonzeroSourceAndUnusualAttributesRejectTheJournal()
    {
        if (!OperatingSystem.IsWindows()) return;
        foreach (var sample in new[] { (Archive, 1u), (Archive | FileAttributes.Hidden, 0u) })
        {
            var batch = Watch();
            batch.Observe(identity.Id, 1, 0x100, sample.Item1, sample.Item2);
            Unlink(batch, 1, Move[1..]);
            Assert.False(batch.IsUnlinkSource(identity.Id, Other));
        }
    }

    [Fact]
    public void AReplacementStoreCannotReuseTheOriginalTemporaryDirectory()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.Combine(root.FullName, "lfs");
        var tmp = Directory.CreateDirectory(Path.Combine(path, "tmp")).FullName;
        var original = FileIdentity.At(tmp)!.Value;
        var batch = new LfsSnapshots(tmp, original, FileIdentity.At(path)!.Value);
        foreach (uint reason in Move)
            batch.Observe(original.Id, 1, reason, Archive, 0);
        batch.Observe(Other, 1, 0x2000, Archive, 0);
        Assert.True(batch.IsUnlinkSource(original.Id, Other));
        Directory.Move(path, path + "-old");
        Directory.CreateDirectory(path);
        Directory.Move(Path.Combine(path + "-old", "tmp"), tmp);
        Assert.Equal(original, FileIdentity.At(tmp));
        Assert.False(batch.IsUnlinkSource(original.Id, Other));
    }

    [Fact]
    public void ReplacingTheTemporaryDirectoryInvalidatesTheMatch()
    {
        if (!OperatingSystem.IsWindows()) return;
        var batch = Watch();
        Unlink(batch, 1);
        Assert.True(batch.IsUnlinkSource(identity.Id, Other));
        Directory.Move(directory, Path.Combine(root.FullName, "old"));
        Directory.CreateDirectory(directory);
        Assert.False(batch.IsUnlinkSource(identity.Id, Other));
    }
}
