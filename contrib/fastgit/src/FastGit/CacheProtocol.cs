using System.Security.Cryptography;
using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace FastGit;

internal enum CacheKind { Tracked = 1, Directory, Seed, Lookup, Listings }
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
    // An allowlisted command number is diagnostic only, never a cache key.
    internal int Command { get; init; }
    // A parallel preload can offer its own post-watch stat records. This
    // nonce names the transfer only, never a cache key or a fill ticket.
    internal Guid Handoff { get; init; }
    // Set by the server from the connected pipe, never from request bytes.
    internal bool OtherSession { get; init; }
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
    // Null uses the local mapping. An empty remote offer permits only
    // read-only progress, even when the client supplied a handoff nonce.
    internal SessionTransfer? Transfer { get; init; }
    internal bool Sample => Job.Phase == ForegroundSamples.Phase.Recovery ||
        Hit && Job is { Id: > 0, Phase: ForegroundSamples.Phase.Bypass };
    // A negative reply never authorizes data reuse or a publication.
    internal static readonly CacheReply Rebuilding = new(default, false, false, [], [], CacheHeader.Rebuilding);
    internal static readonly CacheReply IndexOnly = new(default, false, false, [], [], CacheHeader.IndexOnly);
}

// Same layout as struct fastgit_fill in compat/win32/fastgit.h. Publish and
// foreground samples share it. No client clock or count can authorize reuse.
internal enum FillMode
{
    Serial = 1, Direct, FsCache, Cold, Restored, Partial, Scope, Untracked, Nested, Invalid
}

[Flags]
internal enum FillFlags
{
    Preloaded = 1, Prefetch = 2, Untracked = 4, NativeUntracked = 8,
    Prepare = 16, Walk = 32, Hooks = 64, Encode = 128, Verify = 256, Write = 512,
    PrefetchChanged = 1024, PrefetchError = 2048, PrefetchScoped = 4096,
    // A listing-only reply uses Reused/ReusedChecks for available pages
    // and page opens. Tracked helpers use ReusedChecks for omitted
    // direct checks or extra FSCache verifications, never for hits.
    Listings = 8192, ListingsChanged = 16384, ListingsScoped = 32768, ListingsRetry = 65536
}

[Flags]
internal enum FillQuery
{
    Present = 1, Listing = 2, Writable = 4, HasUntracked = 8, Ignored = 16,
    Matching = 32, Collapsed = 64, Prefix = 128, Exotic = 256, Exclude = 512,
    ICase = 1024, Glob = 2048, Literal = 4096, Killed = 8192
}

internal enum FillFallback
{
    Cold = 1, DirtyPath, DisplayFlags, Pathspec, Prefix, Borrowed, Untracked,
    Nested, Invalid, Rebuild, Unavailable, Unsafe, Unsupported
}

