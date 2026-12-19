using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace FastGit;

// Each worktree service has one consumer. Keep the source and the exact
// media object observed through publication under continuous read oplocks.
internal sealed class LfsCleanCache : IDisposable
{
    internal const int RecordSize = 104, HitSize = 56, PublishPrefix = 32 + HitSize;
    private const int Capacity = 4096, LifetimeMs = 180_000;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Media> objects = new(StringComparer.Ordinal);
    private long sweepAt;
    internal bool HasEntries => entries.Count != 0;

    private sealed class Entry(FileIdentity id, long length, int pid, LfsReadLease lease)
    {
        internal readonly FileIdentity Id = id;
        internal readonly long Length = length;
        internal int Pid = pid;
        internal Guid Ticket = Guid.NewGuid();
        internal readonly LfsReadLease Lease = lease;
        internal readonly long Expires = Environment.TickCount64 + LifetimeMs;
        internal Media? Object;
    }

    // Several source paths can reference the same object. Retain its
    // observation only until the last such source is evicted.
    private sealed record Media(string Path, FileIdentity Id, long Length,
        byte[] Proof, LfsReadLease Lease)
    {
        internal int Users = 1;
        internal bool Valid => FileIdentity.At(Path) == Id && Lease.Valid;
    }

    // Native record = source FILE_ID_INFO, size, ticket, SHA-256 and
    // media FILE_ID_INFO. On the pipe the ticket lives in the header.
    internal static byte[] Encode(string relativePath, ReadOnlySpan<byte> record, string? mediaPath)
    {
        int prefix = mediaPath == null ? 32 : PublishPrefix;
        int end = prefix + Utf8.GetByteCount(relativePath);
        var body = new byte[end + (mediaPath == null ? 0 : 1 + Utf8.GetByteCount(mediaPath))];
        record[..32].CopyTo(body);
        if (mediaPath != null)
        {
            record[48..RecordSize].CopyTo(body.AsSpan(32));
            Utf8.GetBytes(mediaPath, body.AsSpan(end + 1));
        }
        Utf8.GetBytes(relativePath, body.AsSpan(prefix));
        return body;
    }

    private static FileIdentity Identity(ReadOnlySpan<byte> data) =>
        new(ReadUInt64LittleEndian(data), ReadUInt128LittleEndian(data[8..]));

    internal static bool ValidPath(string path) =>
        path.Length > 0 && !path.Contains('\0') && RepositoryLayout.OrdinaryPath(path);

    internal static bool ValidMedia(string path, ReadOnlySpan<byte> proof, ulong volume)
    {
        if (proof.Length != HitSize || path.Length < 3 || !char.IsAsciiLetter(path[0]) ||
            path[1] != ':' || !Path.IsPathFullyQualified(path) ||
            path.AsSpan(2).ContainsAny(':', '\0')) return false;
        var id = Identity(proof[32..]);
        if (id.Volume != volume || id.Id == 0) return false;
        ReadOnlySpan<char> oid = Convert.ToHexStringLower(proof[..32]);
        var directory = Path.GetDirectoryName(path.AsSpan());
        return Path.GetFileName(path.AsSpan()).SequenceEqual(oid) &&
            Path.GetFileName(directory).SequenceEqual(oid[2..4]) &&
            Path.GetFileName(Path.GetDirectoryName(directory)).SequenceEqual(oid[..2]);
    }

    private Media? Observe(string path, long length, ReadOnlySpan<byte> proof)
    {
        if (objects.TryGetValue(path, out var current) && current.Length == length &&
            proof.SequenceEqual(current.Proof) && current.Valid)
        {
            current.Users++;
            return current;
        }
        var id = Identity(proof[32..]);
        var lease = LfsReadLease.TryOpen(path, id, length);
        if (lease == null) return null;
        try
        {
            return objects[path] = new(path, id, length, proof.ToArray(), lease);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private void Remove(string path, Entry entry)
    {
        entries.Remove(path);
        entry.Lease.Dispose();
        if (entry.Object is not { } media || --media.Users != 0) return;
        // A replacement under the same name may already have a new lease.
        if (objects.TryGetValue(media.Path, out var current) && ReferenceEquals(current, media))
            objects.Remove(media.Path);
        media.Lease.Dispose();
    }

    // A miss returns a ticket, a hit returns the digest and media ID, and a
    // successful publication returns an empty acknowledgement.
    internal byte[]? Exchange(string root, ulong volume, int pid, Guid ticket,
        ReadOnlySpan<byte> data, bool allowFill)
    {
        if (!allowFill && ticket != default) return null;
        int prefix = ticket == default ? 32 : PublishPrefix;
        if (pid <= 0 || data.Length <= prefix || data.Length > CacheProtocol.RequestLimit)
            return null;
        var id = Identity(data);
        long length = ReadInt64LittleEndian(data[24..]);
        if (id.Volume != volume || id.Id == 0 || length < 1024 * 1024) return null;
        var names = data[prefix..];
        int end = ticket == default ? names.Length : names.IndexOf((byte)0);
        if (end <= 0) return null;
        string path;
        string? mediaPath = null;
        try
        {
            path = Utf8.GetString(names[..end]);
            if (ticket != default)
            {
                mediaPath = Utf8.GetString(names[(end + 1)..]);
                if (!ValidMedia(mediaPath, data[32..PublishPrefix], volume)) return null;
            }
        }
        catch (DecoderFallbackException) { return null; }
        if (!ValidPath(path)) return null;

        string full = Path.Join(root, path);
        if (entries.TryGetValue(path, out var entry))
        {
            if (ticket != default && (entry.Pid != pid || entry.Ticket != ticket ||
                entry.Object != null || entry.Id != id || entry.Length != length)) return null;
            // A writer can borrow a published digest but must not take
            // over an in-progress fill or open a new watch on a miss.
            if (!allowFill && (entry.Object == null || entry.Id != id || entry.Length != length))
                return null;
            // A POSIX replacement can leave the old handle and RH intact.
            if (entry.Id == id && entry.Length == length &&
                Environment.TickCount64 < entry.Expires && FileIdentity.At(full) == id &&
                entry.Lease.Valid && (entry.Object == null || entry.Object.Valid))
            {
                if (ticket == default)
                {
                    if (entry.Object != null || entry.Pid == pid) return entry.Object?.Proof;
                    // A filter can exit or time out before publishing.
                    // Transfer the fill without opening another handle
                    // or extending the original observation window.
                    entry.Pid = pid;
                    entry.Ticket = Guid.NewGuid();
                    return entry.Ticket.ToByteArray();
                }
                entry.Object = Observe(mediaPath!, length, data[32..PublishPrefix]);
                if (entry.Object != null) return [];
            }
            Remove(path, entry);
        }
        if (!allowFill || ticket != default || entries.Count >= Capacity) return null;
        var lease = LfsReadLease.TryOpen(full, id, length);
        if (lease == null) return null;
        try
        {
            entry = new(id, length, pid, lease);
            entries.Add(path, entry);
            return entry.Ticket.ToByteArray();
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    // Reuse the daemon health loop. No waiting thread or timer per file.
    internal void Sweep()
    {
        long now = Environment.TickCount64;
        if (entries.Count == 0 || now < sweepAt) return;
        sweepAt = now + 2000;
        foreach (var (path, entry) in entries)
            if (now >= entry.Expires || !entry.Lease.Valid || entry.Object?.Lease.Valid == false)
                Remove(path, entry);
    }

    internal void Clear()
    {
        foreach (var (path, entry) in entries) Remove(path, entry);
    }

    public void Dispose() => Clear();
}
