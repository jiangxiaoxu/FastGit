using System.ComponentModel;
using System.Runtime.CompilerServices;
using static FastGit.JournalFence;

namespace FastGit;

// ReFS can report the final close of a replaced index long after the
// next Git reader has accepted its successor. A complete unlink history
// must place the single-link file at the index name before it was lost.
internal sealed class IndexUnlinks(FileIdentity directory)
{
    private readonly record struct Sample(Watermark Before, long After);
    private readonly Dictionary<UInt128, Sample> loaded = [];
    private Watermark swept;
    internal FileIdentity Directory => directory;

    internal void Remember(FileIdentity file, Watermark stamp, Watermark after)
    {
        if (file.Volume != directory.Volume || file.Id == 0 || file == directory ||
            !after.Covers(stamp)) return;
        // A pending close can outlive the replay window. Sweep stale
        // observations in batches as the journal's oldest USN advances.
        if (swept.Journal != stamp.Journal || stamp.First - swept.First >= ReadBudget.MaxHistoryBytes)
        {
            foreach (var (id, seen) in loaded)
                if (!stamp.Covers(seen.Before)) loaded.Remove(id);
            swept = stamp;
        }
        if (loaded.Count == loaded.Capacity &&
            !ReadBudget.CanGrow((long)loaded.Count * 2 * Unsafe.SizeOf<(UInt128, Sample)>()) &&
            !loaded.ContainsKey(file.Id)) return;
        loaded[file.Id] = new(stamp, after.Next);
    }

    internal bool Matches(FileIdentity current, UInt128 previous, long placed,
        long unlink, long terminal, Watermark end) =>
        current.Volume == directory.Volume && current.Id != 0 && current != directory &&
        current.Id != previous && loaded.TryGetValue(previous, out var seen) &&
        end.Covers(seen.Before) && end.First <= placed && placed < seen.Before.Next &&
        seen.After <= unlink && unlink < terminal && terminal < end.Next;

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
    private IndexObservations? indexObservations;
    private IndexHints? indexHints;

    internal void RecordIndex(FileIdentity file)
    {
        // The original creation-based proof binds placement to the
        // pre-open mark. The live proof also takes a post-inspection mark.
        if (_layout == null || _cursor is not { } start ||
            Query(_volume) is not { } mark || !mark.Covers(start) ||
            FileIdentity.At(_layout.GitDir) is not { } parent ||
            parent.Volume != file.Volume || IndexUnlinks.SingleFile(_layout.IndexPath) != file ||
            FileIdentity.At(Path.GetDirectoryName(_layout.IndexPath)!) != parent)
            return;
        if (indexUnlinks?.Directory != parent) indexUnlinks = new(parent);
        // Git already bound this exact version before the first mark.
        indexUnlinks.Remember(file, mark, mark);
        indexObservations ??= new(parent.Volume, start);
        indexHints ??= IndexHints.Open(parent.Volume, start.Journal);
        indexHints?.Publish(parent.Id, file.Id);
        SampleIndexes(mark, new(TimeProvider.System), file);
    }

    // Reopen the corresponding default index name under the actual
    // directory handle. Verify both IDs locally before keeping anything.
    private FileIdentity? IndexIn(FileIdentity directory, bool metadataOnly)
    {
        if (_layout == null) return null;
        using var folder = OpenById(directory.Id, true);
        Span<char> path = stackalloc char[4096];
        int length = ReadPath(folder, path);
        if (length < 7 || !path[..length].StartsWith(_root.AsSpan(0, 6),
            StringComparison.OrdinalIgnoreCase) ||
            metadataOnly && !MetadataLocation(_root, path[..length].TrimEnd('\\'))) return null;
        string location = path[..length].ToString();
        return FileIdentity.At(location) == directory
            ? IndexUnlinks.SingleFile(Path.Combine(location, Path.GetFileName(_layout.IndexPath)))
            : null;
    }

    private void SampleIndexes(Watermark mark, ReadBudget budget, FileIdentity? loaded = null)
    {
        if (indexObservations is not { } observed || indexUnlinks is not { } own) return;
        bool refresh = observed.Refresh;
        List<(FileIdentity Directory, FileIdentity Index)>? peers = null;
        if ((refresh || indexHints?.Changed == true) && budget.CanSampleIndex)
        {
            observed.Refreshed();
            if (loaded == null && refresh && FileIdentity.At(_layout!.GitDir) == own.Directory)
                loaded = IndexIn(own.Directory, metadataOnly: false);
            HashSet<UInt128>? visited = null;
            indexHints?.Sample(refresh, (parent, child) =>
            {
                if (!budget.CanSampleIndex) return false;
                if (parent == own.Directory.Id || !(visited ??= []).Add(parent)) return true;
                var directory = new FileIdentity(own.Directory.Volume, parent);
                if (IndexIn(directory, metadataOnly: false) is { } index && index.Id == child)
                    (peers ??= []).Add((directory, index));
                return true;
            });
        }
        // A link may have been removed just before we counted names.
        // Require the actual loss to follow the single-name sample. Any
        // racing event for that ID is a veto in the next active drain.
        if (loaded == null && peers == null ||
            Query(_volume) is not { } after || !after.Covers(mark)) return;
        if (loaded != null) observed.Remember(own.Directory, loaded.Value, after);
        if (peers != null)
            foreach (var (directory, index) in peers) observed.Remember(directory, index, after);
    }
}
