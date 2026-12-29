using System.Numerics;
using static System.Buffers.Binary.BinaryPrimitives;

namespace FastGit;

// Positions belong to one on-disk index and one native stat configuration.
// Only a positive Git stat check can set a bit. Events can only clear bits.
internal sealed class TrackedCache
{
    private const int RecordSize = 4 + 16;
    private const int Ambiguous = int.MinValue;
    private GitIndex index;
    private UInt128[] ids;
    private byte[] clean;
    // Windows may resolve a short alias or non-ASCII case variant which
    // Git's FSCache cannot find. Keep the weaker proof only until a
    // reader needs Git's spelling. ASCII entries remain shareable.
    private byte[]? win32Only;
    private readonly Dictionary<UInt128, int> verified = [];
    private Dictionary<ReadOnlyMemory<char>, int>? paths;
    private Dictionary<ReadOnlyMemory<char>, List<int>>? aliases;

    public TrackedCache(GitIndex index)
    {
        this.index = index;
        ids = new UInt128[index.Entries.Length];
        clean = new byte[(ids.Length + 7) / 8];
    }

    public int Count => verified.Count;
    internal int BitmapLength => clean.Length;
    internal long Revocations { get; private set; }
    internal bool CanMatchWrites { get; private set; } = true;

    // A pipe response can outlive this generation.
    public byte[] Bitmap() => (byte[])clean.Clone();

    internal int RequireGitSpelling()
    {
        if (win32Only == null) return 0;
        // Revoke on the live snapshot, not just the returned bitmap.
        // A pathspec can skip one of these positions even after Git
        // consumes a new FSMonitor token.
        int previous = Count;
        Revoke(win32Only);
        win32Only = null;
        return previous - Count;
    }

    // A case-folded match is sufficient for invalidation but cannot
    // establish which name received a modification notification.
    internal UInt128 VerifiedId(string path) =>
        paths != null && paths.TryGetValue(path.AsMemory(), out int pos) &&
        pos >= 0 && !Win32Only(pos) && index.Entries[pos].Path == path ? ids[pos] : 0;

    // Only nominate the first slot of an existing, unambiguous directory
    // range. A root rename still needs a physical single-link check.
    internal (UInt128 Id, string Leaf)? FirstDirectChild(string directory)
    {
        if (paths == null || !paths.TryGetValue(directory.AsMemory(), out int first) ||
            first >= 0 || first == Ambiguous) return null;
        var path = index.Entries[~first].Path;
        var id = VerifiedId(path);
        return id != 0 && DirectoryAncestry.Direct(directory, path)
            ? (id, path[(directory.Length + 1)..]) : null;
    }

    private sealed class PathComparer : IEqualityComparer<ReadOnlyMemory<char>>
    {
        public bool Equals(ReadOnlyMemory<char> x, ReadOnlyMemory<char> y) =>
            x.Span.Equals(y.Span, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode(ReadOnlyMemory<char> value) =>
            string.GetHashCode(value.Span, StringComparison.OrdinalIgnoreCase);
    }

    // Git orders each directory in one contiguous run. Point into the
    // original names instead of allocating a string per directory.
    private Dictionary<ReadOnlyMemory<char>, int> IndexPaths(IndexEntry[] entries)
    {
        var result = new Dictionary<ReadOnlyMemory<char>, int>(entries.Length, new PathComparer());
        ReadOnlySpan<char> previous = [];
        for (int i = 0; i < entries.Length; i++)
        {
            var name = entries[i].Path.AsMemory();
            int shared = previous.CommonPrefixLength(name.Span);
            for (int j = shared; j < name.Length; j++)
                if (name.Span[j] == '/')
                    Add(name[..j], ~i);
            Add(name, i);
            previous = name.Span;
        }
        return result;

        void Add(ReadOnlyMemory<char> name, int position)
        {
            if (result.TryAdd(name, position)) return;
            // Duplicate files have no usable slot. Directory aliases may
            // have several disjoint runs, each starting at ~position.
            aliases ??= new(result.Comparer);
            if (!aliases.TryGetValue(name, out var starts))
            {
                aliases[name] = starts = [];
                if (result[name] < 0) starts.Add(~result[name]);
                result[name] = Ambiguous;
            }
            if (position < 0) starts.Add(~position);
        }
    }

