using System.Security.Cryptography;
using System.Text;
using FastGit.Update;
using static FastGit.Update.UpdateTransaction;

namespace FastGit;

public sealed class UpdateTransactionTests : IDisposable
{
    private const string Git = "ucrt64/bin/git.exe";
    private const string Alias = "ucrt64/bin/git-upload-pack.exe";
    private const string Copy = "ucrt64/libexec/git-core/git.exe";
    private const string Marker = "ucrt64/libexec/fastgit/fastgit-daemon.build";
    private const string Old = "0.5.6", Next = "0.5.7", Later = "0.5.8";
    private readonly string root = Directory.CreateTempSubdirectory("FastGit-update-").FullName;
    private string At(string name) => Path.Combine(root, name);
    private string Work => At(UpdateJournal.DirectoryName);
    private static byte[] Data(string name, string version) =>
        Encoding.UTF8.GetBytes($"{name} {version}");
    private static Stream Open(string entry) => new MemoryStream(Data(entry, Next));

    private static UpdatePlan Plan(string old = Old, string next = Next)
    {
        UpdateFile File(string path, string entry, string? link = null)
        {
            string Hash(string version) =>
                Convert.ToHexString(SHA256.HashData(Data(entry, version)));
            return new(path, entry, Hash(old), Hash(next), link);
        }
        return new(old, next, [File(Git, Git), File(Alias, Git, Git),
            File(Copy, Git), File(Marker, Marker)]);
    }

