using System.IO.MemoryMappedFiles;
using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace FastGit;

// A rule may acquire a second name after Git has read it. The link and
// every later write can be reported under that other name alone.
internal sealed class IgnoreInputs
{
    internal const int Capacity = 128 * 1024;
    private const int Limit = 4096;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private readonly Dictionary<string, (FileIdentity Id, long ChangeTime)> files =
        new(StringComparer.Ordinal);
    private readonly HashSet<UInt128> ids = [];
    private HashSet<UInt128>? touched;
    private ulong volume;
    private bool conflicting;

    internal void Clear()
    {
        files.Clear();
        ids.Clear();
        touched = null;
        conflicting = false;
    }

    internal bool Add(string path, (FileIdentity Id, long ChangeTime) version)
    {
        if (version.Id.Id == 0 || version.ChangeTime <= 0) return false;
        // A scoped read cannot replace the version used to produce the
        // rest of the view. Retry even if the file changes back again.
        if (files.TryGetValue(path, out var prior))
        {
            if (prior != version) conflicting = true;
            return prior == version;
        }
        if (files.Count >= Limit || ids.Count >= Limit) return false;
        if (files.Count == 0) volume = version.Id.Volume;
        else if (volume != version.Id.Volume) volume = 0;
        files.Add(path, version);
        ids.Add(version.Id.Id);
        return true;
    }

    internal bool Merge(IgnoreInputs other)
    {
        conflicting |= other.conflicting;
        foreach (var (path, version) in other.files)
            if (!Add(path, version)) return false;
        return true;
    }

    // The private mapping is initially zero. Only a completed traversal
    // writes the length. No filenames are added to stdout or stderr.
    internal bool Read(MemoryMappedFile map, string root)
    {
        using var view = map.CreateViewAccessor(0, Capacity, MemoryMappedFileAccess.Read);
        int length = view.ReadInt32(0);
        if (length is < 4 or > Capacity) return false;
        if (length == 4) return true;
        var bytes = new byte[length - 4];
        return view.ReadArray(4, bytes, 0, bytes.Length) == bytes.Length &&
            Read(bytes, root);
    }

    // fastgit_check_excludes writes FILE_ID_INFO, ChangeTime and the
    // NUL-terminated UTF-8 path. Entries need not be aligned.
    internal bool Read(ReadOnlySpan<byte> bytes, string root)
    {
        while (!bytes.IsEmpty)
        {
            if (bytes.Length < 34) return false;
            var id = new FileIdentity(ReadUInt64LittleEndian(bytes),
                ReadUInt128LittleEndian(bytes[8..]));
            long changed = ReadInt64LittleEndian(bytes[24..]);
            bytes = bytes[32..];
            int end = bytes.IndexOf((byte)0);
            if (end <= 0) return false;
            string path = Path.GetFullPath(Utf8.GetString(bytes[..end]), root);
            if (!Add(path, (id, changed))) return false;
            bytes = bytes[(end + 1)..];
        }
        return true;
    }

    internal void Observe(UInt128 id)
    {
        if (ids.Contains(id)) (touched ??= []).Add(id);
    }

    internal bool Matches(string root, ulong volume, JournalFence.FileWrite write)
    {
        string parent = Path.GetFullPath(write.Parent, root);
        string file = Path.Combine(parent, ".gitignore");
        return files.TryGetValue(file, out var version) &&
            version.Id == new FileIdentity(volume, write.Child) &&
            FileIdentity.At(parent) == new FileIdentity(volume, write.ParentId) &&
            FileIdentity.At(file) == version.Id;
    }

    internal bool Changed(string root, ulong? journalVolume, List<PathChange> paths)
    {
        var seen = touched;
        touched = null;
        if (conflicting) return true;
        if (files.Count == 0) return false;
        // An atomic save can notify the original name but only report
        // data writes to the replacement ID. The local relist will read it.
        foreach (var item in paths)
            if (Path.GetFileName(item.Path.AsSpan()).Equals(".gitignore",
                StringComparison.OrdinalIgnoreCase))
                files.Remove(Path.GetFullPath(item.Path, root));
        if (seen == null && volume != 0 && journalVolume == volume)
            return false;
        foreach (var (path, version) in files)
        {
            if (journalVolume == version.Id.Volume)
            {
                if (seen?.Contains(version.Id.Id) != true) continue;
            }
            else if (FileIdentity.VersionAt(path, requireSingleLink: true) == version)
                continue;

            // A local edit already makes Git relist the affected scope.
            // Forget that version even if the file has since disappeared.
            if (RepositoryLayout.WorktreeInput(root, path) is not { } relative ||
                !paths.Exists(item => item.Path == relative ||
                    item.Kind != ChangeKind.Modified &&
                    relative.StartsWith(item.Path + "/", StringComparison.Ordinal)))
                return true;
            files.Remove(path);
        }
        return false;
    }
}
