using System.Buffers;
using System.Runtime.InteropServices;
using static System.Buffers.Binary.BinaryPrimitives;

namespace FastGit;

// ReFS can remove the name of an open file long before the final handle
// closes. The latter record has no parent. A link change alone cannot tell
// us whether the last name was removed or another name was added. Start
// at a verified single name or require the file's complete history.
internal sealed partial class DeferredDeletes
{
    internal static bool IsDetail(string? detail) => detail is
        "parentless directory" or "parentless data change" or
        "parentless link change" or "unclassified parentless record" or
        "delete in Git metadata" or "delete history limit" or
        "delete file limit" or "delete parent limit" or
        "delete history time limit" or "delete history span limit" or
        "delete history incomplete" or "delete history window exhausted" or
        "delete history mismatch" or "delete history empty unlink" or
        "delete history parent changed" or "delete history directory rename" or
        "delete history changed" or "delete parent in scope" or
        "delete parent unavailable";

    private const uint Overwrite = 1, Extend = 2, Truncate = 4, Basic = 0x8000;
    private const uint Create = 0x100, Delete = 0x200, Security = 0x800;
    private const uint OldName = 0x1000, NewName = 0x2000, Reparse = 0x100000;
    private const uint Link = 0x10000, Close = 0x80000000;
    private static ReadOnlySpan<uint> Sequence =>
    [
        Create, Create | Extend, Create | Extend | Close,
        OldName, NewName, NewName | Close, Link | Close, Delete | Close
    ];
    // An empty file can be closed, then reopened with CREATE_ALWAYS.
    // Require the complete second write before the same unlink and delete.
    private static ReadOnlySpan<uint> ReopenedSequence =>
    [
        Create, Create | Close, Truncate, Truncate | Extend,
        Truncate | Extend | Overwrite, Truncate | Extend | Overwrite | Close,
        Link | Close, Delete | Close
    ];
    // CopyFile can overwrite allocated data and restore timestamps on
    // the creating handle. Require that whole sequence before the unlink.
    private static ReadOnlySpan<uint> CopiedSequence =>
    [
        Create, Create | Extend, Create | Extend | Overwrite,
        Create | Extend | Overwrite | Basic, Create | Extend | Overwrite | Basic | Close,
        Link | Close, Delete | Close
    ];
    // A copy may only overwrite the allocation or only set timestamps
    // before close. These shorter histories require an exterior parent.
    private static ReadOnlySpan<uint> OverwrittenSequence =>
    [
        Create, Create | Extend, Create | Extend | Overwrite,
        Create | Extend | Overwrite | Close, Link | Close, Delete | Close
    ];
    private static ReadOnlySpan<uint> TimestampedSequence =>
    [
        Create, Create | Extend, Create | Extend | Basic,
        Create | Extend | Basic | Close, Link | Close, Delete | Close
    ];
    // For a large copy ReFS can set SparseFile before extending the
    // destination, then clear it when the creating handle closes.
    private static ReadOnlySpan<uint> SparseCopySequence =>
    [
        Create, Create | Basic, Create | Basic | Extend,
        Create | Basic | Extend | Overwrite, Create | Basic | Extend | Overwrite | Close,
        Link | Close, Delete | Close
    ];

    // ReFS can report a security change on the creating handle, then
    // a separate attribute reset. Only this sequence ends with Normal.
    private static ReadOnlySpan<uint> SecurityChangeSequence =>
    [
        Create, Create | Extend, Create | Extend | Security,
        Create | Extend | Security | Close, Basic, Basic | Close,
        Link | Close, Delete | Close
    ];

    private enum WriteKind
    {
        Original, Direct, Reopened, Copied, SparseCopy, SecurityChange,
        Overwritten, Timestamped
    }