    public UpdateTransactionTests()
    {
        if (!OperatingSystem.IsWindows()) return;
        foreach (var file in Plan().Files)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(At(file.Path))!);
            if (file.LinkTo != null) CreateLink(At(file.Path), At(file.LinkTo));
            else File.WriteAllBytes(At(file.Path), Data(file.Entry, Old));
        }
    }

    public void Dispose() => Directory.Delete(root, true);

    private void Check(string version)
    {
        foreach (var file in Plan().Files)
            Assert.Equal(Data(file.Entry, version), File.ReadAllBytes(At(file.Path)));
        Assert.True(Installation.SameFile(At(Git), At(Alias)));
        Assert.False(Installation.SameFile(At(Git), At(Copy)));
    }

    private UpdateJournal Interrupt(int published)
    {
        var journal = Prepare(root, Plan(), Open);
        foreach (var slot in journal.Files.Take(published)) Publish(slot);
        Assert.True(HasPendingRecovery(root));
        return journal;
    }

    [Fact]
    public void SharedReaderKeepsTheOldImageAcrossTwoUpdates()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var reader = File.Open(At(Git), FileMode.Open, FileAccess.Read,
            FileShare.Read | FileShare.Delete);
        string version = Old;
        Assert.True(Apply(root, Plan(), Open, value =>
        {
            Check(Next);
            version = value;
        }).Changed);
        Assert.Equal(Next, version);
        Assert.True(Apply(root, Plan(Next, Later),
            entry => new MemoryStream(Data(entry, Later)), value => version = value).Changed);
        Assert.Equal(Later, version);
        Check(Later);
        using var saved = new MemoryStream();
        reader.CopyTo(saved);
        Assert.Equal(Data(Git, Old), saved.ToArray());
        Assert.False(Apply(root, new(Later, Later, []), _ => throw new Exception(),
            _ => throw new Exception()).Changed);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void RecoveryReversesOnlyPublishedNamesAndCanRunAgain(int published)
    {
        if (!OperatingSystem.IsWindows()) return;
        CreateLink(At("original"), At(Git));
        Interrupt(published);
        Assert.Throws<IOException>(() => Apply(root, Plan(), Open, _ => { }));
        Assert.Throws<IOException>(() => Cleanup(root));
        var versions = new List<string>();
        Assert.Equal(new UpdateResult(true, 0), Recover(root, versions.Add));
        Assert.Equal(new UpdateResult(false, 0), Recover(root, versions.Add));
        Assert.Equal(published == 4 ? [Old] : Array.Empty<string>(), versions);
        Check(Old);
        Assert.True(Installation.SameFile(At("original"), At(Git)));
        Assert.Empty(Directory.GetFiles(Work));
    }

    [Theory]
    [Trait("Category", "Slow")]
    [InlineData(Git)]
    [InlineData(Copy)]
    [InlineData(Marker)]
    public void DeniedDeleteRollsBackEarlierFiles(string blocked)
    {
        if (!OperatingSystem.IsWindows()) return;
        using (File.OpenRead(At(blocked)))
        {
            Assert.ThrowsAny<IOException>(() => Apply(root, Plan(), Open,
                _ => throw new InvalidOperationException()));
            Assert.False(HasPendingRecovery(root));
            Check(Old);
        }
        Assert.Equal(0, Cleanup(root));
        Assert.True(Apply(root, Plan(), Open, _ => { }).Changed);
        Check(Next);
    }

    [Fact]
    public void ChangedPayloadOrTargetFailsBeforePublishing()
    {
        if (!OperatingSystem.IsWindows()) return;
        Assert.Throws<IOException>(() => Apply(root, Plan(), entry =>
            entry == Marker ? new MemoryStream([42]) : Open(entry), _ => { }));
        Check(Old);
        File.WriteAllText(At(Copy), "local change");
        Assert.Throws<IOException>(() => Apply(root, Plan(), Open, _ => { }));
        Assert.Equal("local change", File.ReadAllText(At(Copy)));
        Assert.Equal(Data(Git, Old), File.ReadAllBytes(At(Git)));
        Assert.Empty(Directory.GetFiles(Work));
    }

    [Fact]
    public void ReplacedTargetWithIdenticalBytesIsNotOverwritten()
    {
        if (!OperatingSystem.IsWindows()) return;
        var journal = Interrupt(2);
        File.WriteAllBytes(At("other"), Data(Git, Old));
        File.Move(At("other"), At(Copy), true);
        CreateLink(At("witness"), At(Copy));
        Assert.Throws<IOException>(() => Publish(journal.Files[2]));
        Recover(root, _ => { });
        Assert.True(Installation.SameFile(At("witness"), At(Copy)));
        Check(Old);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RecoveryPreservesUnexpectedContentAndRetainsItsJournal(bool backup)
    {
        if (!OperatingSystem.IsWindows()) return;
        var journal = Interrupt(3);
        string changed = backup ? journal.Files[0].Old : At(Git);
        File.WriteAllText(changed, "external edit");
        Assert.Throws<IOException>(() => Recover(root, _ => { }));
        Assert.Equal("external edit", File.ReadAllText(changed));
        Assert.True(HasPendingRecovery(root));
        Assert.Equal(Data(Git, Old), File.ReadAllBytes(At(Copy)));
        File.WriteAllBytes(changed, Data(Git, backup ? Old : Next));
        Assert.True(Recover(root, _ => { }).Changed);
        Check(Old);
    }

    [Theory]
    [Trait("Category", "Slow")]
    [InlineData(true)]
    [InlineData(false)]
    public void BlockedRollbackStillRestoresOtherFilesAndCanRetry(bool locked)
    {
        if (!OperatingSystem.IsWindows()) return;
        var journal = Interrupt(4);
        if (!locked)
        {
            File.WriteAllBytes(At("replacement"), Data(Git, Next));
            File.Move(At("replacement"), At(Copy), true);
        }
        CreateLink(At("witness"), At(Copy));
        using (locked ? File.OpenRead(At(Copy)) : null)
        {
            Assert.Throws<IOException>(() => Recover(root, _ => Assert.Fail()));
            Assert.True(HasPendingRecovery(root));
            Assert.True(Installation.SameFile(At("witness"), At(Copy)));
            Assert.Equal(Data(Git, Next), File.ReadAllBytes(At(Copy)));
            Assert.Equal(Data(Git, Old), File.ReadAllBytes(At(Git)));
            Assert.Equal(Data(Marker, Old), File.ReadAllBytes(At(Marker)));
            Assert.True(Installation.SameFile(At(Git), At(Alias)));
        }
        if (!locked)
        {
            File.Delete(At(Copy));
            CreateLink(At(Copy), journal.Files[2].New);
        }
        string version = Next;
        Assert.True(Recover(root, value => version = value).Changed);
        Assert.Equal(Old, version);
        Check(Old);
    }

    [Fact]
    public void InterruptedVersionRollbackIsRetriedAfterAllFilesWereRestored()
    {
        if (!OperatingSystem.IsWindows()) return;
        var attempts = new List<string>();
        var failure = Assert.Throws<IOException>(() => Apply(root, Plan(), Open, version =>
        {
            attempts.Add(version);
            throw new IOException("Version write denied");
        }));
        Assert.Contains("--recover", failure.Message);
        Check(Old);
        Assert.True(HasPendingRecovery(root));
        Assert.True(Recover(root, attempts.Add).Changed);
        Assert.Equal([Next, Old, Old], attempts);
        Assert.Empty(Directory.GetFiles(Work));
    }

    [Fact]
    public void LateModificationCannotCommitOrDiscardTheOriginal()
    {
        if (!OperatingSystem.IsWindows()) return;
        string version = Old;
        Assert.Throws<IOException>(() => Apply(root, Plan(), Open, value =>
        {
            version = value;
            File.WriteAllText(At(Copy), "intervening write");
        }));
        Assert.Equal(Next, version);
        Assert.Equal("intervening write", File.ReadAllText(At(Copy)));
        Assert.Equal(Data(Git, Old), File.ReadAllBytes(At(Git)));
        Assert.True(HasPendingRecovery(root));
        File.WriteAllBytes(At(Copy), Data(Git, Next));
        Assert.True(Recover(root, value => version = value).Changed);
        Assert.Equal(Old, version);
        Check(Old);
    }

    [Fact]
    public void CommittedImagesAwaitCleanupWithoutRollingBackEitherGeneration()
    {
        if (!OperatingSystem.IsWindows()) return;
        FileStream? busy = null;
        try
        {
            var result = Apply(root, Plan(), Open, _ =>
                busy = File.OpenRead(Directory.GetFiles(Work, "*.2.old").Single()));
            Assert.Equal(new UpdateResult(true, 1), result);
            Assert.False(HasPendingRecovery(root));
            Assert.Equal(new UpdateResult(false, 1), Recover(root, _ => Assert.Fail()));
            Check(Next);
            result = Apply(root, Plan(Next, Later),
                entry => new MemoryStream(Data(entry, Later)), _ => { });
            Assert.Equal(new UpdateResult(true, 1), result);
            Check(Later);
        }
        finally { busy?.Dispose(); }
        Assert.Equal(0, Cleanup(root));
        Assert.Empty(Directory.GetFiles(Work));
        Check(Later);
    }

    [Fact]
    public void CleanupRemovesOnlyNamedStagingFiles()
    {
        if (!OperatingSystem.IsWindows()) return;
        var journal = UpdateJournal.Create(root, Plan());
        File.WriteAllText(journal.Files[0].New, "interrupted extraction");
        var other = Path.Combine(Work, $"{Guid.NewGuid():N}.0.old");
        File.WriteAllText(other, "unrelated");
        Assert.Equal(0, Cleanup(root));
        Assert.Equal([other], Directory.GetFiles(Work));
        Check(Old);
    }

    [Theory]
    [InlineData("../other")]
    [InlineData("unrelated")]
    [InlineData(Copy)]
    public void InvalidPendingPathsNeverAuthorizeRestoration(string invalid)
    {
        if (!OperatingSystem.IsWindows()) return;
        Interrupt(3);
        string path = UpdateJournal.Pending(root);
        string original = File.ReadAllText(path);
        File.WriteAllText(path, original.Replace(Git, invalid, StringComparison.Ordinal));
        Assert.Throws<InvalidDataException>(() => Recover(root, _ => Assert.Fail()));
        Assert.True(HasPendingRecovery(root));
        Assert.Equal(Data(Git, Next), File.ReadAllBytes(At(Git)));
        File.WriteAllText(path, original);
        Assert.True(Recover(root, _ => { }).Changed);
        Check(Old);
    }
}