    public bool Apply(ReadOnlySpan<byte> data, HashSet<UInt128> changedIds,
        IReadOnlyList<PathChange>? concurrent = null,
        ReadOnlySpan<byte> revoked = default, bool singleLink = true, bool win32Names = false,
        bool progress = false, byte[]? blocked = null, byte[]? excluded = null)
    {
        // Git publishes unique positions in increasing order. Validate the
        // entire message before withdrawing any previous evidence.
        if (data.Length % RecordSize != 0 ||
            progress && (data.IsEmpty || !revoked.IsEmpty) ||
            excluded != null && excluded.Length != clean.Length)
            return false;
        if (!revoked.IsEmpty)
        {
            int tail = ids.Length & 7;
            if (revoked.Length != clean.Length ||
                (tail != 0 && (revoked[^1] >> tail) != 0))
                return false;
        }
        int previous = -1;
        for (int i = 0; i < data.Length; i += RecordSize)
        {
            int position = ReadInt32LittleEndian(data[i..]);
            if (position <= previous || position >= ids.Length) return false;
            // Progress extends the preview with positive matches only.
            // A final revocation bitmap must be disjoint from the records.
            if (!revoked.IsEmpty && (revoked[position >> 3] & (1 << (position & 7))) != 0)
                return false;
            ref readonly var entry = ref index.Entries[position];
            if (ReadUInt128LittleEndian(data[(i + 4)..]) == 0
                ? progress || !revoked.IsEmpty
                : entry.Stage != 0 || entry.Mode is not (0x81a4 or 0x81ed) ||
                    entry.AssumeValid || entry.SkipWorktree || entry.IntentToAdd)
                return false;
            previous = position;
        }
        // Directory enumeration supplies IDs but no link counts. A partial
        // refresh or index transition can retain any of these IDs.
        CanMatchWrites &= singleLink;
        if (!revoked.IsEmpty) Revoke(revoked);
        if (data.IsEmpty) return true;

        paths ??= IndexPaths(index.Entries);
        // Drain already invalidated the live bitmap. Apply the same
        // events only to incoming certifications. A faster reader can
        // have rechecked those paths since this scan began.
        if (concurrent is { Count: > 0 })
            blocked = BlockChanges(blocked, concurrent, 0);
        for (int i = 0; i < data.Length; i += RecordSize)
        {
            int position = ReadInt32LittleEndian(data[i..]);
            UInt128 id = ReadUInt128LittleEndian(data[(i + 4)..]);
            if (id != 0 && Blocked(position)) continue;
            // Drain revokes an ID before logging it in
            // every live ticket. A current match for that very slot and
            // ID is therefore newer than a conflicting ticket's change.
            // Also keep the stronger spelling proof on a duplicate. A
            // different slot for the same ID must still revoke both.
            if (id != 0 && ids[position] == id &&
                (win32Names || !Win32Only(position) || changedIds.Contains(id))) continue;
            Clear(position);
        }

        // Grow the shared reverse map once when streaming batches start.
        verified.EnsureCapacity(progress
            ? ids.Length : Math.Min(ids.Length, Count + data.Length / RecordSize));
        HashSet<UInt128>? collisions = null;
        for (int i = 0; i < data.Length; i += RecordSize)
        {
            int position = ReadInt32LittleEndian(data[i..]);
            UInt128 id = ReadUInt128LittleEndian(data[(i + 4)..]);
            if (id == 0 || Blocked(position) || collisions?.Contains(id) == true ||
                ids[position] == id) continue;
            // Moving a directory need not change any child ID. A short
            // index prefix cannot match a notification for the long name.
            var name = index.Entries[position].Path;
            int shortParent = RepositoryLayout.ShortNameParent(name);
            if (shortParent >= 0 && shortParent < name.LastIndexOf('/')) continue;
            if (changedIds.Contains(id) || aliases?.ContainsKey(name.AsMemory()) == true ||
                !verified.TryAdd(id, position))
            {
                // A second name also invalidates the first one. Do not
                // accept a third occurrence later in the same publication.
                Invalidate(id);
                (collisions ??= []).Add(id);
                continue;
            }
            Mark(position, id, win32Names && (shortParent >= 0 || !System.Text.Ascii.IsValid(name)));
        }
        return true;

        // A late bitmap can overlap an independent check performed by
        // another thread. Ignore that positive only. A notification or a
        // negative check must still withdraw the corresponding evidence.
        bool Blocked(int pos) =>
            blocked != null && (blocked[pos >> 3] & (1 << (pos & 7))) != 0 ||
            excluded != null && (excluded[pos >> 3] & (1 << (pos & 7))) != 0;
    }

