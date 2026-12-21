using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace FastGit;

// A rule may acquire a second name after Git has read it. The link and
// every later write can be reported under that other name alone.
internal sealed class IgnoreInputs
{
    internal const int Capacity = CacheProtocol.ExtraLimit;
    private const int AggregateLimit = 4 * Capacity;
    private const int HeaderSize = 64;
    internal const long ReadLimit = 4 * 1024 * 1024;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private readonly record struct Rule(FileIdentity Id, long ChangeTime, UInt128 Low, UInt128 High);
    private readonly record struct Input(Rule Version, ulong Owners)
    {
        internal FileIdentity Id => Version.Id;
    }

    private readonly Dictionary<string, Input> files =
        new(StringComparer.Ordinal);
    private readonly Dictionary<string, ulong> views =
        new(StringComparer.Ordinal);
    private ulong used;
    private readonly HashSet<UInt128> ids = [];
    private HashSet<UInt128>? touched;
    private ulong volume;
    private int bytes;
    private bool conflicting;

    internal void Clear()
    {
        files.Clear();
        views.Clear();
        used = 0;
        ids.Clear();
        touched = null;
        volume = 0;
        bytes = 0;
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

    internal bool Remember(string root, string path, ref long remaining) =>
        ReadFile(path, ref remaining) is { } rule && Add(Name(root, path), rule);

    // Use the watch's slash-separated names. Normalize once, so even
    // a large structural batch needs no temporary strings per rule.
    private static string Name(string root, string path) =>
        RepositoryLayout.WorktreeInput(root, path) ?? path;

    private bool Add(string path, Rule version, ulong owner = 0)
    {
        if (version.Id.Id == 0 || version.ChangeTime <= 0) return false;
        // A scoped read cannot replace the version used to produce the
        // rest of the view. Retry even if the file changes back again.
        if (files.TryGetValue(path, out var prior))
        {
            if (prior.Version != version)
            {
                conflicting = true;
                return false;
            }
            if ((prior.Owners & owner) != owner)
                files[path] = new(version, prior.Owners | owner);
            return true;
        }
        int size = Size(path);
        if (size > AggregateLimit - bytes) return false;
        bytes += size;
        files.Add(path, new(version, owner));
        Track(version.Id);
        return true;
    }

    // Each walk has its own frame limit. Multiple views can cover
    // different subtrees, so budget the union by its stored names.
    private static int Size(string path) => HeaderSize + Utf8.GetByteCount(path) + 1;

    private void Track(FileIdentity file)
    {
        if (ids.Count == 0) volume = file.Volume;
        else if (volume != file.Volume) volume = 0;
        ids.Add(file.Id);
    }

    internal enum MergeResult { Merged, Full, Conflict }

    internal MergeResult Merge(string key, IgnoreInputs other)
    {
        conflicting |= other.conflicting;
        if (conflicting) return MergeResult.Conflict;
        if (other.files.Count == 0) return MergeResult.Merged;

        // Only preflight when the union might overflow. A later conflict
        // invalidates the old views even if the new one cannot fit.
        bool full = !views.TryGetValue(key, out var owner) &&
            used == ulong.MaxValue;
        int remaining = AggregateLimit - bytes;
        if (full || other.bytes > remaining)
        {
            foreach (var (path, input) in other.files)
            {
                if (!files.TryGetValue(path, out var prior))
                    remaining -= Size(path);
                else if (prior.Version != input.Version)
                {
                    conflicting = true;
                    return MergeResult.Conflict;
                }
            }
            if (full || remaining < 0) return MergeResult.Full;
        }

        if (owner == 0)
        {
            // Use the lowest free bit, including holes left by evictions.
            owner = ~used & (used + 1);
            used |= owner;
            views.Add(key, owner);
        }
        foreach (var (path, input) in other.files)
            if (!Add(path, input.Version, owner)) return MergeResult.Conflict;
        return MergeResult.Merged;
    }

    // A cold walk can reuse an evicted key. Reserve the old bit until
    // RemoveViews clears it from every rule.
    internal bool Detach(string key) => views.Remove(key);

    // Reclaim evicted views only under pressure. A partial walk can still
    // depend on earlier rules for the same key, including shared rules.
    internal bool RemoveViews(Predicate<string> remove)
    {
        ulong dropped = used;
        foreach (var (key, bit) in views)
        {
            if (remove(key)) views.Remove(key);
            else dropped &= ~bit;
        }
        if (dropped == 0) return false;
        used &= ~dropped;

        int before = files.Count;
        foreach (var (path, input) in files)
        {
            if ((input.Owners & dropped) == 0) continue;
            ulong owners = input.Owners & ~dropped;
            if (owners == 0) Remove(path);
            else files[path] = new(input.Version, owners);
        }
        if (before != files.Count) RebuildIds();
        return true;
    }

    internal bool Intersects(HashSet<UInt128> changed) => ids.Overlaps(changed);

    // fastgit_begin_exclude and fastgit_finish_exclude write FILE_ID_INFO,
    // ChangeTime, SHA-256 and the NUL-terminated UTF-8 path, unaligned.
    internal bool Read(ReadOnlySpan<byte> bytes, string root)
    {
        if (bytes.Length > Capacity) return false;
        while (!bytes.IsEmpty)
        {
            if (bytes.Length < HeaderSize + 2) return false;
            var id = new FileIdentity(ReadUInt64LittleEndian(bytes),
                ReadUInt128LittleEndian(bytes[8..]));
            long changed = ReadInt64LittleEndian(bytes[24..]);
            var rule = new Rule(id, changed, ReadUInt128LittleEndian(bytes[32..]),
                ReadUInt128LittleEndian(bytes[48..]));
            bytes = bytes[HeaderSize..];
            int end = bytes.IndexOf((byte)0);
            if (end <= 0) return false;
            string path = Path.GetFullPath(Utf8.GetString(bytes[..end]), root);
            if (!Add(Name(root, path), rule)) return false;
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
        return files.TryGetValue(Name(root, file), out var version) &&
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
            if (files.TryGetValue(first.Path, out var rule) && journalVolume == rule.Id.Volume &&
                seen.Contains(rule.Id.Id))
            {
                using var file = FileIdentity.OpenLink(Path.GetFullPath(first.Path, root));
                if (!file.IsInvalid && FileIdentity.Inspect(file, out var count) == FileIdentity.Links.Multiple &&
                    count > 1 && FileIdentity.Read(file) == rule.Id) return true;
            }
        }
        ForgetLocal(paths);
        if (volume != 0 && journalVolume == volume)
            return seen != null && ids.Overlaps(seen);
        long remaining = ReadLimit;
        foreach (var (path, input) in files)
        {
            var version = input.Version;
            if (journalVolume == version.Id.Volume)
            {
                if (seen?.Contains(version.Id.Id) == true) return true;
            }
            else if (ReadFile(Path.GetFullPath(path, root), ref remaining) != version)
                return true;
        }
        return false;
    }

    // An atomic save can change the rule ID. Moving a directory can
    // replace all rules below it without a single child notification.
    internal void ForgetLocal(List<PathChange> paths)
    {
        if (files.Count == 0) return;
        HashSet<string>? changed = null;
        foreach (var item in paths)
            if (item.Kind != ChangeKind.Modified ||
                Path.GetFileName(item.Path.AsSpan()).Equals(".gitignore",
                    StringComparison.OrdinalIgnoreCase))
                (changed ??= new(StringComparer.OrdinalIgnoreCase)).Add(item.Path);
        if (changed == null) return;

        // Git revisits case aliases, but never a sibling sharing a prefix.
        var names = changed.GetAlternateLookup<ReadOnlySpan<char>>();
        int before = files.Count;
        foreach (string path in files.Keys)
        {
            var name = path.AsSpan();
            for (int end = name.Length; end > 0; end = name[..end].LastIndexOf('/'))
            {
                if (!names.Contains(name[..end])) continue;
                Remove(path);
                break;
            }
        }
        if (before != files.Count) RebuildIds();
    }

    private void Remove(string path)
    {
        files.Remove(path);
        bytes -= Size(path);
    }

    private void RebuildIds()
    {
        // A different rule may still refer to the same file. Keep its
        // journal evidence even when the edit also touched a local name.
        ids.Clear();
        volume = 0;
        foreach (var rule in files.Values) Track(rule.Id);
    }
}