internal readonly record struct FillTiming(ulong ClientNs, ulong GitNs,
    FillMode Mode = default, FillFlags Flags = default, int PathspecItems = 0,
    int Checked = 0, int Reused = 0, int ReusedChecks = 0, int Prefetched = 0,
    int UntrackedCandidates = 0, int UntrackedHits = 0, int UntrackedNodes = 0,
    FillQuery Query = default, FillFallback Fallback = default,
    int VerifiedNodes = 0, int EncodedNodes = 0, ulong PrepareNs = 0,
    ulong VerifyNs = 0, ulong HooksNs = 0, ulong EncodeNs = 0, ulong WriteNs = 0,
    int PrefetchUnused = 0, int UntrackedCopied = 0, ulong PrefetchNs = 0,
    int PrefetchCandidates = 0, int PrefetchPlanned = 0, int PrefetchAttempted = 0,
    int PrefetchAccepted = 0, int PrefetchSkipped = 0, int PrefetchExpired = 0,
    int PrefetchCovered = 0, int PrefetchScopes = 0, int PrefetchInvalidated = 0,
    int ListingsCovered = 0, int ListingsScopes = 0, int ListingsInvalidated = 0,
    int ListingsExpired = 0, int PrefetchStage = 0, int PrefetchRechecked = 0, int ListingsRechecked = 0)
{
    internal const int Size = 192;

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
        WriteInt32LittleEndian(bytes[56..], (int)Query);
        WriteInt32LittleEndian(bytes[60..], (int)Fallback);
        WriteInt32LittleEndian(bytes[64..], VerifiedNodes);
        WriteInt32LittleEndian(bytes[68..], EncodedNodes);
        WriteUInt64LittleEndian(bytes[72..], PrepareNs);
        WriteUInt64LittleEndian(bytes[80..], VerifyNs);
        WriteUInt64LittleEndian(bytes[88..], HooksNs);
        WriteUInt64LittleEndian(bytes[96..], EncodeNs);
        WriteUInt64LittleEndian(bytes[104..], WriteNs);
        WriteInt32LittleEndian(bytes[112..], PrefetchUnused);
        WriteInt32LittleEndian(bytes[116..], UntrackedCopied);
        WriteUInt64LittleEndian(bytes[120..], PrefetchNs);
        WriteInt32LittleEndian(bytes[128..], PrefetchCandidates);
        WriteInt32LittleEndian(bytes[132..], PrefetchPlanned);
        WriteInt32LittleEndian(bytes[136..], PrefetchAttempted);
        WriteInt32LittleEndian(bytes[140..], PrefetchAccepted);
        WriteInt32LittleEndian(bytes[144..], PrefetchSkipped);
        WriteInt32LittleEndian(bytes[148..], PrefetchExpired);
        WriteInt32LittleEndian(bytes[152..], PrefetchCovered);
        WriteInt32LittleEndian(bytes[156..], PrefetchScopes);
        WriteInt32LittleEndian(bytes[160..], PrefetchInvalidated);
        WriteInt32LittleEndian(bytes[164..], ListingsCovered);
        WriteInt32LittleEndian(bytes[168..], ListingsScopes);
        WriteInt32LittleEndian(bytes[172..], ListingsInvalidated);
        WriteInt32LittleEndian(bytes[176..], ListingsExpired);
        WriteInt32LittleEndian(bytes[180..], PrefetchStage);
        WriteInt32LittleEndian(bytes[184..], PrefetchRechecked);
        WriteInt32LittleEndian(bytes[188..], ListingsRechecked);
    }

    internal static FillTiming Read(ReadOnlySpan<byte> bytes) =>
        new(ReadUInt64LittleEndian(bytes), ReadUInt64LittleEndian(bytes[8..]),
            (FillMode)ReadInt32LittleEndian(bytes[16..]), (FillFlags)ReadInt32LittleEndian(bytes[20..]),
            ReadInt32LittleEndian(bytes[24..]), ReadInt32LittleEndian(bytes[28..]),
            ReadInt32LittleEndian(bytes[32..]), ReadInt32LittleEndian(bytes[36..]),
            ReadInt32LittleEndian(bytes[40..]), ReadInt32LittleEndian(bytes[44..]),
            ReadInt32LittleEndian(bytes[48..]), ReadInt32LittleEndian(bytes[52..]),
            (FillQuery)ReadInt32LittleEndian(bytes[56..]), (FillFallback)ReadInt32LittleEndian(bytes[60..]),
            ReadInt32LittleEndian(bytes[64..]), ReadInt32LittleEndian(bytes[68..]),
            ReadUInt64LittleEndian(bytes[72..]), ReadUInt64LittleEndian(bytes[80..]),
            ReadUInt64LittleEndian(bytes[88..]), ReadUInt64LittleEndian(bytes[96..]),
            ReadUInt64LittleEndian(bytes[104..]), ReadInt32LittleEndian(bytes[112..]),
            ReadInt32LittleEndian(bytes[116..]), ReadUInt64LittleEndian(bytes[120..]),
            ReadInt32LittleEndian(bytes[128..]), ReadInt32LittleEndian(bytes[132..]),
            ReadInt32LittleEndian(bytes[136..]), ReadInt32LittleEndian(bytes[140..]),
            ReadInt32LittleEndian(bytes[144..]), ReadInt32LittleEndian(bytes[148..]),
            ReadInt32LittleEndian(bytes[152..]), ReadInt32LittleEndian(bytes[156..]),
            ReadInt32LittleEndian(bytes[160..]), ReadInt32LittleEndian(bytes[164..]),
            ReadInt32LittleEndian(bytes[168..]), ReadInt32LittleEndian(bytes[172..]),
            ReadInt32LittleEndian(bytes[176..]), ReadInt32LittleEndian(bytes[180..]),
            ReadInt32LittleEndian(bytes[184..]), ReadInt32LittleEndian(bytes[188..]));
}