    private sealed class History(long terminal, long from = 0)
    {
        internal long Terminal = terminal;
        internal readonly long From = from;
        internal long Placed, Unlink;
        internal UInt128 Parent;
        internal int Step, PrefixBytes;
        internal WriteKind Kind;
        internal bool Observed;
        private ReadOnlySpan<uint> Pattern => Kind switch
        {
            WriteKind.Reopened => ReopenedSequence,
            WriteKind.Copied => CopiedSequence,
            WriteKind.SparseCopy => SparseCopySequence,
            WriteKind.SecurityChange => SecurityChangeSequence,
            WriteKind.Overwritten => OverwrittenSequence,
            WriteKind.Timestamped => TimestampedSequence,
            _ => Sequence
        };
        internal bool Complete => Observed || Step == Pattern.Length;
        internal bool AwaitingClose => Step == Pattern.Length - 1;

        internal History Copy() => (History)MemberwiseClone();

        internal bool Record(long usn, UInt128 parent, uint reason, FileAttributes attributes)
        {
            if (Observed) return false;
            if (Step == 0) Parent = parent;
            if (Step == 1 && reason == (Create | Close)) Kind = WriteKind.Reopened;
            if (Step == 1 && reason == (Create | Basic)) Kind = WriteKind.SparseCopy;
            if (Step == 2 && Kind == WriteKind.Original && reason == (Create | Extend | Overwrite))
                Kind = WriteKind.Copied;
            if (Step == 2 && Kind == WriteKind.Original && reason == (Create | Extend | Security))
                Kind = WriteKind.SecurityChange;
            if (Step == 2 && Kind == WriteKind.Original && reason == (Create | Extend | Basic))
                Kind = WriteKind.Timestamped;
            if (Step == 3 && Kind == WriteKind.Copied &&
                reason == (Create | Extend | Overwrite | Close))
                Kind = WriteKind.Overwritten;
            // Only the original sequence has an optional rename.
            if (Kind == WriteKind.Original && Step == 3 && reason == (Link | Close))
            {
                Kind = WriteKind.Direct;
                Step = 6;
            }
            var sequence = Pattern;
            var expected = FileAttributes.Archive;
            if (Kind == WriteKind.SparseCopy && Step is >= 1 and <= 3)
                expected |= FileAttributes.SparseFile;
            if (Kind == WriteKind.SecurityChange && Step >= 4)
                expected = FileAttributes.Normal;
            if (Step >= sequence.Length || reason != sequence[Step] || attributes != expected)
                return false;
            if (reason == (Link | Close)) Unlink = usn;
            else if (reason != (Delete | Close)) Placed = usn;
            return ++Step == sequence.Length
                ? parent == 0 && usn == Terminal
                : parent != 0 && parent == Parent && usn < Terminal;
        }
    }

    private readonly Dictionary<UInt128, History> files = [];
    private readonly HashSet<UInt128> parents = [];
    private long prefixBytes;
    private long through;
    internal long First { get; private set; } = long.MaxValue;
    internal int Count => files.Count;
    internal bool MissingStart { get; private set; }
    internal bool CheckRemoved { get; private set; }
    internal GapDetailCode? RejectDetail { get; private set; }
    internal HashSet<string>? ScopedParents { get; private set; }
    internal bool DirectOnly => files.Count != 0 &&
        files.Values.All(file => file.Complete && file.Kind == WriteKind.Direct);

    // The final close has no name. Only a direct write with no rename
    // can be confined to its original, still reachable directory.
    internal bool TryScope(string root, string path, int resolved)
    {
        if (resolved != parents.Count || ScopedParents == null && !DirectOnly ||
            path.Length <= root.Length + 1 || path[root.Length] != '\\' ||
            !path.StartsWith(root, StringComparison.Ordinal)) return false;
        string relative = path[(root.Length + 1)..].Replace('\\', '/');
        return RepositoryLayout.OrdinaryPath(relative) &&
            (ScopedParents ??= new(StringComparer.OrdinalIgnoreCase)).Add(relative);
    }

    internal bool Add(UInt128 child, long usn)
    {
        if (child == 0 || usn < 0) return false;
        if (!files.TryAdd(child, new History(usn))) return false;
        First = Math.Min(First, usn);
        return true;
    }

