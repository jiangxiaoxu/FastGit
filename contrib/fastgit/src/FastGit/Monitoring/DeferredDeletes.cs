using System.Buffers;
using System.Numerics;
using System.Runtime.InteropServices;
using static System.Buffers.Binary.BinaryPrimitives;

namespace FastGit;

// A named file starts at CREATE. ReFS accumulates reasons on an open
// handle, then repeats the complete set at CLOSE. An arbitrary number of
// subsequent writes can be proved without guessing the writer or name.
// Callers bind the records to one ID and parent and verify the final loss.
internal struct RefsWrites
{
    private const uint Overwrite = 1, Extend = 2, Truncate = 4, Basic = 0x8000;
    private const uint Create = 0x100, Security = 0x800, Close = 0x80000000;
    private const uint Data = Overwrite | Extend | Truncate;
    private const FileAttributes Archive = FileAttributes.Archive;

    private enum Form : byte { None, Empty, Direct, Index, Exterior, Secured, Normal }

    private uint pending;
    private Form closed;
    private bool sparse, otherOrder;
    internal readonly bool Started => pending != 0 || closed != Form.None;
    internal readonly bool CreatingWithData => closed == Form.None && pending == (Create | Extend);
    internal readonly bool IsClosed => pending == 0 && closed is not (Form.None or Form.Secured);
    internal readonly bool EmptyCreation => IsClosed && closed == Form.Empty;
    internal bool HasData { readonly get; private set; }
    internal readonly bool Direct => IsClosed && closed == Form.Direct;
    internal readonly bool CanBeIndex => IsClosed && closed is Form.Direct or Form.Index;
    internal readonly FileAttributes Attributes =>
        closed == Form.Normal ? FileAttributes.Normal : Archive;

    // An initial record inside a write can justify looking farther back.
    // This only rules out impossible reasons or attributes. The complete
    // sequence still has to pass Accept from CREATE.
    internal static bool CouldContinue(uint reason, FileAttributes attributes)
    {
        uint flags = reason & ~Close;
        if (attributes == FileAttributes.Normal) return flags == Basic;
        if (attributes == (Archive | FileAttributes.SparseFile))
            return reason == (Create | Basic) || reason == (Create | Basic | Extend) ||
                reason == (Create | Basic | Extend | Overwrite);
        return attributes == Archive && flags != 0 &&
            ((flags & ~(Create | Data | Basic)) == 0 || flags == (Create | Extend | Security));
    }

