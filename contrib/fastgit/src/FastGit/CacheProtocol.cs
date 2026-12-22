using System.Security.Cryptography;
using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace FastGit;

internal enum CacheKind { Tracked = 1, Directory, Seed, Lookup }
internal readonly record struct IndexVersion(FileIdentity Id, long ChangeTime,
    long LastWrite, long Length, int Entries, int HashLength,
    UInt128 DigestLow = default, UInt128 DigestHigh = default)
{
    internal IndexVersion Metadata => this with { Entries = -1, DigestLow = 0, DigestHigh = 0 };

    internal IndexVersion WithData(GitIndex index)
    {
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(index.Data, digest);
        return this with
        {
            Entries = index.Entries.Length,
            DigestLow = ReadUInt128LittleEndian(digest),
            DigestHigh = ReadUInt128LittleEndian(digest[16..])
        };
    }
}
internal sealed record CacheRequest(string Root, string GitDir, string CommonDir,
    string IndexPath, IndexVersion Version, CacheKind Kind, byte[] Key)
{
    // A status can present its previous tracked ticket after the walk
    // keys. The ticket lives for one handoff and never identifies a view.
    internal bool DirectoryPair => Kind == CacheKind.Directory &&
        Key.Length is CacheProtocol.DirectoryPairSize or CacheProtocol.PreloadedPairSize;
    internal Guid PreloadToken => Kind == CacheKind.Directory &&
        Key.Length is CacheProtocol.PreloadedKeySize or CacheProtocol.PreloadedPairSize
        ? new Guid(Key.AsSpan(^16)) : default;
}
internal sealed record CacheReply(Guid Token, bool Hit, bool Refs, byte[] Data,
    byte[] Dirty, int Code = 0, ForegroundSamples.Tag Job = default)
{
    internal bool Sample => Job.Phase == ForegroundSamples.Phase.Recovery;
    // A negative reply never authorizes data reuse or a publication.
    internal static readonly CacheReply Rebuilding = new(default, false, false, [], [], CacheHeader.Rebuilding);
    internal static readonly CacheReply IndexOnly = new(default, false, false, [], [], CacheHeader.IndexOnly);
}

// Same layout as struct fastgit_fill in compat/win32/fastgit.h. Only
// Publish sends this prefix. No client clock or count can authorize reuse.
internal enum FillMode
{
    Serial = 1, Direct, FsCache, Cold, Restored, Partial, Scope, Untracked, Nested, Invalid
}

[Flags]
internal enum FillFlags { Preloaded = 1, Prefetch = 2, Untracked = 4, NativeUntracked = 8 }

internal readonly record struct FillTiming(ulong ClientNs, ulong GitNs,
    FillMode Mode = default, FillFlags Flags = default, int PathspecItems = 0,
    int Checked = 0, int Reused = 0, int ReusedChecks = 0, int Prefetched = 0,
    int UntrackedCandidates = 0, int UntrackedHits = 0, int UntrackedNodes = 0)
{
    internal const int Size = 56;

    internal void Write(Span<byte> bytes)
    {
        WriteUInt64LittleEndian(bytes, ClientNs);
        WriteUInt64LittleEndian(bytes[8..], GitNs);
        WriteInt32LittleEndian(bytes[16..], (int)Mode);
        WriteInt32LittleEndian(bytes[20..], (int)Flags);
        WriteInt32LittleEndian(bytes[24..], PathspecItems);
        WriteInt32LittleEndian(bytes[28..], Checked);
        WriteInt32LittleEndian(bytes[32..], Reused);
        WriteInt32LittleEndian(bytes[36..], ReusedChecks);
        WriteInt32LittleEndian(bytes[40..], Prefetched);
        WriteInt32LittleEndian(bytes[44..], UntrackedCandidates);
        WriteInt32LittleEndian(bytes[48..], UntrackedHits);
        WriteInt32LittleEndian(bytes[52..], UntrackedNodes);
    }

    internal static FillTiming Read(ReadOnlySpan<byte> bytes) =>
        new(ReadUInt64LittleEndian(bytes), ReadUInt64LittleEndian(bytes[8..]),
            (FillMode)ReadInt32LittleEndian(bytes[16..]), (FillFlags)ReadInt32LittleEndian(bytes[20..]),
            ReadInt32LittleEndian(bytes[24..]), ReadInt32LittleEndian(bytes[28..]),
            ReadInt32LittleEndian(bytes[32..]), ReadInt32LittleEndian(bytes[36..]),
            ReadInt32LittleEndian(bytes[40..]), ReadInt32LittleEndian(bytes[44..]),
            ReadInt32LittleEndian(bytes[48..]), ReadInt32LittleEndian(bytes[52..]));
}

