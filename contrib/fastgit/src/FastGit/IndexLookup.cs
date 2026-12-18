using System.Buffers.Binary;
using System.Text;

namespace FastGit;

internal sealed partial class Repository
{
    // Only an existing, unchanged snapshot can satisfy a single :path.
    // Git handles all misses, extension diagnostics and object access.
    private bool CanLookup(CacheRequest request) =>
        index != null && !checkIndex && request.Version == version.Metadata &&
        !index.Extensions.Any(ext => ext.Signature is not ("TREE" or "UNTR" or "IEOT" or "EOIE"));

    private CacheReply? LookupIndex(CacheRequest request)
    {
        // The drain after CanLookup can still invalidate that index.
        if (index == null || !CurrentIndex(layout!))
            return null;

        int stage = request.Key[0];
        string path = Encoding.UTF8.GetString(request.Key.AsSpan(1));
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
                byte[] data = new byte[sizeof(uint) + index.HashLength];
                BinaryPrimitives.WriteUInt32LittleEndian(data, entry.Mode);
                index.ObjectId(entry).CopyTo(data.AsSpan(sizeof(uint)));
                indexHits++;
                return new(default, true, false, data, []);
            }
        }
        return null;
    }
}
