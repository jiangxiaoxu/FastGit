using System.Security.Cryptography;
using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace FastGit;

public sealed class LfsCleanCacheTests
{
    private const string Name = "源.bin";
    private const int Size = 1 << 20;
    private static readonly byte[] Oid = SHA256.HashData(new byte[Size]);
    private static readonly string ObjectName = Convert.ToHexStringLower(Oid);

    [Fact]
    public void OnlyPublicationIncludesTheOidAndMediaAndNeitherBodyRepeatsTheTicket()
    {
        string media = $@"C:\库\.git\lfs\objects\{ObjectName[..2]}\{ObjectName[2..4]}\{ObjectName}";
        var record = new byte[104];
        WriteInt64LittleEndian(record.AsSpan(24), Size);
        Oid.CopyTo(record, 48);
        WriteIdentity(record.AsSpan(80), new(123, UInt128.MaxValue - 42));
        foreach (var ticket in new[] { Guid.Empty, Guid.NewGuid() })
        {
            ticket.TryWriteBytes(record.AsSpan(32));
            byte[] expected = ticket == default
                ? [.. record[..32], .. "源.bin"u8]
                : [.. record[..32], .. Oid, .. record[80..], .. "源.bin\0"u8, .. Encoding.UTF8.GetBytes(media)];
            Assert.Equal(expected, LfsCleanCache.Encode(Name, record, ticket == default ? null : media));
            int minimum = ticket == default ? 33 : 91;
            var header = new CacheHeader((int)ServiceCommand.LfsClean, minimum - 1, Token: ticket);
            Assert.False(header.ValidRequest());
            Assert.True((header with { Length = minimum }).ValidRequest());
            Assert.True((header with { Length = CacheProtocol.RequestLimit }).ValidRequest());
            Assert.False((header with { Length = CacheProtocol.RequestLimit + 1 }).ValidRequest());
            Assert.False((header with { Length = expected.Length, Extra = 1 }).ValidRequest());
        }
        var lookup = new CacheHeader((int)ServiceCommand.LfsLookup, 33);
        Assert.True(lookup.ValidRequest());
        Assert.True((lookup with { Length = CacheProtocol.RequestLimit }).ValidRequest());
        Assert.False((lookup with { Length = 32 }).ValidRequest());
        Assert.False((lookup with { Length = CacheProtocol.RequestLimit + 1 }).ValidRequest());
        Assert.False((lookup with { Length = 65, Token = Guid.NewGuid() }).ValidRequest());
        Assert.False((lookup with { Extra = 1 }).ValidRequest());
    }