// No user command line crosses this pipe. Publish has two independently
// bounded binary sections. LfsClean uses the token to distinguish fills.
internal enum ServiceCommand
{
    Begin = 1, Publish, Writer, Start, Stop, Stats, Doctor, DoctorJson, Invalidate,
    LfsClean, LfsLookup, RebuildBegin, Rebuild
}

internal readonly record struct CacheHeader(int Code, int Length = 0,
    int Extra = 0, Guid Token = default, bool Hit = false, bool Refs = false, bool Sample = false)
{
    internal const int Size = 32;
    internal const int BuildSize = 32;
    internal const int Rebuilding = -5;
    internal const int IndexOnly = -6;
    internal bool Tagged => Code == Rebuilding || Sample;

    internal void Write(Span<byte> bytes)
    {
        WriteInt32LittleEndian(bytes, Code);
        WriteInt32LittleEndian(bytes[4..], Length);
        WriteInt32LittleEndian(bytes[8..], Extra);
        WriteInt32LittleEndian(bytes[12..], (Hit ? 1 : 0) | (Refs ? 2 : 0) | (Sample ? 4 : 0));
        Token.TryWriteBytes(bytes[16..]);
    }

    internal static CacheHeader Read(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < Size || ReadUInt32LittleEndian(bytes[12..]) is > 7 or 4 or 6)
            throw new InvalidDataException("invalid cache header.");
        return new(ReadInt32LittleEndian(bytes), ReadInt32LittleEndian(bytes[4..]),
            ReadInt32LittleEndian(bytes[8..]), new Guid(bytes[16..Size]),
            (bytes[12] & 1) != 0, (bytes[12] & 2) != 0, (bytes[12] & 4) != 0);
    }

    internal bool ValidRequest() => !Hit && !Refs && !Sample && ((ServiceCommand)Code switch
    {
        ServiceCommand.Begin or ServiceCommand.RebuildBegin or ServiceCommand.Writer =>
            Token == default && Extra == 0 &&
            Length is > 0 and <= CacheProtocol.RequestLimit,
        ServiceCommand.Publish => Token != default &&
            (uint)Length <= CacheProtocol.DataLimit && (uint)Extra <= CacheProtocol.ExtraLimit,
        ServiceCommand.LfsClean => Extra == 0 &&
            Length > (Token == default ? 32 : LfsCleanCache.PublishPrefix + 2) &&
            Length <= CacheProtocol.RequestLimit,
        ServiceCommand.LfsLookup => Token == default && Extra == 0 &&
            Length is > 32 and <= CacheProtocol.RequestLimit,
        ServiceCommand.Start or ServiceCommand.Stop or
            ServiceCommand.Stats or ServiceCommand.Doctor or ServiceCommand.DoctorJson or
            ServiceCommand.Invalidate or ServiceCommand.Rebuild => Length == 0 && Extra == 0 && Token == default,
        _ => false
    });

    internal bool ValidReply(CacheRequest request)
    {
        if (Code == Rebuilding) return this == new CacheHeader(Rebuilding);
        if (Code == IndexOnly) return request.Kind == CacheKind.Tracked && this == new CacheHeader(IndexOnly);
        if (Sample && (!Hit || request.Kind is not (CacheKind.Tracked or CacheKind.Directory))) return false;
        if (Code != 0 || (uint)Length > CacheProtocol.DataLimit ||
            (uint)Extra > CacheProtocol.DirtyLimit || !Hit && (Length != 0 || Extra != 0))
            return false;
        return request.Kind switch
        {
            CacheKind.Tracked => Token != default && Extra == 0 &&
                (!Hit || Length == (request.Version.Entries + 7L) / 8),
            // A compatible view belongs to the writable walk. A read-only
            // caller may borrow a complete hit but cannot publish to it.
            CacheKind.Directory => Token != default ||
                request.DirectoryPair && Hit && Length > 0 && Extra == 0,
            CacheKind.Seed => Token == default && Length == 0 && Extra == 0,
            CacheKind.Lookup => Hit && Token == default && Extra == 0 &&
                Length == sizeof(int) + request.Version.HashLength,
            _ => false
        };
    }
}