    internal void Rewind()
    {
        parents.Clear();
        ScopedParents = null;
        MissingStart = false;
        CheckRemoved = false;
        RejectDetail = null;
        foreach (var file in files.Values)
        {
            file.Step = 0;
            file.Observed = false;
            file.Kind = WriteKind.Original;
            file.Placed = file.Unlink = 0;
        }
    }

    // A LINK on a later page still needs the entire prefix, including
    // any earlier use of its ID as a parent. Keep at most three prior
    // pages for this drain only. Continue checks the remaining suffix.
    internal struct Prefix : IDisposable
    {
        private const int PriorPages = 3;
        private (byte[] Buffer, int Size)[]? prior;
        private int count;
        private long first, through;
        private bool done;

        internal DeferredDeletes? Remember(ReadOnlySpan<byte> page,
            long position, long end, bool more, bool linksChanged,
            DeferredDeletes? pending)
        {
            if (done) return pending;
            done = true;
            // Check the first record's V3.0 version before renting a buffer.
            // Replay validates every record before saving any new history.
            if (!more && !linksChanged ||
                page.Length is < 16 or > JournalFence.PageSize ||
                ReadInt64LittleEndian(page) != end || position < 0 || end <= position ||
                count != 0 && position != through || ReadUInt32LittleEndian(page[12..]) != 3)
                return pending;
            if (count == 0) first = position;
            if (linksChanged)
                pending = Seed(page, position, end, prior.AsSpan(0, count), first, pending);
            if (more && count < PriorPages)
            {
                prior ??= new (byte[], int)[PriorPages];
                var buffer = ArrayPool<byte>.Shared.Rent(page.Length);
                page.CopyTo(buffer);
                prior[count++] = (buffer, page.Length);
                through = end;
                done = false;
            }
            return pending;
        }

        public void Dispose()
        {
            done = true;
            for (int i = 0; i < count; i++)
                ArrayPool<byte>.Shared.Return(prior![i].Buffer, clearArray: true);
            count = 0;
            prior = null;
        }
    }

    private static DeferredDeletes? Seed(ReadOnlySpan<byte> page,
        long position, long end, ReadOnlySpan<(byte[] Buffer, int Size)> prior,
        long first, DeferredDeletes? pending)
    {
        DeferredDeletes? links = null;
        for (var data = page[8..]; !data.IsEmpty;)
        {
            int size = JournalFence.RecordSize(data, position, end,
                out _, out bool extended);
            if (size == 0 || !extended) return pending;
            if (ReadUInt32LittleEndian(data[56..]) == (Link | Close) &&
                ReadUInt32LittleEndian(data[60..]) == 0 &&
                ReadUInt32LittleEndian(data[68..]) == (uint)FileAttributes.Archive)
            {
                var child = ReadUInt128LittleEndian(data[8..]);
                links ??= new DeferredDeletes { First = first, through = end };
                if (child == 0 || pending?.files.ContainsKey(child) == true ||
                    !links.files.TryAdd(child, new History(long.MaxValue, first)))
                    return pending;
            }
            data = data[size..];
        }
        if (links == null) return pending;
        foreach (var (buffer, size) in prior)
            if (!links.Replay(buffer.AsSpan(0, size), ref first,
                ReadInt64LittleEndian(buffer)))
                return pending;
        if (first != position || !links.Replay(page, ref position, end) ||
            !links.files.Values.All(file => file.AwaitingClose))
            return pending;
        if (pending == null) return links;
        // Each prefix is page-bounded. Across drains charge the actual
        // records of all proven files that still have open handles.
        // An uncached close still gets the normal journal replay.
        if (!JournalFence.ReadBudget.CanGrow(pending.prefixBytes + links.prefixBytes))
            return pending;
        pending.prefixBytes += links.prefixBytes;
        foreach (var (id, file) in links.files) pending.files.Add(id, file);
        pending.parents.UnionWith(links.parents);
        return pending;
    }