    [Fact]
    public void LookupOnlyReadsCanUsePublishedDigestsWithoutTakingOrFillingTickets()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var source = new Source();
        Assert.Null(source.Exchange(allowFill: false));
        var ticket = source.Miss();
        Assert.Null(source.Exchange(pid: 12, allowFill: false));
        Assert.Null(source.Exchange(ticket, allowFill: false));
        Assert.Empty(source.Exchange(ticket)!);
        Assert.Equal(source.Hit, source.Exchange(pid: 12, allowFill: false));
    }

    [Fact]
    public void AOneUseTicketBindsThePublisherPathIdentityAndLength()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var source = new Source();
        var ticket = source.Miss();
        Assert.Null(source.Exchange());
        Assert.Null(source.Exchange(Guid.NewGuid()));
        Assert.Null(source.Exchange(ticket, pid: 12));
        Assert.Null(source.Exchange(ticket, name: "other.bin"));
        Assert.Null(source.Exchange(ticket, file: source.Id.Id ^ ((UInt128)1 << 96)));
        Assert.Null(source.Exchange(ticket, length: Size + 1));
        Assert.Empty(source.Exchange(ticket)!);
        Assert.Null(source.Exchange(ticket));
        Assert.Equal(source.Hit, source.Exchange(pid: 12));
        source.Cache.Clear();
        var next = source.Miss();
        source.Cache.Clear();
        Assert.Null(source.Exchange(next));
        var abandoned = source.Miss();
        var replacement = new Guid(source.Exchange(pid: 12)!);
        Assert.NotEqual(Guid.Empty, replacement);
        Assert.NotEqual(abandoned, replacement);
        Assert.Null(source.Exchange(abandoned));
        Assert.Empty(source.Exchange(replacement, pid: 12)!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ACachedDigestDoesNotBlockOverwriteByRename(bool media)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var source = new Source();
        Assert.Empty(source.Exchange(source.Miss())!);
        string path = media ? source.Media : source.Path;
        string replacement = path + ".new";
        var id = CreateFile(replacement);
        File.Move(replacement, path, overwrite: true);
        Assert.Equal(id, FileIdentity.At(path));
        Assert.Null(source.Exchange(allowFill: false));
        if (media) Assert.Empty(source.Exchange(source.Miss(), mediaId: id)!);
        else
        {
            Assert.Null(source.Exchange());
            Assert.NotEqual(Guid.Empty, new Guid(source.Exchange(file: id.Id)!));
        }
    }

    [Fact]
    public void AStillOpenFileCannotValidateAReplacementAtTheOriginalPath()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var source = new Source();
        Assert.Empty(source.Exchange(source.Miss())!);
        File.Move(source.Path, source.Path + ".old");
        using (var file = File.Create(source.Path)) file.SetLength(Size);
        Assert.Null(source.Exchange());
        var replacement = FileIdentity.At(source.Path)!.Value;
        Assert.NotEqual(source.Id, replacement);
        Assert.NotEqual(Guid.Empty, new Guid(source.Exchange(file: replacement.Id)!));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void SameLengthWritesWithRestoredMtimeInvalidatePendingAndPublishedReads(bool published, bool media)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var source = new Source();
        string path = media ? source.Media : source.Path;
        var mtime = File.GetLastWriteTimeUtc(path);
        var ticket = source.Miss();
        if (published) Assert.Empty(source.Exchange(ticket)!);
        using (var writer = File.OpenWrite(path)) writer.WriteByte(1);
        File.SetLastWriteTimeUtc(path, mtime);
        Assert.Equal(media ? source.MediaId : source.Id, FileIdentity.At(path));
        Assert.Equal(mtime, File.GetLastWriteTimeUtc(path));
        if (!published) Assert.Null(source.Exchange(ticket));
        else Assert.Null(source.Exchange(allowFill: false));
        Assert.NotEqual(ticket, source.Miss());
    }

    [Fact]
    public void SharedMediaSurvivesOneSourceChangingButDeletionInvalidatesTheOther()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var source = new Source();
        const string other = "other.bin";
        var id = CreateFile(Path.Combine(Path.GetDirectoryName(source.Path)!, other));
        Assert.Empty(source.Exchange(source.Miss())!);
        var ticket = source.Miss(other, id.Id);
        Assert.Empty(source.Exchange(ticket, name: other, file: id.Id)!);
        Assert.Equal(source.Hit, source.Exchange(allowFill: false));
        using (var writer = File.OpenWrite(source.Path)) writer.WriteByte(1);
        Assert.Null(source.Exchange(allowFill: false));
        Assert.Equal(source.Hit, source.Exchange(name: other, file: id.Id, allowFill: false));
        File.Delete(source.Media);
        Assert.Null(source.Exchange(name: other, file: id.Id, allowFill: false));
        Assert.NotEqual(ticket, source.Miss(other, id.Id));
    }

    [Fact]
    public void PublicationRequiresTheMatchingMediaIdentityLengthAndObjectPath()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var source = new Source();
        void Reject(FileIdentity id, string? path = null)
        {
            source.Cache.Clear();
            Assert.Null(source.Exchange(source.Miss(), mediaId: id, mediaPath: path));
            Assert.Null(source.Exchange(allowFill: false));
        }

        Reject(source.MediaId with { Volume = source.MediaId.Volume ^ 1 });
        Reject(source.MediaId with { Id = source.MediaId.Id ^ ((UInt128)1 << 96) });
        string wrongName = source.ObjectPath(ObjectName[..^1] + "0");
        Reject(CreateFile(wrongName), wrongName);
        string wrongShard = source.ObjectPath(ObjectName, "00");
        Reject(CreateFile(wrongShard), wrongShard);
        using (var writer = File.OpenWrite(source.Media)) writer.SetLength(Size - 1);
        Reject(source.MediaId);
    }

    [Fact]
    public void LookupRequiresAnOrdinaryPathAndVerifiedFileMetadata()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var source = new Source();
        foreach (var path in new[] { "", "./" + Name, ".git/../" + Name, Name + "\0suffix", source.Path })
            Assert.Null(source.Exchange(name: path));
        Assert.Null(source.Exchange(pid: 0));
        Assert.Null(source.Exchange(file: source.Id.Id ^ 1));
        Assert.Null(source.Exchange(length: Size + 1));
        Assert.Null(source.Exchange(volume: source.Id.Volume ^ 1));
        using (var writer = File.OpenWrite(source.Path)) writer.SetLength(Size - 1);
        Assert.Null(source.Exchange(length: Size - 1));
    }

    [Fact]
    public void VerificationThrottlesFailuresThenKeepsTheFirstSuccess()
    {
        int attempts = 0;
        var verification = new Service.LfsVerification(() => (++attempts) switch
        {
            1 => throw new IOException(),
            2 => throw new UnauthorizedAccessException(),
            3 => false,
            _ => true
        });
        for (int attempt = 0; attempt < 3; attempt++)
        {
            Assert.False(verification.Check(attempt * 2000));
            Assert.False(verification.Check(attempt * 2000 + 1999));
            Assert.Equal(attempt + 1, attempts);
        }
        Assert.True(verification.Check(6000));
        Assert.True(verification.Check(long.MaxValue));
        Assert.Equal(4, attempts);
    }

    [Fact]
    public async Task CancellationReleasesTheCallerWhileStartupIsStillBlocked()
    {
        using var deadline = new CancellationTokenSource();
        using var release = new ManualResetEventSlim();
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeout = TimeSpan.FromSeconds(5);
        try
        {
            var startup = Service.StartLfsAsync("root", deadline.Token, (root, token) =>
            {
                try
                {
                    Assert.Equal("root", root);
                    Assert.Equal(deadline.Token, token);
                    deadline.Cancel();
                    return release.Wait(timeout);
                }
                finally { finished.SetResult(); }
            });
            var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => startup.WaitAsync(timeout));
            Assert.Equal(deadline.Token, canceled.CancellationToken);
            Assert.False(finished.Task.IsCompleted);
        }
        finally
        {
            release.Set();
            await finished.Task.WaitAsync(timeout);
        }
    }

    private static FileIdentity CreateFile(string path)
    {
        using var file = File.Create(path);
        file.SetLength(Size);
        return FileIdentity.Read(file.SafeFileHandle);
    }

    private static void WriteIdentity(Span<byte> destination, FileIdentity id)
    {
        WriteUInt64LittleEndian(destination, id.Volume);
        WriteUInt128LittleEndian(destination[8..], id.Id);
    }

    private sealed class Source : IDisposable
    {
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("fastgit-clean-");
        internal readonly LfsCleanCache Cache = new();
        internal readonly string Path, Media;
        internal readonly FileIdentity Id, MediaId;
        internal readonly byte[] Hit = new byte[56];

        internal Source()
        {
            Path = System.IO.Path.Combine(root.FullName, Name);
            Id = CreateFile(Path);
            Media = ObjectPath(ObjectName);
            MediaId = CreateFile(Media);
            Oid.CopyTo(Hit, 0);
            WriteIdentity(Hit.AsSpan(32), MediaId);
        }

        internal string ObjectPath(string oid, string? shard = null)
        {
            var directory = root.CreateSubdirectory(System.IO.Path.Combine(
                ".git", "lfs", "objects", shard ?? oid[..2], oid[2..4]));
            return System.IO.Path.Combine(directory.FullName, oid);
        }

        internal Guid Miss(string name = Name, UInt128? file = null)
        {
            var result = Exchange(name: name, file: file);
            Assert.NotNull(result);
            var ticket = new Guid(result);
            Assert.NotEqual(Guid.Empty, ticket);
            return ticket;
        }

        internal byte[]? Exchange(Guid ticket = default, int pid = 11, string name = Name,
            UInt128? file = null, long length = Size, ulong? volume = null, bool allowFill = true,
            FileIdentity? mediaId = null, string? mediaPath = null)
        {
            var record = new byte[104];
            WriteIdentity(record, new(Id.Volume, file ?? Id.Id));
            WriteInt64LittleEndian(record.AsSpan(24), length);
            ticket.TryWriteBytes(record.AsSpan(32));
            Oid.CopyTo(record, 48);
            WriteIdentity(record.AsSpan(80), mediaId ?? MediaId);
            return Cache.Exchange(root.FullName, volume ?? Id.Volume, pid, ticket,
                LfsCleanCache.Encode(name, record, ticket == default ? null : mediaPath ?? Media), allowFill);
        }

        public void Dispose()
        {
            Cache.Clear();
            root.Delete(recursive: true);
        }
    }
}
