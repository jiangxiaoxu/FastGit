using System.ComponentModel;
using System.Runtime.CompilerServices;
using static FastGit.JournalFence;

namespace FastGit;

// ReFS can report the final close of a replaced index long after the
// next Git reader has accepted its successor. A complete unlink history
// must place the single-link file at the index name before it was lost.
internal sealed class IndexUnlinks(FileIdentity directory)
{
    private readonly Dictionary<UInt128, Watermark> loaded = [];
    private Watermark swept;
    internal FileIdentity Directory => directory;

    internal void Remember(FileIdentity file, Watermark stamp)
    {
        if (file.Volume != directory.Volume || file.Id == 0 || file == directory) return;
        // A pending close can outlive the replay window. Sweep stale
        // observations in batches as the journal's oldest USN advances.
        if (swept.Journal != stamp.Journal || stamp.First - swept.First >= ReadBudget.MaxHistoryBytes)
        {
            foreach (var (id, seen) in loaded)
                if (!stamp.Covers(seen)) loaded.Remove(id);
            swept = stamp;
        }
        if (loaded.Count == loaded.Capacity &&
            !ReadBudget.CanGrow((long)loaded.Count * 2 * Unsafe.SizeOf<(UInt128, Watermark)>()) &&
            !loaded.ContainsKey(file.Id)) return;
        loaded[file.Id] = stamp;
    }

    internal bool Matches(FileIdentity current, UInt128 previous, long placed,
        long unlink, long terminal, Watermark end) =>
        current.Volume == directory.Volume && current.Id != 0 && current != directory &&
        current.Id != previous && loaded.TryGetValue(previous, out var seen) &&
        end.Covers(seen) && end.First <= placed && placed < seen.Next &&
        seen.Next <= unlink && unlink < terminal && terminal < end.Next;

    internal static FileIdentity? SingleFile(string path)
    {
        using var file = FileIdentity.OpenLink(path);
        if (file.IsInvalid || FileIdentity.Inspect(file) != FileIdentity.Links.Single) return null;
        try { return FileIdentity.Read(file); }
        catch (Win32Exception) { return null; }
    }
}

internal sealed unsafe partial class JournalFence
{
    private IndexUnlinks? indexUnlinks;

    internal void RecordIndex(FileIdentity file)
    {
        // Sample the cursor before reopening the exact name. A later
        // rename, write or second link disqualifies this observation.
        if (_layout == null || _cursor is not { } start ||
            Query(_volume) is not { } mark || !mark.Covers(start) ||
            FileIdentity.At(_layout.GitDir) is not { } parent ||
            parent.Volume != file.Volume || IndexUnlinks.SingleFile(_layout.IndexPath) != file)
            return;
        if (indexUnlinks?.Directory != parent) indexUnlinks = new(parent);
        indexUnlinks.Remember(file, mark);
    }
}