    // The active reader registers the exact final USN. Replay keeps
    // watching the closed IDs through the rest of this drain as well.
    internal bool Continue(ReadOnlySpan<byte> page, long position, long end,
        DeferredDeletes? closing)
    {
        if (position != through || page.Length <= 8 || ReadInt64LittleEndian(page) != end)
            return false;
        if (!Replay(page, ref position, end, closing)) return false;
        through = position;
        return true;
    }

    // The original replay also checks for reused IDs before CREATE.
    // Every closing file must cover its entire lookback, even when an
    // earlier group in the same cache has a longer history.
    internal long ReplayStart(long start, JournalFence.Watermark end, int distance) =>
        Math.Max(end.First, Math.Min(start, (First - distance) & ~4095L));

    internal bool Restore(DeferredDeletes pending, long start,
        JournalFence.Watermark end, int maxHistory)
    {
        if (Count == 0 || pending.First < end.First || pending.through != end.Next)
            return false;
        long first = ReplayStart(start, end, maxHistory);
        foreach (var (id, file) in files)
        {
            if (!pending.files.TryGetValue(id, out var saved) ||
                saved.From > first || !saved.Complete ||
                saved.Terminal != file.Terminal)
                return false;
            files[id] = saved.Copy();
            parents.Add(saved.Parent);
        }
        return true;
    }

    internal DeferredDeletes? CopyExcept(DeferredDeletes? closing = null)
    {
        var copy = new DeferredDeletes { through = through };
        foreach (var (id, file) in files)
        {
            if (closing?.files.ContainsKey(id) == true) continue;
            copy.First = Math.Min(copy.First, file.From);
            copy.prefixBytes += file.PrefixBytes;
            copy.files.Add(id, file.Copy());
            copy.parents.Add(file.Parent);
        }
        return copy.Count == 0 ? null : copy;
    }

    // This is a separate, bounded read. Never deliver a historical event
    // to the active worktree, index or LFS observers a second time.
    internal bool Replay(ReadOnlySpan<byte> page, ref long position, long end,
        DeferredDeletes? closing = null)
    {
        if (page.Length <= 8 || position < 0) return false;
        long next = ReadInt64LittleEndian(page);
        long minimum = position;
        page = page[8..];
        while (!page.IsEmpty)
        {
            int size = JournalFence.RecordSize(page, minimum, next,
                out long usn, out bool extended);
            if (size == 0 || !extended || ReadUInt16LittleEndian(page[6..]) != 0)
                return false;
            if (usn >= end) break;
            minimum = usn + 1;
            var child = ReadUInt128LittleEndian(page[8..]);
            var parent = ReadUInt128LittleEndian(page[24..]);
            uint reason = ReadUInt32LittleEndian(page[56..]);
            var attrs = (FileAttributes)ReadUInt32LittleEndian(page[68..]);
            if (files.ContainsKey(parent)) return false;
            if (files.TryGetValue(child, out var file))
            {
                if (closing != null && closing.files.TryGetValue(child, out var terminal))
                    file.Terminal = terminal.Terminal;
                if (!file.Observed && file.Step == 0 && reason != Create)
                {
                    MissingStart = true;
                    return false;
                }
                if (ReadUInt32LittleEndian(page[60..]) != 0) return false;
                if (!file.Record(usn, parent, reason, attrs))
                {
                    // A link change on the empty file can precede any rewrite.
                    if (file.Kind == WriteKind.Reopened && file.Step == 2 &&
                        reason == (Link | Close) && attrs == FileAttributes.Archive &&
                        parent == file.Parent && usn < file.Terminal)
                        RejectDetail = GapDetailCode.DeleteHistoryEmptyUnlink;
                    return false;
                }
                if (file.Terminal == long.MaxValue)
                {
                    file.PrefixBytes += size;
                    prefixBytes += size;
                }
                parents.Add(file.Parent);
            }
            // A directory or one of its ancestors could have moved out
            // of the worktree. Its present location would be misleading.
            if (parents.Count != 0)
            {
                bool directory = (attrs & FileAttributes.Directory) != 0;
                bool knownParent = parents.Contains(child);
                if (directory && (reason & (OldName | NewName | Reparse)) != 0 ||
                    knownParent && (!directory || (reason & (Create | Delete | Link)) != 0))
                {
                    if (knownParent)
                    {
                        CheckRemoved = reason == (Delete | Close) && attrs == FileAttributes.Directory &&
                            parent != 0 && parent != child && ReadUInt32LittleEndian(page[60..]) == 0;
                        RejectDetail = GapDetailCode.DeleteHistoryParentChanged;
                    }
                    else if ((reason & Reparse) == 0)
                        RejectDetail = GapDetailCode.DeleteHistoryDirectoryRename;
                    return false;
                }
            }
            page = page[size..];
        }
        position = Math.Min(next, end);
        return true;
    }

