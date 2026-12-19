using static System.Buffers.Binary.BinaryPrimitives;

namespace FastGit;

public sealed class LfsCleanCacheTests
{
    private const string Name = "源.bin";
    private const int Size = 1 << 20;
    private static readonly byte[] Oid = [1, .. new byte[30], 2];

    [Fact]
    public void OnlyPublicationIncludesTheOidAndNeitherBodyRepeatsTheTicket()
    {
        var record = new byte[80];
        WriteInt64LittleEndian(record.AsSpan(24), Size);
        Oid.CopyTo(record, 48);
        foreach (var ticket in new[] { Guid.Empty, Guid.NewGuid() })
        {
            ticket.TryWriteBytes(record.AsSpan(32));
            byte[] prefix = ticket == default ? record[..32] : [.. record[..32], .. Oid];
            byte[] expected = [.. prefix, .. "源.bin"u8];
            Assert.Equal(expected, LfsCleanCache.Encode(Name, record));
            var header = new CacheHeader((int)ServiceCommand.LfsClean, prefix.Length, Token: ticket);
            Assert.False(header.ValidRequest());
            Assert.True((header with { Length = prefix.Length + 1 }).ValidRequest());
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
        Assert.Equal(Oid, source.Exchange(pid: 12, allowFill: false));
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
        Assert.Equal(Oid, source.Exchange(pid: 12));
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

    [Fact]
    public void ACachedDigestDoesNotBlockOverwriteByRename()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var source = new Source();
        Assert.Empty(source.Exchange(source.Miss())!);
        string replacement = source.Path + ".new";
        using (var file = File.Create(replacement)) file.SetLength(Size);
        var id = FileIdentity.At(replacement)!.Value;
        File.Move(replacement, source.Path, overwrite: true);
        Assert.Equal(id, FileIdentity.At(source.Path));
        Assert.Null(source.Exchange());
        Assert.NotEqual(Guid.Empty, new Guid(source.Exchange(file: id.Id)!));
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
    [InlineData(false)]
    [InlineData(true)]
    public void SameLengthWritesWithRestoredMtimeInvalidatePendingAndPublishedReads(bool published)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var source = new Source();
        var mtime = File.GetLastWriteTimeUtc(source.Path);
        var ticket = source.Miss();
        if (published) Assert.Empty(source.Exchange(ticket)!);
        using (var writer = File.OpenWrite(source.Path)) writer.WriteByte(1);
        File.SetLastWriteTimeUtc(source.Path, mtime);
        Assert.Equal(source.Id, FileIdentity.At(source.Path));
        Assert.Equal(mtime, File.GetLastWriteTimeUtc(source.Path));
        if (!published) Assert.Null(source.Exchange(ticket));
        Assert.NotEqual(ticket, source.Miss());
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

    private sealed class Source : IDisposable
    {
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("fastgit-clean-");
        internal readonly LfsCleanCache Cache = new();
        internal readonly string Path;
        internal readonly FileIdentity Id;

        internal Source()
        {
            Path = System.IO.Path.Combine(root.FullName, Name);
            using (var file = File.Create(Path)) file.SetLength(Size);
            Id = FileIdentity.At(Path)!.Value;
        }

        internal Guid Miss()
        {
            var result = Exchange();
            Assert.NotNull(result);
            var ticket = new Guid(result);
            Assert.NotEqual(Guid.Empty, ticket);
            return ticket;
        }

        internal byte[]? Exchange(Guid ticket = default, int pid = 11, string name = Name,
            UInt128? file = null, long length = Size, ulong? volume = null, bool allowFill = true)
        {
            var record = new byte[80];
            WriteUInt64LittleEndian(record, Id.Volume);
            WriteUInt128LittleEndian(record.AsSpan(8), file ?? Id.Id);
            WriteInt64LittleEndian(record.AsSpan(24), length);
            ticket.TryWriteBytes(record.AsSpan(32));
            Oid.CopyTo(record, 48);
            return Cache.Exchange(root.FullName, volume ?? Id.Volume, pid, ticket,
                LfsCleanCache.Encode(name, record), allowFill);
        }

        public void Dispose()
        {
            Cache.Clear();
            root.Delete(recursive: true);
        }
    }
}
