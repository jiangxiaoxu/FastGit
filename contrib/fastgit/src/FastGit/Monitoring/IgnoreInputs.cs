using System.Buffers;
using System.IO.MemoryMappedFiles;
using System.Security.Cryptography;
using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace FastGit;

// A rule may acquire a second name after Git has read it. The link and
// every later write can be reported under that other name alone.
internal sealed class IgnoreInputs
{
    // EXCLUDE_MAP_SIZE includes 64 bytes of identity and digest per
    // NUL-terminated UTF-8 name. Only copy the part the reader filled.
    internal const int Capacity = 4 * 1024 * 1024;
    private const int Limit = 4096;
    internal const long ReadLimit = 4 * 1024 * 1024;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private readonly record struct Rule(FileIdentity Id, long ChangeTime, UInt128 Low, UInt128 High);
    private readonly Dictionary<string, Rule> files = new(StringComparer.Ordinal);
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

    // Two edits in the same clock tick can leave even ChangeTime
    // unchanged. Hash the exact bytes read through the same handle.
    private static Rule? ReadFile(string path, ref long remaining)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
            long size = file.Length;
            if (size > remaining ||
                FileIdentity.Inspect(file.SafeFileHandle) != FileIdentity.Links.Single ||
                FileIdentity.VersionOf(file.SafeFileHandle) is not { } version)
                return null;
            remaining -= size;
            // A concurrent append must not extend the read budget.
            byte[] buffer = ArrayPool<byte>.Shared.Rent((int)size);
            try
            {
                Span<byte> data = buffer.AsSpan(0, (int)size);
                file.ReadExactly(data);
                if (file.Length != size) return null;
                Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
                SHA256.HashData(data, digest);
                return new(version.Id, version.ChangeTime, ReadUInt128LittleEndian(digest),
                    ReadUInt128LittleEndian(digest[16..]));
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal bool Remember(string path, ref long remaining) =>
        ReadFile(path, ref remaining) is { } rule && Add(path, rule);

    private bool Add(string path, Rule version)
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

    // fastgit_begin_exclude and fastgit_finish_exclude write FILE_ID_INFO,
    // ChangeTime, SHA-256 and the NUL-terminated UTF-8 path, unaligned.
    internal bool Read(ReadOnlySpan<byte> bytes, string root)
    {
        while (!bytes.IsEmpty)
        {
            if (bytes.Length < 66) return false;
            var id = new FileIdentity(ReadUInt64LittleEndian(bytes),
                ReadUInt128LittleEndian(bytes[8..]));
            long changed = ReadInt64LittleEndian(bytes[24..]);
            var rule = new Rule(id, changed, ReadUInt128LittleEndian(bytes[32..]),
                ReadUInt128LittleEndian(bytes[48..]));
            bytes = bytes[64..];
            int end = bytes.IndexOf((byte)0);
            if (end <= 0) return false;
            string path = Path.GetFullPath(Utf8.GetString(bytes[..end]), root);
            if (!Add(path, rule)) return false;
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
        // ReFS can report an external hard-link write as a modification
        // of the original rule. Retire the worktree views before the local
        // relist forgets the rule's ID. The index is checked independently.
        if (seen is { Count: 1 } && paths is [{ Kind: ChangeKind.Modified } first, ..] &&
            Path.GetFileName(first.Path.AsSpan()).Equals(".gitignore", StringComparison.OrdinalIgnoreCase) &&
            paths.TrueForAll(item => item == first))
        {
            string path = Path.GetFullPath(first.Path, root);
            if (files.TryGetValue(path, out var rule) && journalVolume == rule.Id.Volume &&
                seen.Contains(rule.Id.Id))
            {
                using var file = FileIdentity.OpenLink(path);
                if (!file.IsInvalid && FileIdentity.Inspect(file, out var count) == FileIdentity.Links.Multiple &&
                    count > 1 && FileIdentity.Read(file) == rule.Id) return true;
            }
        }
        // An atomic save can notify the original name but only report
        // data writes to the replacement ID. The local relist will read it.
        foreach (var item in paths)
            if (Path.GetFileName(item.Path.AsSpan()).Equals(".gitignore",
                StringComparison.OrdinalIgnoreCase))
                files.Remove(Path.GetFullPath(item.Path, root));
        if (seen == null && volume != 0 && journalVolume == volume)
            return false;
        long remaining = ReadLimit;
        foreach (var (path, version) in files)
        {
            if (journalVolume == version.Id.Volume)
            {
                if (seen?.Contains(version.Id.Id) != true) continue;
            }
            else if (ReadFile(path, ref remaining) == version)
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