internal static class CacheProtocol
{
    internal const int RequestLimit = 256 * 1024;
    internal const int DataLimit = 64 * 1024 * 1024;
    internal const int ExtraLimit = 4 * 1024 * 1024;
    internal const int DirtyLimit = 16 * 1024 * 1024;
    internal const int KeySize = SHA256.HashSizeInBytes;
    internal const int DirectoryPairSize = 2 * KeySize;
    internal const int PreloadedKeySize = KeySize + 16;
    internal const int PreloadedPairSize = DirectoryPairSize + 16;
    internal const int VersionSize = 88;
    private const int Prefix = sizeof(int) + VersionSize;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    // The writer can outlive a change of .git. Preserve the exact spelling
    // it resolved before waiting for the lock or reading pathspecs.
    internal static byte[] EncodeWriter(string indexPath) => Utf8.GetBytes(indexPath);
    internal static string DecodeWriter(ReadOnlySpan<byte> data) => Utf8.GetString(data);

    // The index version has exactly the same layout at the Git/DLL
    // boundary. File IDs on ReFS require all 128 bits.
    internal static IndexVersion ReadVersion(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < VersionSize) throw new InvalidDataException("short index version.");
        return new(new(ReadUInt64LittleEndian(bytes), ReadUInt128LittleEndian(bytes[8..])),
            ReadInt64LittleEndian(bytes[24..]), ReadInt64LittleEndian(bytes[32..]),
            ReadInt64LittleEndian(bytes[40..]), ReadInt32LittleEndian(bytes[48..]),
            ReadInt32LittleEndian(bytes[52..]), ReadUInt128LittleEndian(bytes[56..]),
            ReadUInt128LittleEndian(bytes[72..]));
    }

    internal static byte[] Encode(CacheRequest request)
    {
        Validate(request);
        string paths = string.Join('\0', request.Root, request.GitDir,
            request.CommonDir, request.IndexPath, "");
        int length = checked(Prefix + Utf8.GetByteCount(paths) + request.Key.Length);
        if (length > RequestLimit) throw new InvalidDataException("cache request too large.");
        byte[] bytes = new byte[length];
        WriteInt32LittleEndian(bytes, (int)request.Kind);
        var version = request.Version;
        var data = bytes.AsSpan(sizeof(int));
        WriteUInt64LittleEndian(data, version.Id.Volume);
        WriteUInt128LittleEndian(data[8..], version.Id.Id);
        WriteInt64LittleEndian(data[24..], version.ChangeTime);
        WriteInt64LittleEndian(data[32..], version.LastWrite);
        WriteInt64LittleEndian(data[40..], version.Length);
        WriteInt32LittleEndian(data[48..], version.Entries);
        WriteInt32LittleEndian(data[52..], version.HashLength);
        WriteUInt128LittleEndian(data[56..], version.DigestLow);
        WriteUInt128LittleEndian(data[72..], version.DigestHigh);
        int count = Utf8.GetBytes(paths, bytes.AsSpan(Prefix));
        request.Key.CopyTo(bytes, Prefix + count);
        return bytes;
    }

    internal static CacheRequest Decode(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is < Prefix or > RequestLimit)
            throw new InvalidDataException("invalid cache request length.");
        var kind = (CacheKind)ReadInt32LittleEndian(bytes);
        var version = ReadVersion(bytes[sizeof(int)..]);
        bytes = bytes[Prefix..];
        var request = new CacheRequest(NextPath(ref bytes), NextPath(ref bytes),
            NextPath(ref bytes), NextPath(ref bytes), version, kind, bytes.ToArray());
        Validate(request);
        return request;

        static string NextPath(ref ReadOnlySpan<byte> remaining)
        {
            int end = remaining.IndexOf((byte)0);
            if (end <= 0) throw new InvalidDataException("invalid cache path.");
            string path = Utf8.GetString(remaining[..end]);
            remaining = remaining[(end + 1)..];
            return path;
        }
    }

    private static void Validate(CacheRequest request)
    {
        var version = request.Version;
        var key = request.Key;
        if (!Absolute(request.Root) || !Absolute(request.GitDir) ||
            !Absolute(request.CommonDir) || !Absolute(request.IndexPath) ||
            version.HashLength is not (20 or 32) || version.Length < 0 ||
            version.Entries < -1 || (request.Kind switch
            {
                CacheKind.Tracked => version.Entries < 0 || key.Length != KeySize,
                CacheKind.Directory => version.Entries < 0 ||
                    key.Length is not (KeySize or DirectoryPairSize) && request.PreloadToken == default,
                CacheKind.Seed => key.Length != 0 || version.Entries < 0,
                CacheKind.Lookup => version != version.Metadata || key.Length < 2 || key[0] > 3 ||
                    key.AsSpan(1).Contains((byte)0) || Utf8.GetCharCount(key.AsSpan(1)) == 0,
                _ => true
            }))
            throw new InvalidDataException("invalid cache request.");

        static bool Absolute(string path) =>
            Path.IsPathFullyQualified(path) && Path.GetFullPath(path) == path;
    }
}