    private void Revoke(ReadOnlySpan<byte> revoked)
    {
        if (TryRebuild(revoked)) return;
        for (int b = 0; b < revoked.Length; b++)
        {
            uint bits = (uint)(revoked[b] & clean[b]);
            while (bits != 0)
            {
                Clear(b * 8 + BitOperations.TrailingZeroCount(bits));
                bits &= bits - 1;
            }
        }
    }

    // When most entries lose their certification, rebuild the reverse
    // map from surviving bits and clear the ID ranges between them.
    private bool TryRebuild(ReadOnlySpan<byte> revoked)
    {
        int threshold = ids.Length / 2;
        if (Count <= threshold) return false;
        int removed = 0;
        for (int b = 0; b < revoked.Length; b++)
        {
            removed += BitOperations.PopCount((uint)(clean[b] & revoked[b]));
            if (removed > threshold) break;
        }
        if (removed <= threshold) return false;

        Revocations++;
        verified.Clear();
        int start = 0;
        for (int b = 0; b < revoked.Length; b++)
        {
            uint bits = (uint)(clean[b] & ~revoked[b]);
            clean[b] = (byte)bits;
            if (win32Only != null) win32Only[b] &= (byte)bits;
            while (bits != 0)
            {
                int pos = b * 8 + BitOperations.TrailingZeroCount(bits);
                if (start < pos) ids.AsSpan(start, pos - start).Clear();
                verified.Add(ids[pos], pos);
                start = pos + 1;
                bits &= bits - 1;
            }
        }
        ids.AsSpan(start).Clear();
        return true;
    }

    private bool Win32Only(int pos) => win32Only != null && (win32Only[pos >> 3] & (1 << (pos & 7))) != 0;

    private void Mark(int position, UInt128 id, bool raw)
    {
        ids[position] = id;
        clean[position >> 3] |= (byte)(1 << (position & 7));
        if (raw) (win32Only ??= new byte[clean.Length])[position >> 3] |= (byte)(1 << (position & 7));
    }

    private void Clear(int position)
    {
        if (ids[position] != 0) Invalidate(ids[position]);
    }

    // Only the first revocation of a verified ID identifies a live slot.
    public int Invalidate(UInt128 id)
    {
        if (!verified.Remove(id, out int position)) return -1;
        Revocations++;
        ids[position] = 0;
        clean[position >> 3] &= (byte)~(1 << (position & 7));
        if (win32Only != null) win32Only[position >> 3] &= clean[position >> 3];
        return position;
    }

    public void Invalidate(IReadOnlyList<PathChange> changes)
    {
        if (paths == null || Count == 0) return;
        if (VisitChanges(changes, Clear)) return;
        Revocations++;
        verified.Clear();
        Array.Clear(ids);
        Array.Clear(clean);
        win32Only = null;
    }

