using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace FastGit;

// Each worktree service has one consumer. The client holds the source
// against writes while asking for a digest or cloning its private snapshot.
// Only an uninterrupted read oplock connects that snapshot to a later hit.
internal sealed class LfsCleanCache : IDisposable
{
    private const int Capacity = 4096, LifetimeMs = 180_000;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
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
        internal byte[]? Oid;
    }

    // Native record = FILE_ID_INFO, signed size, 16-byte ticket, raw
    // SHA-256. On the pipe the ticket lives in the existing header.
    internal static byte[] Encode(string relativePath, ReadOnlySpan<byte> record)
    {
        int prefix = new Guid(record[32..48]) == default ? 32 : 64;
        var body = new byte[prefix + Utf8.GetByteCount(relativePath)];
        record[..32].CopyTo(body);
        if (prefix == 64) record[48..80].CopyTo(body.AsSpan(32));
        Utf8.GetBytes(relativePath, body.AsSpan(prefix));
        return body;
    }

    internal static bool ValidPath(string path) =>
        path.Length > 0 && !path.Contains('\0') && RepositoryLayout.OrdinaryPath(path);

    // A miss returns a ticket, a hit returns the immutable digest, and a
    // successful publication returns an empty acknowledgement.
    internal byte[]? Exchange(string root, ulong volume, int pid, Guid ticket,
        ReadOnlySpan<byte> data, bool allowFill)
    {
        if (!allowFill && ticket != default) return null;
        int prefix = ticket == default ? 32 : 64;
        if (pid <= 0 || data.Length <= prefix || data.Length > CacheProtocol.RequestLimit)
            return null;
        FileIdentity id = new(ReadUInt64LittleEndian(data), ReadUInt128LittleEndian(data[8..]));
        long length = ReadInt64LittleEndian(data[24..]);
        if (id.Volume != volume || id.Id == 0 || length < 1024 * 1024) return null;
        string path;
        try { path = Utf8.GetString(data[prefix..]); }
        catch (DecoderFallbackException) { return null; }
        if (!ValidPath(path)) return null;

        string full = Path.Join(root, path);
        if (entries.TryGetValue(path, out var entry))
        {
            if (ticket != default && (entry.Pid != pid || entry.Ticket != ticket ||
                entry.Oid != null || entry.Id != id || entry.Length != length)) return null;
            // A writer can borrow a published digest but must not take
            // over an in-progress fill or open a new watch on a miss.
            if (!allowFill && (entry.Oid == null || entry.Id != id || entry.Length != length))
                return null;
            // A POSIX replacement can leave the old handle and RH intact.
            if (entry.Id == id && entry.Length == length &&
                Environment.TickCount64 < entry.Expires && FileIdentity.At(full) == id &&
                entry.Lease.Valid)
            {
                if (ticket == default)
                {
                    if (entry.Oid != null || entry.Pid == pid) return entry.Oid;
                    // A filter can exit or time out before publishing.
                    // Transfer the fill without opening another handle
                    // or extending the original observation window.
                    entry.Pid = pid;
                    entry.Ticket = Guid.NewGuid();
                    return entry.Ticket.ToByteArray();
                }
                entry.Oid = data[32..64].ToArray();
                return [];
            }
            entries.Remove(path);
            entry.Lease.Dispose();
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
            if (now >= entry.Expires || !entry.Lease.Valid)
            {
                entries.Remove(path);
                entry.Lease.Dispose();
            }
    }

    internal void Clear()
    {
        foreach (var entry in entries.Values) entry.Lease.Dispose();
        entries.Clear();
    }

    public void Dispose() => Clear();
}