    internal bool Confirm(Func<UInt128, bool> outside) =>
        files.Count != 0 &&
        files.Values.All(file => file.Complete) && parents.All(outside);

    internal bool RestoreIndexes(IndexObservations observed, JournalFence.Watermark end,
        out long first)
    {
        first = end.Next;
        foreach (var (id, file) in files)
        {
            if (!observed.Closed(id, file.Terminal, end, out var parent, out long unlink))
            {
                Rewind();
                return false;
            }
            first = Math.Min(first, unlink);
            file.Observed = true;
            file.Parent = parent;
            file.Unlink = unlink;
            parents.Add(parent);
        }
        return files.Count != 0;
    }

    internal bool IsSuccessor(FileIdentity current, ulong volume) =>
        current.Volume == volume && current.Id != 0 && !files.ContainsKey(current.Id) &&
        !parents.Contains(current.Id);

    internal void ForgetIndexes(IndexObservations observed)
    {
        foreach (var id in files.Keys) observed.Forget(id);
    }

    // An older metadata unlink and a more recent index replacement
    // may close together. Each ID needs its own independent proof.
    internal bool KnownMetadata(FileIdentity parent, InitialUnlinks? initial,
        JournalFence.Watermark end, IndexUnlinks? observed = null, FileIdentity? current = null)
    {
        bool found = false;
        foreach (var (id, file) in files)
        {
            if (file.Parent != parent.Id) continue;
            if (!file.Complete || file.Kind is WriteKind.SecurityChange or
                WriteKind.Overwritten or WriteKind.Timestamped) return false;
            if (initial?.Matches(parent, id, file.Unlink, file.Terminal, end) != true &&
                (observed?.Directory != parent || current == null ||
                 !observed.Matches(current.Value, id, file.Placed, file.Unlink, file.Terminal, end)))
                return false;
            found = true;
        }
        return found;
    }
}

