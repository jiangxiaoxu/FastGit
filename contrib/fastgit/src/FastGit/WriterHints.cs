using System.Text;

namespace FastGit;

internal sealed partial class Repository
{
    // Matches WRITER_HINT_BYTES in the native writer.
    private const int WriterHintBytes = 4 * 1024 * 1024;
    private enum HintScope { File, Parent, TopLevel }

    internal static byte[] EncodeWriterHints(IEnumerable<string> paths)
    {
        int bytes = 0;
        var scope = HintScope.File;
        List<string> names = [];
        foreach (string path in paths)
        {
            Add(path);
            while (bytes > WriterHintBytes)
            {
                // Git invalidates the entire subtree for a trailing slash.
                // Widen only when the complete list no longer fits.
                if (scope == HintScope.TopLevel) return "/\0"u8.ToArray();
                scope++;
                var previous = names;
                names = [];
                bytes = 0;
                foreach (string name in previous) Add(name);
            }
        }
        if (bytes == 0) return [];
        byte[] data = new byte[bytes];
        int offset = 0;
        foreach (string name in names)
            offset += Encoding.UTF8.GetBytes(name, data.AsSpan(offset)) + 1;
        return data;

        void Add(string name)
        {
            if (scope != HintScope.File)
            {
                // In Git order, each exact directory spelling occupies a
                // contiguous range. Keep root files and case aliases separate.
                if (names.Count > 0 && names[^1].EndsWith('/') &&
                    name.StartsWith(names[^1], StringComparison.Ordinal)) return;
                int slash = scope == HintScope.Parent ? name.LastIndexOf('/') : name.IndexOf('/');
                if (slash >= 0)
                {
                    name = name[..(slash + 1)];
                    while (names.Count > 0 && names[^1].StartsWith(name, StringComparison.Ordinal))
                    {
                        bytes -= Encoding.UTF8.GetByteCount(names[^1]) + 1;
                        names.RemoveAt(names.Count - 1);
                    }
                }
            }
            names.Add(name);
            bytes += Encoding.UTF8.GetByteCount(name) + 1;
        }
    }

    // Hints only add checks to the writer's native FSMonitor result. Any
    // doubt about the index or a missing independent baseline forces '/'.
    public Result? WriterHints(string indexPath, int pid)
    {
        if (rebuild?.Active == true || watch == null || index == null) return null;
        writerChecks++;
        // Decline a different index. The caller retains its full recheck
        // without waking this worktree's service for an unrelated write.
        if (layout == null || layout.IndexPath != indexPath) return null;
        try
        {
            if (checkIndex || tracked is not { Count: > 0 } ||
                !Drain(WatchRead.Writer, pid) || !CurrentIndex(layout)) return All();
            return Result.Ok(EncodeWriterHints(tracked.UnverifiedPaths()));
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
        if (rebuild?.Active == true || watch == null || index == null || layout == null) return;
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
