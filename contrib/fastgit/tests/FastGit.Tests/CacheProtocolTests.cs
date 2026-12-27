using System.Buffers.Binary;
using System.Text;

namespace FastGit;

public sealed class CacheProtocolTests
{
    private static readonly string Root = Path.GetFullPath("worktree-源");
    private static readonly string Common = Path.GetFullPath("main/.git");
    private static readonly string GitDir = Path.Combine(Common, "worktrees", "linked");
    private static readonly IndexVersion Version = new(
        new FileIdentity(0xfedcba9876543210, UInt128.MaxValue - 42),
        1234567890123456, 2234567890123456, 5L * 1024 * 1024 * 1024, 517244, 20,
        UInt128.MaxValue - 3, (UInt128)1 << 115);

    private static CacheRequest Request(CacheKind kind) => new(Root, GitDir,
        Common, Path.Combine(GitDir, "index"), kind == CacheKind.Lookup ? Version.Metadata : Version,
        kind, kind switch
        {
            CacheKind.Seed or CacheKind.Listings => [],
            CacheKind.Lookup => [0, .. "dir/工作树"u8],
            _ => [0xff, 0, .. new byte[30]]
        });

    [Fact]
    public void PreservesRawKeysAndLinkedPathsForBothObjectFormats()
    {
        foreach (var kind in Enum.GetValues<CacheKind>())
        foreach (int hash in new[] { 20, 32 })
        {
            var source = Request(kind) with
            {
                Version = Request(kind).Version with { HashLength = hash }
            };
            var bytes = CacheProtocol.Encode(source);
            var parsed = CacheProtocol.Decode(bytes);
            Assert.Equal(source.Key, parsed.Key);
            Assert.Equal(source with { Key = parsed.Key }, parsed);
            Assert.Equal(source.Version, CacheProtocol.ReadVersion(bytes.AsSpan(4, 88)));
            Assert.Equal(source.Version.Id.Volume, BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(4)));
            Assert.Equal(source.Version.Id.Id, BinaryPrimitives.ReadUInt128LittleEndian(bytes.AsSpan(12)));
            Assert.Equal(source.Version.ChangeTime, BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(28)));
            Assert.Equal(source.Version.LastWrite, BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(36)));
            Assert.Equal(source.Version.Length, BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(44)));
            Assert.Equal(source.Version.Entries, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(52)));
            Assert.Equal(hash, BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(56)));
            Assert.Equal(source.Version.DigestLow, BinaryPrimitives.ReadUInt128LittleEndian(bytes.AsSpan(60)));
            Assert.Equal(source.Version.DigestHigh, BinaryPrimitives.ReadUInt128LittleEndian(bytes.AsSpan(76)));
        }
    }

    [Fact]
    public void RejectsTruncatedOrInvalidRequestsBeforeOpeningARepository()
    {
        var request = Request(CacheKind.Tracked);
        var bytes = CacheProtocol.Encode(request);
        Assert.Throws<InvalidDataException>(() => CacheProtocol.Decode(bytes[..91]));
        Assert.Throws<InvalidDataException>(() => CacheProtocol.Decode(bytes[..93]));
        Assert.Throws<InvalidDataException>(() => CacheProtocol.Decode(bytes[..^1]));
        Assert.Throws<InvalidDataException>(() => CacheProtocol.ReadVersion(bytes[..87]));
        bytes[0] = 99;
        Assert.Throws<InvalidDataException>(() => CacheProtocol.Decode(bytes));
        bytes[0] = (byte)CacheKind.Directory;
        bytes[92] = 0xff;
        Assert.Throws<DecoderFallbackException>(() => CacheProtocol.Decode(bytes));

        Invalid(request with { IndexPath = ".git/index" });
        Invalid(request with { GitDir = Path.Combine(Root, "..", "other") });
        Invalid(request with { Version = Version with { HashLength = 16 } });
        Invalid(request with { Version = Version with { Entries = -1 } });
        Invalid(Request(CacheKind.Directory) with { Key = new byte[33] });
        Invalid(Request(CacheKind.Seed) with { Key = [1] });
        Invalid(Request(CacheKind.Listings) with { Version = Version.Metadata });
        Invalid(Request(CacheKind.Lookup) with { Key = [0] });
        Invalid(Request(CacheKind.Lookup) with { Key = [4, 65] });
        Invalid(Request(CacheKind.Lookup) with { Key = [1, 65, 0, 66] });
        Invalid(Request(CacheKind.Lookup) with { Version = Version with { Entries = -2 } });

        static void Invalid(CacheRequest bad) =>
            Assert.Throws<InvalidDataException>(() => CacheProtocol.Encode(bad));
    }

    [Fact]
    public void BoundsTheWholeControlBlockIndependentlyOfBinaryPublications()
    {
        var request = Request(CacheKind.Lookup);
        int size = CacheProtocol.Encode(request).Length - request.Key.Length;
        var key = new byte[CacheProtocol.RequestLimit - size];
        key.AsSpan(1).Fill((byte)'a');
        var valid = CacheProtocol.Encode(request with { Key = key });
        Assert.Equal(CacheProtocol.RequestLimit, valid.Length);
        Assert.Equal(key, CacheProtocol.Decode(valid).Key);
        Assert.Throws<InvalidDataException>(() =>
            CacheProtocol.Encode(request with { Key = [.. key, 65] }));
        Assert.Throws<InvalidDataException>(() => CacheProtocol.Decode([.. valid, 65]));
    }

    [Fact]
    public void HeadersCarryOpaqueTokensAndRejectUnknownFlags()
    {
        var original = new CacheHeader(0, 472, 18, Guid.NewGuid(), true, true);
        var bytes = new byte[CacheHeader.Size + CacheHeader.BuildSize];
        bytes.AsSpan(CacheHeader.Size).Fill(0xff);
        original.Write(bytes);
        Assert.Equal(original, CacheHeader.Read(bytes));
        Assert.All(bytes[CacheHeader.Size..], b => Assert.Equal(0xff, b));
        Assert.Throws<InvalidDataException>(() => CacheHeader.Read(bytes[..31]));
        bytes[15] = 1;
        Assert.Throws<InvalidDataException>(() => CacheHeader.Read(bytes));
    }

    [Fact]
    public void ValidatesRequestShapeBeforeAllocatingEitherSection()
    {
        var publish = new CacheHeader((int)ServiceCommand.Publish,
            CacheProtocol.DataLimit, CacheProtocol.ExtraLimit, Guid.NewGuid());
        Assert.True(publish.ValidRequest());
        Assert.False((publish with { Token = Guid.Empty }).ValidRequest());
        Assert.False((publish with { Length = -1 }).ValidRequest());
        Assert.False((publish with { Extra = -1 }).ValidRequest());
        Assert.False((publish with { Length = publish.Length + 1 }).ValidRequest());
        Assert.False((publish with { Extra = publish.Extra + 1 }).ValidRequest());
        var begin = new CacheHeader((int)ServiceCommand.Begin, CacheProtocol.RequestLimit);
        Assert.True(begin.ValidRequest());
        Assert.False((begin with { Length = 0 }).ValidRequest());
        Assert.False((begin with { Length = begin.Length + 1 }).ValidRequest());
        Assert.False((begin with { Extra = 1 }).ValidRequest());
        Assert.False((begin with { Token = publish.Token }).ValidRequest());
        Assert.False((begin with { Refs = true }).ValidRequest());
        Assert.False(new CacheHeader(-1).ValidRequest());
        var stop = new CacheHeader((int)ServiceCommand.Stop);
        Assert.True(stop.ValidRequest());
        Assert.False((stop with { Length = 1 }).ValidRequest());
        Assert.False((stop with { Token = publish.Token }).ValidRequest());
    }

    [Fact]
    public void WriterRequiresTheOriginalIndexPathInTheFirstFrame()
    {
        string path = Path.Combine(Root, "Index");
        byte[] bytes = CacheProtocol.EncodeWriter(path);
        var writer = new CacheHeader((int)ServiceCommand.Writer, bytes.Length);
        Assert.True(writer.ValidRequest());
        Assert.False((writer with { Length = 0 }).ValidRequest());
        Assert.False((writer with { Length = CacheProtocol.RequestLimit + 1 }).ValidRequest());
        Assert.False((writer with { Extra = 1 }).ValidRequest());
        Assert.False((writer with { Token = Guid.NewGuid() }).ValidRequest());
        Assert.Equal(path, CacheProtocol.DecodeWriter(bytes));
        Assert.Throws<DecoderFallbackException>(() => CacheProtocol.DecodeWriter([0xff]));
    }

    [Fact]
    public void TrackedHitsRequireOneBitPerEntryAndNoDirtySection()
    {
        var tracked = Request(CacheKind.Tracked);
        var miss = new CacheHeader(0, Token: Guid.NewGuid());
        Assert.True(miss.ValidReply(tracked));
        Assert.False(new CacheHeader(0).ValidReply(tracked));
        var hit = miss with { Hit = true, Length = 64656 };
        Assert.True(hit.ValidReply(tracked));
        Assert.False((hit with { Length = 64655 }).ValidReply(tracked));
        Assert.False((hit with { Extra = 1 }).ValidReply(tracked));
        Assert.False((hit with { Hit = false }).ValidReply(tracked));
        Assert.False((hit with { Code = -1 }).ValidReply(tracked));
    }

    [Fact]
    public void OnlyAPairedDirectoryQueryCanBorrowACompleteView()
    {
        var primary = Request(CacheKind.Directory);
        var pair = primary with { Key = [.. primary.Key, .. new byte[31], 1] };
        var bytes = CacheProtocol.Encode(pair);
        Assert.Equal(pair.Key, CacheProtocol.Decode(bytes).Key);
        Assert.Throws<InvalidDataException>(() => CacheProtocol.Decode(bytes[..^1]));
        Assert.Throws<InvalidDataException>(() => CacheProtocol.Decode([.. bytes, 0]));
        Assert.Throws<InvalidDataException>(() =>
            CacheProtocol.Encode(pair with { Kind = CacheKind.Tracked }));

        var borrowed = new CacheHeader(0, 24, Hit: true);
        Assert.True(borrowed.ValidReply(pair));
        Assert.False(borrowed.ValidReply(primary));
        Assert.False((borrowed with { Length = 0 }).ValidReply(pair));
        Assert.False((borrowed with { Extra = 1 }).ValidReply(pair));
        Assert.False(new CacheHeader(0).ValidReply(pair));
        Assert.True(new CacheHeader(0, Token: Guid.NewGuid()).ValidReply(pair));
        Assert.True((borrowed with { Token = Guid.NewGuid(), Extra = 1 }).ValidReply(pair));
    }

    [Fact]
    public void DirectoryRequestsCanCarryOnePreloadTicketAfterTheirKeys()
    {
        var directory = Request(CacheKind.Directory);
        var token = Guid.NewGuid();
        var borrowed = new CacheHeader(0, 24, Hit: true);
        foreach (bool paired in new[] { false, true })
        {
            byte[] keys = paired ? [.. directory.Key, .. directory.Key] : directory.Key;
            var plain = directory with { Key = keys };
            var request = plain with { Key = [.. keys, .. token.ToByteArray()] };
            var bytes = CacheProtocol.Encode(request);
            var parsed = CacheProtocol.Decode(bytes);
            Assert.Equal(request.Key, parsed.Key);
            Assert.Equal(token, parsed.PreloadToken);
            Assert.Equal(Guid.Empty, plain.PreloadToken);
            Assert.Equal(paired, parsed.DirectoryPair);
            Assert.Equal(paired, borrowed.ValidReply(parsed));
            Assert.True(new CacheHeader(0, Token: Guid.NewGuid()).ValidReply(parsed));
            Assert.Throws<InvalidDataException>(() => CacheProtocol.Decode(bytes[..^1]));
            Assert.Throws<InvalidDataException>(() => CacheProtocol.Decode([.. bytes, 0]));
            Assert.Throws<InvalidDataException>(() =>
                CacheProtocol.Encode(plain with { Key = [.. keys, .. new byte[16]] }));
            Assert.Throws<InvalidDataException>(() =>
                CacheProtocol.Encode(request with { Kind = CacheKind.Tracked }));
        }
        var lookup = Request(CacheKind.Lookup) with { Key = [0, .. Encoding.ASCII.GetBytes(new string('a', 47))] };
        Assert.Equal(Guid.Empty, lookup.PreloadToken);
    }

    [Fact]
    public void DirectoryAndIndexQueriesHaveDifferentReplyShapes()
    {
        var directory = Request(CacheKind.Directory);
        var hit = new CacheHeader(0, CacheProtocol.DataLimit,
            CacheProtocol.DirtyLimit, Guid.NewGuid(), true);
        Assert.True(hit.ValidReply(directory));
        Assert.False((hit with { Length = hit.Length + 1 }).ValidReply(directory));
        Assert.False((hit with { Extra = hit.Extra + 1 }).ValidReply(directory));
        Assert.False((hit with { Length = -1 }).ValidReply(directory));
        Assert.False((hit with { Extra = -1 }).ValidReply(directory));
        Assert.False((hit with { Token = Guid.Empty }).ValidReply(directory));

        var seed = Request(CacheKind.Seed);
        var lookup = Request(CacheKind.Lookup);
        Assert.True(new CacheHeader(0).ValidReply(seed));
        Assert.False(new CacheHeader(0, Token: Guid.NewGuid()).ValidReply(seed));
        var oid = new CacheHeader(0, 24, Hit: true);
        Assert.True(oid.ValidReply(lookup));
        Assert.False(oid.ValidReply(seed));
        Assert.False((oid with { Token = Guid.NewGuid() }).ValidReply(lookup));
        var sha256 = lookup with { Version = Version with { HashLength = 32 } };
        Assert.False(oid.ValidReply(sha256));
        Assert.True((oid with { Length = 36 }).ValidReply(sha256));
    }
}
