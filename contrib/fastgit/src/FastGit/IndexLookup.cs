using System.Buffers.Binary;
using System.ComponentModel;

namespace FastGit;

internal sealed partial class Repository
{
    // A probe must never construct an index, run a filter, renew a watch
    // or consume invalidations needed by the next foreground command.
    public Result? LookupIndex(string file, int hashLength, int stage, string path)
    {
        if (index == null || watch == null || !watch.HasCurrentBaseline ||
            file != layout.IndexPath || index.HashLength != hashLength ||
            layout.MonitorConfigured || layout.RefDependentConfig ||
            pending is { Index: true } or { Metadata: true } or { Lost: true } ||
            index.Extensions.Any(ext => ext.Signature is not
                ("TREE" or "UNTR" or "IEOT" or "EOIE")))
            return null;

        int first = 0, last = index.Entries.Length - 1;
        while (first <= last)
        {
            int middle = first + ((last - first) >> 1);
            ref readonly var entry = ref index.Entries[middle];
            int order = GitPath.Compare(entry.Path, path);
            if (order == 0) order = entry.Stage - stage;
            if (order < 0) first = middle + 1;
            else if (order > 0) last = middle - 1;
            else
            {
                byte[] data = new byte[sizeof(uint) + hashLength];
                BinaryPrimitives.WriteUInt32LittleEndian(data, entry.Mode);
                index.ObjectId(entry).CopyTo(data.AsSpan(sizeof(uint)));
                try
                {
                    var changes = DrainChanges();
                    pending = changes.Any ? changes : null;
                    if (changes.Index || changes.Metadata || changes.Lost ||
                        !watch.HasCurrentBaseline)
                        return null;
                }
                catch (Exception e) when (e is IOException or Win32Exception or
                    UnauthorizedAccessException or NotSupportedException)
                {
                    Reset();
                    return null;
                }
                hits++;
                return Result.Ok(data);
            }
        }
        return null;
    }
}