    internal byte[] BlockChanges(byte[]? blocked, IReadOnlyList<PathChange> changes, int start)
    {
        // A worker can see a path before its first valid batch. Remember
        // even a miss so an empty final report cannot imply a quiet tree.
        paths ??= IndexPaths(index.Entries);
        var mask = blocked ?? new byte[clean.Length];
        if (!VisitChanges(changes, pos => mask[pos >> 3] |= (byte)(1 << (pos & 7)), start))
            Array.Fill(mask, byte.MaxValue);
        return mask;
    }

    private bool VisitChanges(IReadOnlyList<PathChange> changes, Action<int> visit, int offset = 0)
    {
        for (int i = offset; i < changes.Count; i++)
        {
            var item = changes[i];
            var name = item.Path.TrimEnd('/').AsMemory();
            if (name.IsEmpty || name.Span is ".") return false;

            // A new child can be the first notice of a file becoming
            // a directory. Find the nearest tracked ancestor in that case.
            for (int end = name.Length; end > 0; end = name.Span[..end].LastIndexOf('/'))
            {
                if (!paths!.TryGetValue(name[..end], out int first)) continue;
                if (first >= 0)
                    visit(first);
                else if (end == name.Length && item.Kind != ChangeKind.Modified)
                {
                    if (first != Ambiguous)
                        VisitDirectory(end, ~first);
                    else
                        foreach (int start in aliases![name])
                            VisitDirectory(end, start);
                }
                break;
            }
        }
        return true;

        void VisitDirectory(int length, int first)
        {
            var prefix = index.Entries[first].Path.AsSpan(0, length + 1);
            for (int i = first; i < ids.Length; i++)
            {
                if (!index.Entries[i].Path.AsSpan().StartsWith(prefix)) break;
                visit(i);
            }
        }
    }

    // ReadChanged reports every changed persisted field, including stat
    // fields and object IDs that are not exposed in IndexEntry.
    public void Transition(GitIndex next, HashSet<string> changed)
    {
        var before = index;
        index = next;
        bool sameOrder = before.HashLength == next.HashLength &&
            before.Entries.Length == next.Entries.Length;
        if (sameOrder && changed.Count == 0) return;
        if (sameOrder && before.Entries != next.Entries)
        {
            for (int i = 0; i < ids.Length; i++)
            {
                if (before.Entries[i].Path != next.Entries[i].Path)
                {
                    sameOrder = false;
                    break;
                }
            }
        }
        if (!sameOrder)
        {
            var old = ids;
            var raw = win32Only;
            win32Only = null;
            ids = new UInt128[next.Entries.Length];
            clean = new byte[(ids.Length + 7) / 8];
            paths = null;
            aliases = null;
            verified.Clear();
            if (before.HashLength == next.HashLength)
            {
                for (int i = 0; i < old.Length; i++)
                {
                    if (old[i] == 0) continue;
                    var path = before.Entries[i].Path;
                    if (changed.Contains(path)) continue;
                    paths ??= IndexPaths(next.Entries);
                    if (paths.TryGetValue(path.AsMemory(), out int position) &&
                        position >= 0 && next.Entries[position].Path == path)
                    {
                        verified.Add(old[i], position);
                        Mark(position, old[i], raw != null && (raw[i >> 3] & (1 << (i & 7))) != 0);
                    }
                }
            }
            return;
        }
        if (paths == null) return;
        foreach (string path in changed)
            if (paths.TryGetValue(path.AsMemory(), out int position) && position >= 0)
                Clear(position);
    }

    // These paths only add work to a writer's own checks.
    public IEnumerable<string> UnverifiedPaths()
    {
        if (Count == ids.Length && win32Only == null) yield break;
        string? previous = null;
        for (int b = 0; b < clean.Length; b++)
        {
            if (clean[b] == byte.MaxValue && (win32Only == null || win32Only[b] == 0)) continue;
            int end = Math.Min(ids.Length, (b + 1) * 8);
            for (int i = b * 8; i < end; i++)
                if ((ids[i] == 0 || Win32Only(i)) && index.Entries[i].Path != previous)
                    yield return previous = index.Entries[i].Path;
        }
    }
}
