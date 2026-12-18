using System.Text;

namespace FastGit;

internal sealed partial class Repository
{
    // Matching WRITER_HINT_BYTES in the native writer. A large index
    // can have thousands of entries that always require Git's attention.
    private const int WriterHintBytes = 4 * 1024 * 1024;
    private static int WriterHintLimit(int entries) =>
        Math.Max(4096, (int)((entries + 99L) / 100));

    internal static byte[] EncodeWriterHints(int entries, IEnumerable<string> paths)
    {
        int bytes = 0, limit = WriterHintLimit(entries);
        List<string> names = [];
        foreach (string path in paths)
        {
            bytes += Encoding.UTF8.GetByteCount(path) + 1;
            if (names.Count == limit || bytes > WriterHintBytes) return "/\0"u8.ToArray();
            names.Add(path);
        }
        if (bytes == 0) return [];
        byte[] data = new byte[bytes];
        int offset = 0;
        foreach (string name in names)
            offset += Encoding.UTF8.GetBytes(name, data.AsSpan(offset)) + 1;
        return data;
    }

    // Hints only add checks to the writer's native FSMonitor result. Any
    // doubt about the index or a missing independent baseline forces '/'.
    public Result? WriterHints()
    {
        if (watch == null || index == null) return null;
        writerChecks++;
        try
        {
            // Leave a burst that is too large for this short probe to
            // the background prefetch or the next foreground reader.
            int entries = index.Entries.Length;
            if (checkIndex || tracked is not { Count: > 0 } ||
                watch.QueuedPaths > WriterHintLimit(entries) * 2 ||
                !Drain(WatchRead.Writer) || !CurrentIndex(layout!)) return All();
            return Result.Ok(EncodeWriterHints(entries, tracked.UnverifiedPaths()));
        }
        catch (Exception e) when (Unavailable(e))
        {
            Reset("writer check unavailable");
            return All();
        }

        static Result All() => Result.Ok("/\0"u8.ToArray());
    }

    // A writer may also exit after publishing conflicts. Its notification
    // is only a wakeup. Read the actual index, never the writer's intent.
    public void Prefetch()
    {
        if (watch == null || index == null || layout == null) return;
        bool drained = false;
        try
        {
            drained = Drain(WatchRead.Prefetch);
            if (drained && ReadIndex(layout, null, out bool existing) && !existing)
                indexPrefetches++;
        }
        catch (Exception e) when (Unavailable(e))
        {
            if (!drained)
            {
                Reset("worktree prefetch unavailable");
                return;
            }
            // The next foreground reader must revalidate the actual file.
            checkIndex = true;
            fills.Clear();
        }
    }
}