    internal bool Accept(uint reason, FileAttributes attributes, bool special = false)
    {
        if (!Started)
        {
            if (reason != Create || attributes != Archive) return false;
            pending = Create;
            return true;
        }

        // An ACL change on the creating handle needs a separate reset to
        // normal attributes. Neither operation can establish an index.
        if (closed == Form.Normal) return false;
        if (closed == Form.Secured)
        {
            if (attributes != FileAttributes.Normal ||
                reason != (pending == 0 ? Basic : Basic | Close)) return false;
            if (pending == 0) pending = Basic;
            else
            {
                pending = 0;
                closed = Form.Normal;
            }
            return true;
        }

        if ((reason & Close) != 0)
        {
            if (pending == 0 || reason != (pending | Close) || attributes != Archive ||
                sparse && pending != (Create | Basic | Extend | Overwrite)) return false;
            // The narrower placement proofs for local subtrees and Git
            // metadata do not inherit general exterior write permissions.
            closed = (closed, pending) switch
            {
                (Form.None, Create) => Form.Empty,
                (Form.None, Create | Extend) => Form.Direct,
                (Form.None, Create | Extend | Security) => Form.Secured,
                (Form.None, Create | Extend | Overwrite | Basic) when !otherOrder => Form.Index,
                (Form.Empty, Truncate | Extend | Overwrite) when !otherOrder => Form.Index,
                _ => Form.Exterior
            };
            HasData |= (pending & Data) != 0;
            pending = 0;
            sparse = false;
            return true;
        }

        uint added = reason ^ pending;
        if ((reason & pending) != pending || !BitOperations.IsPow2(added) ||
            (pending & Security) != 0 ||
            (added & (Data | Basic)) == 0 &&
            !(special && added == Security && pending == (Create | Extend))) return false;

        // A sparse copy sets the flag before allocating data and clears
        // it at close. Do not admit an unexplained attribute transition.
        if (special && attributes == (Archive | FileAttributes.SparseFile))
        {
            if (!sparse && pending == Create && added == Basic) sparse = true;
            else if (!sparse || added != ((pending & Extend) == 0 ? Extend : Overwrite))
                return false;
        }
        else if (sparse || attributes != Archive) return false;

        otherOrder |= added == Overwrite && (pending & Extend) == 0 ||
            added == Extend && (pending & (Create | Truncate)) == 0 ||
            added == Basic && !sparse && (pending & Overwrite) == 0;
        pending = reason;
        return true;
    }
}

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

    private const uint Create = 0x100, Delete = 0x200, Security = 0x800;
    private const uint OldName = 0x1000, NewName = 0x2000, Reparse = 0x100000;
    private const uint Link = 0x10000, Close = 0x80000000;
    private const uint Creating = Create | 2, CreatingOld = Creating | OldName, CreatingNew = Creating | NewName;
    private const uint StreamChange = 0x200000, StreamExtend = StreamChange | 0x20;

    private sealed class History(long terminal, long from = 0)
    {
        private enum Stage : byte
        {
            Writing, Old, New, Renamed, Unlinked, Deleted,
            Stream, ExtendedStream, ClosedStream, ExtendedFile, ClosedFile
        }

        internal long Terminal = terminal;
        internal readonly long From = from;
        internal long Born, Placed, Unlink;
        internal UInt128 Parent;
        internal int PrefixBytes;
        internal bool Observed, VerifiedUnlink;
        private RefsWrites writes;
        private Stage stage;
        internal bool Started => Observed || writes.Started;
        internal bool Complete => Observed || stage == Stage.Deleted;
        internal bool AwaitingClose => stage == Stage.Unlinked;
        internal bool Renamed => stage == Stage.Renamed;
        internal bool RenamedOnCreate { get; private set; }
        internal bool RenamedBeforeUnlink { get; private set; }
        internal bool Empty => writes.IsClosed && !writes.HasData;
        internal bool CanBeIndex => writes.CanBeIndex;
        internal bool Direct => writes.Direct;

        internal History Copy() => (History)MemberwiseClone();

        internal void Reset()
        {
            writes = default;
            stage = Stage.Writing;
            Observed = VerifiedUnlink = RenamedBeforeUnlink = RenamedOnCreate = false;
            Born = Placed = Unlink = 0;
            Parent = 0;
        }

        internal bool CouldContinue(long usn, UInt128 parent, uint reason, FileAttributes attributes)
        {
            if (usn == Terminal)
                return parent == 0 && reason == (Delete | Close) &&
                    attributes is FileAttributes.Archive or FileAttributes.Normal;
            if (usn > Terminal || parent == 0) return false;
            if (reason == (Link | Close))
                return attributes is FileAttributes.Archive or FileAttributes.Normal;
            if (reason is OldName or NewName or CreatingOld or CreatingNew ||
                reason == (NewName | Close) || reason == (CreatingNew | Close))
                return attributes == FileAttributes.Archive;
            if (reason is StreamChange or StreamExtend || reason == (StreamExtend | Close))
                return attributes == FileAttributes.Archive;
            return RefsWrites.CouldContinue(reason, attributes);
        }

        internal bool Record(long usn, UInt128 parent, uint reason, FileAttributes attributes)
        {
            if (Complete) return false;
            if (AwaitingClose)
            {
                if (parent != 0 || usn != Terminal || reason != (Delete | Close) ||
                    attributes != writes.Attributes) return false;
                stage = Stage.Deleted;
                return true;
            }
            if (!Started)
            {
                Parent = parent;
                Born = usn;
            }
            if (parent == 0 || parent != Parent || usn >= Terminal) return false;
            if (reason == (Link | Close))
            {
                if (attributes != writes.Attributes || (RenamedOnCreate ? !Renamed :
                    stage is not (Stage.Writing or Stage.Renamed or Stage.ClosedFile) ||
                    !writes.IsClosed || !writes.HasData))
                    return false;
                RenamedBeforeUnlink = Renamed;
                stage = Stage.Unlinked;
                Unlink = usn;
                return true;
            }

            // An empty file can receive a named stream before its data.
            // Only the subsequent ordinary write supplies data evidence.
            // Do not extend the write grammar for indexes or transfers.
            if (reason == StreamChange || stage >= Stage.Stream)
            {
                if (attributes != FileAttributes.Archive) return false;
                const uint extend = 2;
                if (stage == Stage.Writing && reason == StreamChange && writes.EmptyCreation)
                    stage = Stage.Stream;
                else if (stage == Stage.Stream && reason == StreamExtend)
                    stage = Stage.ExtendedStream;
                else if (stage == Stage.ExtendedStream && reason == (StreamExtend | Close))
                    stage = Stage.ClosedStream;
                else if (stage == Stage.ClosedStream && reason == extend && writes.Accept(reason, attributes))
                    stage = Stage.ExtendedFile;
                else if (stage == Stage.ExtendedFile && reason == (extend | Close) && writes.Accept(reason, attributes))
                    stage = Stage.ClosedFile;
                else return false;
            }
            else if (stage == Stage.Writing && reason is not (OldName or CreatingOld))
            {
                if (!writes.Accept(reason, attributes, special: true)) return false;
            }
            else
            {
                // A rename before the creating handle closes retains both
                // CREATE and EXTEND. Never turn this into a direct write.
                if (stage == Stage.Writing && reason == CreatingOld && writes.CreatingWithData)
                    RenamedOnCreate = true;
                if (!RenamedOnCreate && !writes.Direct || attributes != FileAttributes.Archive)
                    return false;
                uint carried = RenamedOnCreate ? Creating : 0;
                if (stage == Stage.Writing && reason == (carried | OldName)) stage = Stage.Old;
                else if (stage == Stage.Old && reason == (carried | NewName)) stage = Stage.New;
                else if (stage == Stage.New && reason == (carried | NewName | Close)) stage = Stage.Renamed;
                else return false;
            }
            Placed = usn;
            return true;
        }

        // A sibling has the same creation and rename but loses its only
        // name directly. It cannot borrow a target's LINK or final close.
        internal bool RecordSibling(long usn, UInt128 parent, uint reason, FileAttributes attributes)
        {
            if (parent != Parent || reason == (Link | Close)) return false;
            if (reason != (Delete | Close)) return Record(usn, parent, reason, attributes);
            if (!RenamedOnCreate || !Renamed || attributes != FileAttributes.Archive) return false;
            stage = Stage.Deleted;
            return true;
        }
    }

    private readonly Dictionary<UInt128, History> files = [];
    private readonly HashSet<UInt128> parents = [];
    private HashSet<UInt128>? movedDirectories;
    private bool verifiedMoves;
    private long prefixBytes;
    private long through;
    private JournalFence.Watermark? published;
    private long retainedFrom = long.MaxValue;
    internal long First { get; private set; } = long.MaxValue;
    internal int Count => files.Count;
    internal bool MissingStart { get; private set; }
    internal bool CheckRemoved => removed != null;
    internal bool CheckMoves => movedDirectories != null;
    internal bool ExteriorOnly { get; private set; }
    internal GapDetailCode? RejectDetail { get; private set; }
    internal HashSet<string>? ScopedParents { get; private set; }
    internal bool DirectOnly => files.Count != 0 && removed == null &&
        files.Values.All(file => file.Complete && file.Direct);

    // Only after ConfirmDeletes succeeds. The history rejects any use of
    // a file ID as a parent and any record after LINK except its exact
    // terminal close. Nothing else in this drain can belong to those IDs.
    internal bool IndependentCloses(long start) => verifiedMoves && OnlyTerminals(start);

    // After IndependentCloses, check the ID omitted from the move records
    // against the original batch, including its verified physical parents.
    internal bool ExcludesWitness(UInt128 id, int count) =>
        verifiedMoves && ScopedParents == null && files.Count == count &&
        !files.ContainsKey(id) && !parents.Contains(id);

    internal bool OnlyTerminals(long start) =>
        DirectOnly &&
        files.Values.All(file => file.Unlink < start && start <= file.Terminal);

    // Unlike a close on its own, a LINK in this interval also has a
    // name-side effect. Give the boundary proof an obligation for every
    // such file, with its physical parent from the complete history.
    internal Dictionary<UInt128, UInt128>? CurrentUnlinks(long start, JournalFence.ReadBudget budget)
    {
        if (!verifiedMoves || ScopedParents == null || !DirectOnly ||
            !JournalFence.ReadBudget.CanGrow(files.Count * 192L)) return null;
        var pending = new Dictionary<UInt128, UInt128>();
        foreach (var (id, file) in files)
        {
            if (budget.Expired || file.Terminal < start) return null;
            if (file.Unlink >= start) pending.Add(id, file.Parent);
        }
        return pending.Count == 0 ? null : pending;
    }

    // The final close has no name. A direct write and either spelling
    // of an in-place rename are covered by revoking the entire parent.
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
        ExteriorOnly = false;
        removed = null;
        renameCandidates = null;
        missedCandidates = false;
        movedDirectories = null;
        verifiedMoves = false;
        RejectDetail = null;
        foreach (var file in files.Values) file.Reset();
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

    // Once the entire prefix has been consumed successfully, a rotating
    // journal need only retain the next unread byte. Keep checking every
    // intervening page, including the ID and parent vetoes in Replay.
    private bool Continuous(long start, JournalFence.Watermark end) =>
        published is { } mark && mark.Next == start && end.Covers(mark);

    internal bool Covers(JournalFence.Watermark start, JournalFence.Watermark end) =>
        through == start.Next && end.Covers(start) && Continuous(start.Next, end);

    internal bool Publish(JournalFence.Watermark start, JournalFence.Watermark end)
    {
        if (through != end.Next || !end.Covers(start) ||
            (published == null ? First < end.First : !Continuous(start.Next, end))) return false;
        // A LINK may also be a permanent new alias. Once that record
        // rolls off, only a physically verified zero-link file can wait
        // indefinitely. Actual terminal closes were checked above.
        if (published is { } mark && mark.First < end.First && First < end.First)
        {
            bool expired = false;
            foreach (var (id, file) in files)
            {
                if (file.VerifiedUnlink || file.Unlink >= end.First) continue;
                files.Remove(id);
                prefixBytes -= file.PrefixBytes;
                expired = true;
            }
            if (files.Count == 0) return false;
            if (expired)
            {
                parents.Clear();
                First = long.MaxValue;
                foreach (var file in files.Values)
                {
                    parents.Add(file.Parent);
                    First = Math.Min(First, file.From);
                }
            }
        }
        retainedFrom = Math.Min(retainedFrom, start.First);
        published = end;
        return true;
    }

    // The original replay also checks for reused IDs before CREATE.
    // Every closing file must cover its entire lookback, even when an
    // earlier group in the same cache has a longer history.
    internal long ReplayStart(long start, JournalFence.Watermark end, int distance) =>
        Math.Max(end.First, Math.Min(start, (First - distance) & ~4095L));

    // A foreground reader can only add evidence if it starts earlier
    // than the last probe. Check that the extra prefix is still retained.
    internal bool CanWidenProbe(long start, JournalFence.Watermark end, long attempted,
        JournalFence.Watermark? current)
    {
        long next = ReplayStart(start, end, JournalFence.ReadBudget.MaxHistoryBytes);
        return MissingStart && RejectDetail == null && next < attempted &&
            current is { } mark && mark.Covers(end) && mark.First <= next;
    }

    internal bool Restore(DeferredDeletes pending, long start,
        JournalFence.Watermark end, int maxHistory)
    {
        if (Count == 0 || pending.through != end.Next ||
            (pending.published == null ? pending.First < end.First : !pending.Continuous(start, end)))
            return false;
        // Advancing the retained floor cannot manufacture coverage that
        // was missing at publication, even after older files closed.
        // Every ID must also cover the oldest creation in this group.
        long floor = Math.Min(end.First, pending.retainedFrom);
        long first = ReplayStart(start, end with { First = floor }, maxHistory);
        foreach (var id in files.Keys)
        {
            if (!pending.files.TryGetValue(id, out var saved)) return false;
            first = Math.Min(first, saved.Born);
        }
        foreach (var (id, file) in files)
        {
            var saved = pending.files[id];
            if (saved.From > first || !saved.Complete ||
                saved.Terminal != file.Terminal)
                return false;
            files[id] = saved.Copy();
            parents.Add(saved.Parent);
        }
        return true;
    }

    internal DeferredDeletes? CopyExcept(DeferredDeletes? closing = null)
    {
        var copy = new DeferredDeletes { through = through, published = published, retainedFrom = retainedFrom };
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
        DeferredDeletes? closing = null, bool collectRemoved = false, long moveStart = long.MaxValue)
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
                if (ReadUInt32LittleEndian(page[60..]) != 0) return false;
                // Streams and open-handle renames need a fresh replay
                // through an actual terminal, never a prefix or live link.
                if (((reason & StreamChange) != 0 || reason is CreatingOld or CreatingNew ||
                    reason == (CreatingNew | Close)) &&
                    (!collectRemoved || file.Terminal == long.MaxValue)) return false;
                if (!file.Started && reason != Create)
                {
                    MissingStart = file.CouldContinue(usn, parent, reason, attrs);
                    return false;
                }
                if (!file.Record(usn, parent, reason, attrs))
                {
                    // A link change on the empty file can precede any rewrite.
                    if (file.Empty &&
                        reason == (Link | Close) && attrs == FileAttributes.Archive &&
                        parent == file.Parent && usn < file.Terminal)
                        RejectDetail = GapDetailCode.DeleteHistoryEmptyUnlink;
                    return false;
                }
                if (reason == StreamChange)
                {
                    if (CheckRemoved || CheckMoves) return false;
                    ExteriorOnly = true;
                }
                if (file.Terminal == long.MaxValue)
                {
                    file.PrefixBytes += size;
                    prefixBytes += size;
                }
                parents.Add(file.Parent);
            }
            else if (collectRemoved && reason == CreatingOld && attrs == FileAttributes.Archive &&
                ReadUInt32LittleEndian(page[60..]) == 0)
                RememberRename(child, parent);
            // A directory or one of its ancestors could have moved out
            // of the worktree. A boundary proof also covers older cached
            // children, so it needs moves before the first file's birth
            // in the active interval, not just those in its lifetime.
            if (parents.Count != 0 || collectRemoved && usn >= moveStart)
            {
                bool directory = (attrs & FileAttributes.Directory) != 0;
                bool knownParent = parents.Contains(child);
                // Only the bounded history read can prove a disappearing
                // parent. Prefixes, cached histories and suffixes cannot.
                if (collectRemoved && knownParent && reason == (Delete | Close) &&
                    attrs == FileAttributes.Directory && parent != 0 && parent != child &&
                    ReadUInt32LittleEndian(page[60..]) == 0 &&
                    !ExteriorOnly && (removed ??= []).TryAdd(child, new(parent)))
                    parents.Add(parent);
                // A complete history can defer an unrelated directory
                // rename until all live parents have been resolved. A
                // cached prefix or a racing suffix has no such proof.
                else if (collectRemoved && !knownParent &&
                    attrs == FileAttributes.Directory && child != 0 && parent != 0 &&
                    parent != child && ReadUInt32LittleEndian(page[60..]) == 0 &&
                    (reason is OldName or NewName || reason == (NewName | Close)))
                {
                    if (ExteriorOnly) return false;
                    movedDirectories ??= [];
                    if (!JournalFence.ReadBudget.CanGrow((movedDirectories.Count + 1L) * 64))
                        return false;
                    movedDirectories.Add(child);
                }
                else if (directory && (reason & (OldName | NewName | Reparse)) != 0 ||
                    knownParent && (!directory || (reason & (Create | Delete | Link)) != 0))
                {
                    if (knownParent)
                        RejectDetail = GapDetailCode.DeleteHistoryParentChanged;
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

    internal bool Confirm(Func<UInt128, bool> resolve,
        List<(string Location, FileIdentity Id)>? batch = null,
        Func<string, FileIdentity?>? identify = null)
    {
        verifiedMoves = false;
        if (files.Count == 0 || removed != null ||
            !files.Values.All(file => file.Complete && !file.RenamedOnCreate) ||
            !parents.All(resolve)) return false;
        if (movedDirectories == null) return true;
        // Every parent needs its canonical path from OpenFileById.
        // A metadata proof alone cannot exclude an ancestor move.
        if (identify == null || batch == null || batch.Count != parents.Count) return false;
        var remaining = new HashSet<UInt128>(parents);
        HashSet<string>? checkedPaths = batch.Count > 1 ? new(StringComparer.Ordinal) : null;
        ulong volume = batch[0].Id.Volume;
        foreach (var (location, id) in batch)
            if (id.Volume != volume || !remaining.Remove(id.Id) ||
                !DirectoryAncestry.Unmoved(location, id, movedDirectories, identify, checkedPaths))
                return false;
        verifiedMoves = true;
        return true;
    }

    // The active drain has already been read under this same deadline.
    // Only the extra lookback (rounded down to a 4 KiB boundary) counts
    // against the history window. A suffix is a separate bounded read.
    internal static bool WithinHistory(long first, long start, long end, int maxHistory) =>
        first >= 0 && first <= start && start < end && start - first <= maxHistory + 4095L;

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

    internal readonly record struct Replacement(UInt128 Id, long Born, long Placed,
        long Unlink, long Terminal);

    internal Replacement? IndexReplacement(UInt128 parent)
    {
        if (Count != 1 || CheckMoves || CheckRemoved) return null;
        var (id, file) = files.First();
        return file.Parent == parent && file.Complete && file.Direct && file.RenamedBeforeUnlink
            ? new(id, file.Born, file.Placed, file.Unlink, file.Terminal) : null;
    }

    internal void ForgetIndexes(IndexObservations observed)
    {
        foreach (var id in files.Keys) observed.Forget(id);
    }

    // An older metadata unlink and a more recent index replacement
    // may close together. Each ID needs its own independent proof.
    internal bool KnownMetadata(FileIdentity parent, InitialUnlinks? initial,
        JournalFence.Watermark end, IndexUnlinks? observed = null, FileIdentity? current = null)
    {
        if (ExteriorOnly) return false;
        bool found = false;
        foreach (var (id, file) in files)
        {
            if (file.Parent != parent.Id) continue;
            if (!file.Complete || !file.CanBeIndex) return false;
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
        Watermark end, byte[] buffer, ref ReadBudget budget, DeferredDeletes? pending,
        bool allowScoped, bool requireMoveHistory, bool largeRead, out bool probeRetry)
    {
        var read = new DeleteRead(deletes.Count, pending?.Count ?? 0, start, end);
        bool verified = VerifyDeletes(deletes, start, end, buffer, ref budget,
            pending, allowScoped, requireMoveHistory, largeRead, read, out probeRetry);
        if (GapDetail == GapDetailCode.DeleteHistoryTimeLimit) read.Stage = "timeout";
        LastDeletes = read.Result;
        if (verified && read.IndexStage != null)
            confirmedIndex = read.Result with { Stage = read.IndexStage };
        return verified;
    }

    private bool VerifyDeletes(DeferredDeletes deletes, long start,
        Watermark end, byte[] buffer, ref ReadBudget drain, DeferredDeletes? pending,
        bool allowScoped, bool requireMoveHistory, bool largeRead, DeleteRead read, out bool probeRetry)
    {
        probeRetry = false;
        GapDetail = GapDetailCode.DeleteHistoryIncomplete;
        if (VolumeFormat != "ReFS") return false;
        int maxHistory = drain.BeginHistory();
        // Local functions capture this copy. Commit its new deadline
        // only if the final read actually reaches an earlier page.
        var budget = drain;
        var local = allowScoped ? deletes : null;
        List<(string Location, FileIdentity Id)>? batch = deletes.Count > 1 ? [] : null;
        bool witnessed = false;
        long previous = -1;
        var proof = IndexProof.None;
        if (indexObservations is { } observations &&
            deletes.RestoreIndexes(observations, end, out long unlink))
        {
            witnessed = true;
            if (!Confirm(Math.Min(start, unlink))) return false;
            return FromMemory();
        }
        // Saved file histories start at CREATE and do not retain earlier
        // directory moves. The combined boundary needs the full interval.
        if (!requireMoveHistory && pending != null && deletes.RestoreWindow(pending, start, end, maxHistory))
        {
            if (!Confirm(Math.Max(pending.First, end.First))) return false;
            return FromMemory();
        }
        var began = budget.Elapsed;
        Span<int> distances = [DeferredDeletes.Recent, DeferredDeletes.Earlier, maxHistory, 0];
        for (int i = 0; i < distances.Length; i++)
        {
            if (i == distances.Length - 1)
            {
                int estimate = budget.EstimateDeleteHistory(read.Bytes, began,
                    deletes.First - end.First, end.Next - deletes.First);
                if (estimate <= maxHistory) break;
                distances[i] = maxHistory = estimate;
            }
            // The drain can already span several lookback windows.
            // Only retry a missing birth if the next read reaches farther.
            long first = deletes.ReplayStart(start, end, distances[i]);
            if (first == previous) continue;
            if (i == distances.Length - 1) drain = budget;
            previous = first;
            read.Begin(first);
            read.Stage = "replay";
            deletes.Rewind();
            if (!Replay(first, end.Next, collectRemoved: true))
            {
                if (deletes.MissingStart && first != end.First) continue;
                if (deletes.MissingStart) read.Stage = "missing";
                return false;
            }
            if (!deletes.CheckRemoved)
            {
                bool confirmed = Confirm(first);
                probeRetry = proof == IndexProof.Defer;
                return confirmed;
            }
            read.Stage = "parent";
            GapDetail = GapDetailCode.DeleteHistoryParentChanged;
            if (!InBudget() || _layout == null || FileIdentity.At(_root) is not { } root ||
                _layout.InputAnchors(root.Volume) is not { } anchors) return false;
            if (!deletes.VerifyRemovedParents(first, start, end, budget, maxHistory, anchors, Read,
                ConfirmExterior, () => Query(_volume), out bool timedOut))
            {
                if (timedOut) GapDetail = GapDetailCode.DeleteHistoryTimeLimit;
                else if (deletes.MissingStart && first != end.First) continue;
                else if (deletes.MissingStart) read.Stage = "missing";
                return false;
            }
            GapDetail = null;
            read.Stage = "verified";
            return true;
        }
        // The start of the unlink predates this read's history budget.
        read.Stage = "window";
        GapDetail = GapDetailCode.DeleteHistoryWindowExhausted;
        probeRetry = maxHistory < ReadBudget.MaxHistoryBytes &&
            deletes.CanWidenProbe(start, end, previous, Query(_volume));
        return false;

        bool FromMemory()
        {
            read.Reused = deletes.Count;
            read.Stage = "memory";
            return true;
        }

        ReadOnlyMemory<byte> Read(long position)
        {
            if (!ReadPage(_volume, end.Journal, position, buffer.AsSpan(0, PageSize), out int size))
            {
                read.Stage = "read";
                return default;
            }
            read.Bytes += size - 8;
            return buffer.AsMemory(0, size);
        }

        // Resolve every parent by ID first, then compare the entire
        // batch with one reading of the Git and input directories.
        bool CheckBatch(DeferredDeletes? scoped) =>
            batch is not { Count: > 0 } || InBudget() &&
            CheckDeleteScope(CollectionsMarshal.AsSpan(batch), scoped);

        bool ConfirmExterior(HashSet<UInt128> survivors)
        {
            foreach (var parent in survivors)
                if (!InBudget() || !ResolveDeleteParent(parent, batch)) return false;
            return CheckBatch(null);
        }

        bool Confirm(long first)
        {
            read.Stage = "parent";
            if (deletes.CheckMoves)
            {
                GapDetail = GapDetailCode.DeleteHistoryDirectoryRename;
                batch ??= [];
            }
            if (!deletes.Confirm(ConfirmParent, batch, deletes.CheckMoves ? Identify : null) ||
                !CheckBatch(deletes.ExteriorOnly ? null : local)) return false;

            // The name returned by OpenFileById must still be covered
            // by the history, including ancestor renames. Check records
            // appended during resolution without advancing the real cursor.
            // A newly sampled successor needs a quiet suffix: the normal
            // replay follows the old file, not that successor.
            read.Stage = "suffix";
            if (Query(_volume) is not { } mark || !mark.Covers(end) ||
                mark.First > first || mark.Next != end.Next &&
                (proof != IndexProof.None || !Replay(end.Next, mark.Next) ||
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
            read.Stage = "verified";
            read.IndexStage = proof switch
            {
                IndexProof.Sampled => "index sampled",
                IndexProof.Named => "index named",
                _ => null
            };
            return true;
        }

        FileIdentity? Identify(string path) => InBudget() ? FileIdentity.At(path) : null;

        bool ConfirmParent(UInt128 id)
        {
            if (!InBudget()) return false;
            if (deletes.ExteriorOnly) return ResolveDeleteParent(id, batch);
            if (witnessed)
            {
                var directory = new FileIdentity(indexObservations!.Volume, id);
                if (IndexIn(directory, metadataOnly: false) is not { } next ||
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
                var parent = new FileIdentity(initial.Volume, id);
                if (deletes.KnownMetadata(parent, initial, end) &&
                    (FileIdentity.At(_layout.GitDir) == parent ||
                     _layout.CommonDir != _layout.GitDir &&
                     FileIdentity.At(_layout.CommonDir) == parent))
                    return true;
            }
            if (ResolveDeleteParent(id, batch, local)) return true;
            if (batch != null || GapDetail != GapDetailCode.DeleteInGitMetadata) return false;
            proof = VerifyIndexClose(deletes, id, previous, end, budget, largeRead);
            return proof is IndexProof.Sampled or IndexProof.Named;
        }

        bool InBudget()
        {
            if (!budget.Expired) return true;
            GapDetail = GapDetailCode.DeleteHistoryTimeLimit;
            return false;
        }

        bool Replay(long position, long through, bool collectRemoved = false)
        {
            if (collectRemoved
                ? !DeferredDeletes.WithinHistory(position, start, through, maxHistory)
                : through - position > maxHistory + 1024 * 1024)
            {
                GapDetail = GapDetailCode.DeleteHistorySpanLimit;
                return false;
            }
            while (position < through)
            {
                if (!InBudget()) return false;
                var page = Read(position);
                if (page.IsEmpty) return false;
                if (!deletes.Replay(page.Span, ref position, through,
                    collectRemoved: collectRemoved, moveStart: requireMoveHistory ? start : long.MaxValue))
                {
                    if (collectRemoved) read.Stage = "mismatch";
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
        DeferredDeletes? deletes, TransientScope? transient = null)
    {
        if (!OutsideMetadata(_layout!.GitDir, parents) ||
            _layout.CommonDir != _layout.GitDir && !OutsideMetadata(_layout.CommonDir, parents))
            return false;
        foreach (ref var parent in parents)
        {
            if (Inside(parent.Location, _root) &&
                (!(deletes?.TryScope(_root, parent.Location, parents.Length) ??
                    transient?.TryScope(_root, parent.Location, parent.Id.Id) ?? false) ||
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