// No user command line crosses this pipe. Publish has two independently
// bounded binary sections. LfsClean uses the token to distinguish fills.
internal enum ServiceCommand
{
    Begin = 1, Publish, Writer, Start, Stop, Stats, Doctor, DoctorJson, Invalidate,
    LfsClean, LfsLookup, RebuildBegin, Rebuild, RebuildProgress, RebuildRead, TrackedRefresh,
    TrackedCheckpoint, ListingCheckpoint, RebuildStatus, Sample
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
        ServiceCommand.Begin or ServiceCommand.RebuildBegin or ServiceCommand.RebuildRead or ServiceCommand.Writer =>
            Token == default && Extra == 0 &&
            Length is > 0 and <= CacheProtocol.RequestLimit,
        ServiceCommand.RebuildStatus =>
            Token == default && Extra == 0 && (uint)Length <= CacheProtocol.RequestLimit,
        ServiceCommand.Sample => Token == default && Extra == 0 && Length == ForegroundSamples.SampleSize,
        ServiceCommand.RebuildProgress => Token != default && Extra == 0 &&
            Length is > 0 and <= CacheProtocol.ProgressLimit && Length % 20 == 0,
        ServiceCommand.TrackedCheckpoint => Token != default && Extra == 0 &&
            Length is > 0 and <= CacheProtocol.CheckpointLimit && Length % 20 == 0,
        ServiceCommand.ListingCheckpoint => Token != default && Extra == 0 &&
            Length is > sizeof(int) and <= CacheProtocol.ListingCheckpointLimit,
        ServiceCommand.TrackedRefresh =>
            Token != default && Length == 0 && Extra == 0,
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

    // A successful checkpoint carries either no data or a scheduling
    // bitmap for this exact index. Neither form grants a ticket or a hit.
    internal bool ValidProgressReply(int entries) =>
        this == default || this == new CacheHeader(0, CacheProtocol.HintBitmapSize(entries));

    internal bool ValidTrackedRefresh(int entries) =>
        Length > 0 && this == new CacheHeader(0, CacheProtocol.HintBitmapSize(entries), Hit: true);

    internal bool ValidReply(CacheRequest request, bool progress = false)
    {
        // A listing ticket can only submit complete, independently
        // observed pages. It never grants an exact directory view.
        if (request.Kind == CacheKind.Listings)
            return progress && Code == 0 && !Sample && Token != default &&
                (Hit ? Length is > 0 and <= CacheProtocol.DataLimit && (uint)Extra <= CacheProtocol.DirtyLimit :
                    Length == 0 && Extra == 0);
        // Only a separate progress probe can receive a read-only hit.
        // Every ordinary tracked hit retains its publication ticket.
        if (progress)
            return request.Kind == CacheKind.Tracked && Code == 0 && Token == default && Hit && Sample &&
                Extra == 0 && Length is > 0 and <= CacheProtocol.DataLimit &&
                Length == (request.Version.Entries + 7L) / 8;
        if (Code == Rebuilding)
            return (Extra == 0 || Extra == SessionTransfer.Size && request.Kind == CacheKind.Tracked &&
                request.Handoff != default) &&
                (Length == 0 || request.Kind == CacheKind.Tracked &&
                    Length == CacheProtocol.HintBitmapSize(request.Version.Entries)) &&
                this == new CacheHeader(Rebuilding, Length, Extra);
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
    internal const int ProgressLimit = 4 * 1024 * 1024;
    internal const int CheckpointLimit = 128 * 1024 * 20;
    internal const int ListingCheckpointLimit = 4 * 1024 * 1024;
    internal const int ExtraLimit = 4 * 1024 * 1024;
    internal const int DirtyLimit = 16 * 1024 * 1024;
    internal const int KeySize = SHA256.HashSizeInBytes;
    private const int HandoffOffset = 12;
    internal const int DirectoryPairSize = 2 * KeySize;
    internal const int PreloadedKeySize = KeySize + 16;
    internal const int PreloadedPairSize = DirectoryPairSize + 16;
    internal const int VersionSize = 88;
    private const int Prefix = sizeof(int) + VersionSize;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static int HintBitmapSize(int entries) =>
        entries > 0 && entries <= ExtraLimit * 8 ? (entries + 7) / 8 : 0;

    internal static bool ValidBitmap(ReadOnlySpan<byte> bitmap, int entries) =>
        entries > 0 && bitmap.Length == (entries + 7L) / 8 &&
        ((entries & 7) == 0 || (bitmap[^1] >> (entries & 7)) == 0);

    internal static bool ValidHintBitmap(ReadOnlySpan<byte> hints, int entries) =>
        hints.IsEmpty || hints.Length <= ExtraLimit && ValidBitmap(hints, entries);

    internal static bool ValidRecheck(CacheRequest request, ReadOnlySpan<byte> data,
        ForegroundSamples.Tag job, int pid, ulong volume) =>
        request.Kind == CacheKind.Tracked && request.Version.Id.Volume == volume &&
        job is { Id: > 0, Owner: > 0, Phase: ForegroundSamples.Phase.Trigger } && job.Owner == pid &&
        ValidHintBitmap(data, request.Version.Entries);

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
        // A running v3 daemon must still decode Begin before replying
        // Retire on a build mismatch. Use reserved stat bytes on the
        // wire only, never in the stat key or worker's rebuild plan.
        if (request.Kind == CacheKind.Tracked)
        {
            request.Handoff.TryWriteBytes(bytes.AsSpan(length - KeySize + HandoffOffset));
            bytes[^1] = (byte)request.Command;
        }
        return bytes;
    }