internal sealed unsafe partial class JournalFence
{
    // Only take this path for parentless final closes. The original
    // cursor can be newer than both creation and unlink. Reuse complete
    // history if available, otherwise widen a bounded journal read.
    private bool ConfirmDeletes(DeferredDeletes deletes, long start,
        Watermark end, byte[] buffer, ReadBudget budget, DeferredDeletes? pending, bool allowScoped)
    {
        GapDetail = GapDetailCode.DeleteHistoryIncomplete;
        if (VolumeFormat != "ReFS") return false;
        int maxHistory = budget.BeginHistory();
        var local = allowScoped ? deletes : null;
        List<(string Location, FileIdentity Id)>? batch = deletes.Count > 1 ? [] : null;
        long historyBytes = 0;
        bool witnessed = false;
        if (indexObservations is { } observations &&
            deletes.RestoreIndexes(observations, end, out long unlink))
        {
            witnessed = true;
            if (!Confirm(Math.Min(start, unlink))) return false;
            RecoveredDeletesFromMemory += deletes.Count;
            return true;
        }
        if (pending != null && deletes.Restore(pending, start, end, maxHistory))
        {
            if (!Confirm(pending.First)) return false;
            RecoveredDeletesFromMemory += deletes.Count;
            return true;
        }
        var began = budget.Elapsed;
        Span<int> distances = [512 * 1024, 4 * 1024 * 1024, maxHistory, 0];
        long previous = -1;
        for (int i = 0; i < distances.Length; i++)
        {
            if (i == distances.Length - 1)
            {
                int estimate = budget.EstimateDeleteHistory(historyBytes, began, deletes.First - end.First);
                if (estimate <= maxHistory) break;
                distances[i] = maxHistory = estimate;
            }
            // The drain can already span several lookback windows.
            // Only retry a missing birth if the next read reaches farther.
            long first = deletes.ReplayStart(start, end, distances[i]);
            if (first == previous) continue;
            previous = first;
            deletes.Rewind();
            if (!Replay(first, end.Next))
            {
                if (deletes.MissingStart && first != end.First) continue;
                if (!deletes.CheckRemoved || budget.Expired || _layout == null ||
                    FileIdentity.At(_root) is not { } root ||
                    _layout.InputAnchors(root.Volume) is not { } anchors) return false;
                if (!deletes.VerifyRemovedParents(first, start, end, budget, anchors,
                    position => ReadPage(_volume, end.Journal, position,
                        buffer.AsSpan(0, PageSize), out int size)
                        ? buffer.AsMemory(0, size) : default,
                    OutsideWatch, () => Query(_volume), out bool timedOut))
                {
                    if (timedOut) GapDetail = GapDetailCode.DeleteHistoryTimeLimit;
                    return false;
                }
                GapDetail = null;
                return true;
            }
            return Confirm(first);
        }
        // The start of the unlink predates this read's history budget.
        GapDetail = GapDetailCode.DeleteHistoryWindowExhausted;
        return false;

        bool Confirm(long first)
        {
            if (!deletes.Confirm(ConfirmParent)) return false;
            // Resolve every parent by ID first, then compare the entire
            // batch with one reading of the Git and input directories.
            if (batch is { Count: > 0 } && (!InBudget() ||
                !CheckDeleteScope(CollectionsMarshal.AsSpan(batch), local))) return false;

            // The name returned by OpenFileById must still be covered
            // by the history, including ancestor renames. Check records
            // appended during resolution without advancing the real cursor.
            if (Query(_volume) is not { } mark || !mark.Covers(end) ||
                mark.First > first || mark.Next != end.Next &&
                (!Replay(end.Next, mark.Next) ||
                 Query(_volume) is not { } latest || !latest.Covers(mark) ||
                 latest.First > first))
            {
                if (GapDetail is not (GapDetailCode.DeleteHistoryTimeLimit or
                    GapDetailCode.DeleteHistorySpanLimit))
                    GapDetail = GapDetailCode.DeleteHistoryChanged;
                return false;
            }
            if (!InBudget()) return false;
            GapDetail = null;
            return true;
        }

        bool ConfirmParent(UInt128 id)
        {
            if (!InBudget()) return false;
            if (witnessed)
            {
                var directory = new FileIdentity(indexObservations!.Volume, id);
                if (IndexIn(directory) is not { } next ||
                    !deletes.IsSuccessor(next, directory.Volume)) return false;
                if (FileIdentity.At(_layout!.GitDir) == directory ||
                    _layout.CommonDir != _layout.GitDir &&
                    FileIdentity.At(_layout.CommonDir) == directory) return true;
                // Another daemon can only suggest where to look. Its
                // directory must be outside this watch and its inputs.
                return ResolveDeleteParent(id, batch);
            }
            if (indexUnlinks is { } observed && id == observed.Directory.Id &&
                _layout != null && FileIdentity.At(_layout.GitDir) == observed.Directory &&
                deletes.KnownMetadata(observed.Directory, initialUnlinks, end,
                    observed, IndexUnlinks.SingleFile(_layout.IndexPath)))
                return true;
            if (initialUnlinks is { } initial && initial.IsParent(id) && _layout != null)
            {
                // The common directory of a linked worktree can only
                // use the pre-layout proof.
                var parent = new FileIdentity(initial.Volume, id);
                if (deletes.KnownMetadata(parent, initial, end) &&
                    (FileIdentity.At(_layout.GitDir) == parent ||
                     _layout.CommonDir != _layout.GitDir &&
                     FileIdentity.At(_layout.CommonDir) == parent))
                    return true;
            }
            return ResolveDeleteParent(id, batch, local);
        }

        bool InBudget()
        {
            if (!budget.Expired) return true;
            GapDetail = GapDetailCode.DeleteHistoryTimeLimit;
            return false;
        }

        bool Replay(long position, long through)
        {
            // Leave room for the current drain and page alignment.
            if (through - position > maxHistory + 1024 * 1024)
            {
                GapDetail = GapDetailCode.DeleteHistorySpanLimit;
                return false;
            }
            while (position < through)
            {
                if (!InBudget() || !ReadPage(_volume, end.Journal, position,
                    buffer.AsSpan(0, PageSize), out int size)) return false;
                historyBytes += size - 8;
                if (!deletes.Replay(buffer.AsSpan(0, size), ref position, through))
                {
                    if (!deletes.MissingStart)
                        GapDetail = deletes.RejectDetail ?? GapDetailCode.DeleteHistoryMismatch;
                    return false;
                }
            }
            return true;
        }
    }

