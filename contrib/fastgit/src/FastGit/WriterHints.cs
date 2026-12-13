using System.ComponentModel;
using System.Text;

namespace FastGit;

internal sealed partial class Repository
{
    private sealed record PreparedIndex(GitIndex Index, FileIdentity Identity,
        HashSet<string>? Delta);

    private Changes? pending;
    private PreparedIndex? prefetched;
    private GitIndex? spare;
    private long writerChecks, indexPrefetches;

    // Only add to the paths Git would check. Neither a missing event nor
    // an earlier clean result is proof that a writer may skip a file.
    public Result? WriterHints()
    {
        if (watch == null || (index == null && exact.Count == 0))
            return null;
        writerChecks++;
        try
        {
            pending = DrainChanges();
            if (pending.Lost || pending.Metadata)
                return Result.Ok("/\0"u8.ToArray());
            if (!layout.MonitorConfigured) return Result.Ok([]);
            // A formatted status has no machine-readable dirty list.
            // If an external writer replaced the index, no previous
            // worktree result can certify what the new index contains.
            if ((records.Count == 0 && exact.Count != 0) ||
                (pending.Index &&
                (prefetched?.Delta == null ||
                 FileIdentity.At(layout.IndexPath) != prefetched.Identity)))
                return Result.Ok("/\0"u8.ToArray());

            var observed = pending.Paths.Select(p => p.Path);
            if (prefetched?.Delta != null)
                observed = observed.Concat(prefetched.Delta);
            var dirty = records.Values.SelectMany(s => s.TrackedPaths(true));
            if (refresh != null)
                dirty = dirty.Concat(refresh.Dirty.Select(p => p.Key));
            var names = new HashSet<string>(StringComparer.Ordinal);
            int bytes = 0;
            foreach (string path in dirty.Concat(observed))
            {
                if (!names.Add(path)) continue;
                bytes += Encoding.UTF8.GetByteCount(path) + 1;
                if (names.Count > 512 || bytes > 16384)
                    return Result.Ok("/\0"u8.ToArray());
            }
            return Result.Ok(names.Count == 0 ? [] :
                Encoding.UTF8.GetBytes(string.Join('\0', names) + "\0"));
        }
        catch (Exception e) when (e is IOException or Win32Exception or
            UnauthorizedAccessException or NotSupportedException)
        {
            Reset();
            return null;
        }
    }

    // A successful builtin signals once, after hooks and publication.
    // Never start Git, filters or a directory scan on this idle path.
    public void Prefetch()
    {
        if (watch == null || index == null) return;
        try
        {
            pending = DrainChanges();
            if (!pending.Index || pending.Lost || pending.Metadata ||
                prefetched != null ||
                FileIdentity.At(layout.IndexPath) is not { } identity)
                return;
            var next = index.ReadChanged(layout.IndexPath,
                out var delta, spare);
            spare = null;
            prefetched = new PreparedIndex(next, identity, delta);
            indexPrefetches++;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or
            Win32Exception or UnauthorizedAccessException or
            NotSupportedException or ArgumentException or OverflowException)
        {
            // The foreground command already finished. A reader can
            // retry from the actual file, without replaying the writer.
            Reset();
        }
    }
}