    // Reserved tracked byte 30 is meaningful only on a live reader's
    // Begin frame. Keep it out of initial reads, stat keys and rebuilds.
    internal static bool CanPrompt(ServiceCommand command, CacheRequest? request,
        Func<string, string?> environment) =>
        command == ServiceCommand.Begin &&
        request is { Kind: CacheKind.Tracked, Command: >= 1 and <= 5 } &&
        environment("CI") == null && environment("SSH_CONNECTION") == null &&
        environment("SSH_CLIENT") == null && environment("SSH_TTY") == null &&
        environment("GIT_TERMINAL_PROMPT")?.ToLowerInvariant() is null or "1" or "true" or "yes" or "on";

    internal static bool TakePrompt(ServiceCommand command, Span<byte> bytes)
    {
        if (bytes.Length < Prefix + KeySize || ReadInt32LittleEndian(bytes) != (int)CacheKind.Tracked ||
            bytes[^2] == 0) return false;
        if (command != ServiceCommand.Begin || bytes[^2] != 1 || bytes[^1] is < 1 or > 5)
            throw new InvalidDataException("invalid reader prompt flag.");
        bytes[^2] = 0;
        return true;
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
        if (kind == CacheKind.Tracked && request.Key.Length == KeySize)
        {
            var handoff = request.Key.AsSpan(HandoffOffset, 16);
            request = request with { Command = request.Key[^1], Handoff = new(handoff) };
            handoff.Clear();
            request.Key[^1] = 0;
        }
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
        if ((uint)request.Command > 9 || request.Handoff != default && request.Kind != CacheKind.Tracked ||
            !Absolute(request.Root) || !Absolute(request.GitDir) ||
            !Absolute(request.CommonDir) || !Absolute(request.IndexPath) ||
            version.HashLength is not (20 or 32) || version.Length < 0 ||
            version.Entries < -1 || (request.Kind switch
            {
                CacheKind.Tracked => version.Entries < 0 || key.Length != KeySize || key[^1] != 0 || key[^2] != 0 ||
                    key.AsSpan(HandoffOffset, 16).ContainsAnyExcept((byte)0),
                CacheKind.Directory => version.Entries < 0 ||
                    key.Length is not (KeySize or DirectoryPairSize) && request.PreloadToken == default,
                CacheKind.Seed or CacheKind.Listings => key.Length != 0 || version.Entries < 0,
                CacheKind.Lookup => version != version.Metadata || key.Length < 2 || key[0] > 3 ||
                    key.AsSpan(1).Contains((byte)0) || Utf8.GetCharCount(key.AsSpan(1)) == 0,
                _ => true
            }))
            throw new InvalidDataException("invalid cache request.");

        static bool Absolute(string path) =>
            Path.IsPathFullyQualified(path) && Path.GetFullPath(path) == path;
    }
}