    private bool OutsideWatch(UInt128 parent) => ResolveDeleteParent(parent, null);

    private bool ResolveDeleteParent(UInt128 parent,
        List<(string Location, FileIdentity Id)>? batch, DeferredDeletes? deletes = null)
    {
        using var directory = OpenById(parent, true);
        Span<char> buffer = stackalloc char[4096];
        int length = ReadPath(directory, buffer);
        var path = buffer[..length].TrimEnd('\\');
        if (path.Length < 7 || !path.StartsWith(_root.AsSpan(0, 6),
            StringComparison.OrdinalIgnoreCase))
        {
            GapDetail = GapDetailCode.DeleteParentUnavailable;
            return false;
        }
        string location = path.ToString();
        if (FileIdentity.At(location) is not { } identity || identity.Id != parent)
        {
            GapDetail = GapDetailCode.DeleteParentUnavailable;
            return false;
        }
        if (batch == null) return CheckDeleteScope([(location, identity)], deletes);
        batch.Add((location, identity));
        return true;
    }

    private bool CheckDeleteScope(Span<(string Location, FileIdentity Id)> parents,
        DeferredDeletes? deletes)
    {
        if (!OutsideMetadata(_layout!.GitDir, parents) ||
            _layout.CommonDir != _layout.GitDir && !OutsideMetadata(_layout.CommonDir, parents))
            return false;
        foreach (ref var parent in parents)
        {
            if (Inside(parent.Location, _root) &&
                (deletes == null || !deletes.TryScope(_root, parent.Location, parents.Length) ||
                 FileIdentity.At(_layout.Root)?.Volume != parent.Id.Volume ||
                 !Directory.Exists(parent.Location)))
            {
                GapDetail = GapDetailCode.DeleteParentInScope;
                return false;
            }
            // Layout inputs use DOS paths without the extended prefix.
            parent.Location = parent.Location[4..];
        }
        if (!_layout.HasInputIn(parents)) return true;
        GapDetail = GapDetailCode.DeleteParentInScope;
        return false;

        // A linked worktree can refer to a Git directory via another
        // drive letter. Compare the same canonical paths as the watch.
        bool OutsideMetadata(string root,
            ReadOnlySpan<(string Location, FileIdentity Id)> directories)
        {
            using var folder = CreateFileW(root, 0, ShareAll, 0,
                FileMode.Open, BackupSemantics, 0);
            Span<char> name = stackalloc char[4096];
            int size = ReadPath(folder, name);
            if (size == 0)
            {
                GapDetail = GapDetailCode.DeleteParentUnavailable;
                return false;
            }
            var path = name[..size].TrimEnd('\\');
            foreach (var directory in directories)
                if (Inside(directory.Location, path))
                {
                    GapDetail = GapDetailCode.DeleteInGitMetadata;
                    return false;
                }
            return true;
        }

        static bool Inside(ReadOnlySpan<char> path, ReadOnlySpan<char> root) =>
            path.StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
            (path.Length == root.Length || path[root.Length] == '\\');
    }
}
