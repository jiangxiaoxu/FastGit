using System.Buffers;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using static System.Buffers.Binary.BinaryPrimitives;

namespace FastGit;

// USN 只补充 DirectoryWatch. NTFS 可能合并同一文件在关闭前的多次写入.
internal sealed unsafe partial class JournalFence : IDisposable
{
    private const uint QueryJournal = 0x900f4;
    private const uint ReadUnprivilegedJournal = 0x903ab;
    private const int BackupSemantics = 0x02000000;
    private const FileShare ShareAll = FileShare.ReadWrite | FileShare.Delete;
    internal const int PageSize = 64 * 1024;
    private const int BasePages = 4;
    private const int InlineParents = 128;

    private readonly SafeFileHandle _volume;
    private readonly string _root;
    private readonly RepositoryLayout? _layout;
    private string? volumeFormat;
    private Watermark? _cursor;
    private ImportedDirectories? capture;
    private Action<UInt128, UInt128, uint>? indexObserver;
    private WriteBatch? dataWrites;
    private LfsSnapshots? snapshots;
    private DeferredDeletes? deferred;
    private DeferredDeletes? pendingDeletes;
    private InitialUnlinks? initialUnlinks;
    private NtfsDeletes? pendingNtfs;
    private NtfsDeletes.Destination? ntfsDestination;
    private bool scanProbe;
    private readonly OutsideDirectories outside = new();
    private (UInt128 Id, bool Extended)? deniedParent;

    public bool RetryLater { get; private set; }
    internal long RecoveredDeletes { get; private set; }
    internal long RecoveredDeletesFromMemory { get; private set; }
    internal int CachedOutsideParents => outside.Count;
    internal long OutsideParentHits { get; private set; }
    internal long TransientDirectories { get; private set; }
    internal long NtfsUnlinks { get; private set; }
    internal long NtfsUnlinksFromHistory { get; private set; }
    public bool LinksChanged { get; private set; }
    public string? GapDetail { get; private set; }
    internal long Batch { get; private set; }

    public const string DeletedDirectory =
        "USN ambiguous or deleted worktree directory";
    internal enum PageError { Invalid, MissingParent, ParentLimit }
    internal enum RewriteStage : byte { None, Closed, FileRemoved, TreeRemoved }
    internal readonly record struct DeletedTree(string Parent, int Count,
        int Roots = 1, int Created = 0)
    {
        public string? RemovedRoot { get; init; }
        public bool Rewritten { get; init; }
        public string Scope => RemovedRoot ?? Parent;
    }
    internal readonly record struct FileWrite(string Parent, UInt128 Child,
        UInt128 ParentId, bool Extended);

    internal struct FileEdits
    {
        public FileWrite? DataWrite;
        public FileWrite? RuleWrite;
        public bool WorktreeLinksChanged;
        public HashSet<UInt128>? Written;
        public bool Incomplete;
    }

    // Each parent keeps an index into one bounded list for the drain.
    // A retry can resolve the same parents again. Do not publish IDs
    // for parents that turn out to be outside the worktree.
    internal sealed class WriteBatch
    {
        internal const int Limit = 256 * 1024;
        private readonly List<(UInt128 Child, int Previous)> writes = [];

        internal int Record(int head, UInt128 child)
        {
            if (head < 0 || child == 0) return -1;
            if (head != 0 && writes[head - 1].Child == child) return head;
            if (writes.Count == Limit) return -1;
            writes.Add((child, head));
            return writes.Count;
        }

        internal void Collect(int head, ref FileEdits edits)
        {
            if (head < 0) edits.Incomplete = true;
            while (head > 0)
            {
                var entry = writes[head - 1];
                (edits.Written ??= []).Add(entry.Child);
                head = entry.Previous;
            }
        }
    }

    // Keep the original small batch even on slow volumes. A large
    // foreground read can spend longer on a busy volume to avoid a full
    // scan. Leave room for the rest of a 50 ms writer probe otherwise.
    internal struct ReadBudget(TimeProvider clock, bool largeRead = false)
    {
        private const int LargeReadMs = 40;
        private readonly long started = clock.GetTimestamp();
        private int pages, limitMs;

        public readonly bool Extended => limitMs != 0;
        public readonly bool Expired => Extended &&
            clock.GetElapsedTime(started) >= TimeSpan.FromMilliseconds(limitMs);

        public bool TryBeginPage()
        {
            if (++pages > BasePages) Extend(busy: true);
            return !Expired;
        }

        // A directory deletion race alone keeps its short deadline. Never
        // restart or lengthen a deadline already in effect.
        public void Extend(bool busy = false)
        {
            if (!Extended) limitMs = busy && largeRead ? LargeReadMs : 12;
        }

        public int BeginHistory()
        {
            Extend(busy: true);
            return (limitMs == LargeReadMs ? 16 : 8) * 1024 * 1024;
        }
    }

    internal readonly record struct Watermark(ulong Journal, long First, long Next)
    {
        public bool Covers(Watermark previous) =>
            Journal == previous.Journal && First <= previous.Next && previous.Next <= Next;

        // A read can return records appended after the first query.
        // Confirm coverage, but never skip unread records from the
        // second query.
        public Watermark? ReadThrough(long position, Watermark? current) =>
            current is { } latest && latest.Covers(this) &&
            Next <= position && position <= latest.Next
                ? latest with { Next = position } : null;
    }

    // The unprivileged journal has IDs but no names. Preserve evidence
    // for the watch to match even after a whole directory has vanished.
    internal readonly record struct TreeEdits
    {
        public int Removed { get; init; }
        public int Direct { get; init; }
        public int Created { get; init; }
        public UInt128 Pending { get; init; }
        public bool Unsafe { get; init; }

        public TreeEdits Record(UInt128 child, uint reason,
            FileAttributes attributes)
        {
            const uint create = 0x100, delete = 0x200, close = 0x80000000;
            const uint data = 0x7; // overwrite, extend, truncate
            if (Unsafe) return this;
            if (child != 0 &&
                (attributes & FileAttributes.ReparsePoint) == 0)
            {
                if (reason == (delete | close) && Pending == 0)
                    return this with
                    {
                        Removed = Removed + 1, Direct = Direct + 1
                    };
                // A short-lived file can report CREATE several times
                // while open. Count its final CREATE|CLOSE only once.
                if ((reason & create) != 0 &&
                    (Pending == 0 || Pending == child) &&
                    (reason & ~(create | data | close)) == 0)
                    return (reason & close) == 0
                        ? this with { Pending = child }
                        : this with { Pending = 0, Created = Created + 1 };
            }
            return this with { Unsafe = true };
        }

        public TreeEdits Merge(TreeEdits nested) => this with
        {
            Removed = Removed + nested.Removed,
            Created = Created + nested.Created,
            Unsafe = Unsafe || nested.Unsafe || nested.Pending != 0
        };
    }

    internal readonly record struct ParentId(UInt128 Value, bool Extended)
    {
        public (UInt128, bool) Key => (Value, Extended);
        public bool DeletedSubtree { get; init; }
        public TreeEdits Edits { get; init; }
        public UInt128 FirstChild { get; init; }
        public bool Ambiguous { get; init; }
        public bool DataWrite { get; init; }
        public bool RuleWrite { get; init; }
        public bool FileLinkChanged { get; init; }
        public int WriteHead { get; init; }
        public RewriteStage Rewrite { get; init; }

        public bool SameFile(UInt128 child, FileAttributes attributes)
        {
            const FileAttributes special = FileAttributes.Directory |
                FileAttributes.ReparsePoint | FileAttributes.Device;
            return child != 0 && child != Value && child == FirstChild &&
                (attributes & special) == 0;
        }

        // Metadata has its own rules for maintenance and cookie traffic.
        public bool BlocksRenewal(string parent) =>
            (FirstChild == 0 || Ambiguous) && parent != ".git" &&
            !parent.StartsWith(".git/", StringComparison.Ordinal);
    }

    // A cleanup can remove a directory and then its parent between
    // successive lookups. Follow at most two such races. Once an ID
    // closes, seeing it again in either role invalidates the proof.
    internal sealed class DeletionRace(ParentId id)
    {
        private (UInt128, bool) current = (id.Value, id.Extended);
        private (UInt128, bool)? previous;
        private bool closed, conflict;

        internal bool Complete => closed && !conflict;

        internal bool TryNext(ParentId next)
        {
            if (!Complete || previous != null) return false;
            previous = current;
            current = (next.Value, next.Extended);
            closed = false;
            return true;
        }

        internal void Observe(ParentId parent, ParentId child, bool directoryDeleted)
        {
            var parentId = (parent.Value, parent.Extended);
            var childId = (child.Value, child.Extended);
            if (previous == parentId || previous == childId ||
                closed && (current == parentId || current == childId))
                conflict = true;
            else if (current == childId)
            {
                if (directoryDeleted) closed = true;
                else conflict = true;
            }
        }
    }

    // Keep one complete batch, including deletion chains spanning pages.
    // The shortest aligned V2 record is 64 bytes. Reserve for the whole
    // page before parsing so that no partial page has to be replayed.
    internal ref struct ParentBatch(Span<ParentId> initial)
    {
        private const int ShortestRecord = 64;
        internal const int Limit = 64 * 1024;
        private Span<ParentId> storage = initial;
        private ParentId[]? rented;
        private Dictionary<(UInt128, bool), int>? positions;
        private int count;
        private DeletionRace? race;

        public readonly ReadOnlySpan<ParentId> Items => storage[..count];

        // Only an explicit directory deletion can remove the failed ID
        // from this batch. A later successful open is not sufficient.
        public readonly bool CanResolve => race == null || race.Complete;

        public bool TryFollowDeletion(ParentId id, ref ReadBudget budget)
        {
            if (FindId(Items, id, positions) < 0) return false;
            if (race == null) race = new(id);
            else if (!race.TryNext(id)) return false;
            budget.Extend();
            return true;
        }

        public bool Append(scoped ReadOnlySpan<byte> page, ref long position,
            ref ReadBudget budget, out PageError error,
            JournalFence? source = null, Action<UInt128>? observeFile = null)
        {
            int possible = count + (page.Length - 8) / ShortestRecord;
            int capacity = Math.Min(possible, Limit);
            if (capacity > storage.Length)
            {
                var next = ArrayPool<ParentId>.Shared.Rent(capacity);
                Items.CopyTo(next);
                ReleaseStorage();
                rented = next;
                storage = next.AsSpan(0, Math.Min(next.Length, Limit));
            }
            // Index only batches that can outgrow the inline table. A page
            // can repeat one parent many times, so size by actual IDs.
            if (possible > InlineParents && positions == null)
            {
                positions = new(count);
                for (int i = 0; i < count; i++)
                    positions.Add(storage[i].Key, i);
            }
            return ParsePage(page, ref position, storage, ref count,
                ref budget, out error, source, observeFile, race, positions);
        }

        private void ReleaseStorage()
        {
            if (rented == null) storage.Clear();
            else ArrayPool<ParentId>.Shared.Return(rented, clearArray: true);
            storage = default;
            rented = null;
        }

        public void Dispose()
        {
            ReleaseStorage();
            positions = null;
            count = 0;
            race = null;
        }
    }

    private JournalFence(SafeFileHandle volume, string root, Watermark cursor,
        RepositoryLayout? layout)
    {
        _volume = volume;
        _root = root;
        _cursor = cursor;
        _layout = layout;
    }

    public static JournalFence? TryOpen(string root, RepositoryLayout? layout = null,
        InitialUnlinks? initial = null)
    {
        if (!OperatingSystem.IsWindows() || Path.GetPathRoot(root) is not { Length: 3 } drive ||
            GetDriveTypeW(drive) != DriveType.Fixed)
            return null;

        // 两端均按句柄取得规范路径, 避免盘符别名或不同卷导致漏报.
        using var directory = CreateFileW(root, 0, ShareAll, 0, FileMode.Open, BackupSemantics, 0);
        Span<char> path = stackalloc char[4096];
        int length = ReadPath(directory, path);
        if (!path[..length].StartsWith(@"\\?\" + drive, StringComparison.OrdinalIgnoreCase))
            return null;
        string canonical = path[..length].TrimEnd('\\').ToString();

        // 打开卷根目录, 不需要管理员权限. 能查询水位不代表支持无特权读取.
        var volume = CreateFileW(drive, 0, ShareAll, 0, FileMode.Open, BackupSemantics, 0);
        if (!volume.IsInvalid && Query(volume) is { } mark &&
            ReadPage(volume, mark.Journal, mark.Next, stackalloc byte[1024], out _))
            return new JournalFence(volume, canonical, mark, layout) { initialUnlinks = initial };
        volume.Dispose();
        return null;
    }

    public void Dispose()
    {
        TakeJournalCache()?.Dispose();
        _volume.Dispose();
    }

    private string? VolumeFormat => _layout == null ? null :
        volumeFormat ??= GetVolumeFormat(_layout.Root);

    internal static string? GetVolumeFormat(string root)
    {
        try { return new DriveInfo(root).DriveFormat; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    internal bool Watches(string root) =>
        FileIdentity.At(_root) is { } id && FileIdentity.At(root) == id;

    // Keep this evidence local to one scan. The next periodic check can
    // retry a denied parent even if no new records appeared. A different
    // or inconclusive result cannot keep retrying an unchanged range.
    internal struct ScanProgress
    {
        private long through;
        private (UInt128 Id, bool Extended)? denied;

        public readonly bool NeedsCheck(long next) => next != through || denied != null;

        public bool Confirm(long next, (UInt128 Id, bool Extended)? current)
        {
            bool repeated = current != null && current == denied && next >= through;
            denied = next != through && !repeated ? current : null;
            through = next;
            return repeated;
        }
    }

    // A long scan may be invalid before it finishes. Read from the same
    // starting point in an independent fence. Never advance the real
    // cursor or consume notifications, including on a successful probe.
    internal string? ScanGap(string root, ref ScanProgress progress, LfsSnapshots? lfs)
    {
        if (_cursor is not { } start || Query(_volume) is not { } end)
        {
            progress = default;
            return null;
        }
        if (!end.Covers(start)) return "USN journal discontinuity";
        if (end.Next == start.Next || !progress.NeedsCheck(end.Next)) return null;
        using var probe = TryOpen(root, _layout, initialUnlinks);
        if (probe == null || probe._root != _root)
        {
            progress.Confirm(end.Next, null);
            return null;
        }
        probe._cursor = start;
        probe.pendingDeletes = pendingDeletes?.CopyExcept();
        probe.pendingNtfs = pendingNtfs;
        probe.ntfsDestination = ntfsDestination;
        probe.scanProbe = true;
        var issue = probe.Drain([], out _, out _, out _, lfs: lfs?.ForProbe());
        // The last handle may close before the real drain. Preserve only
        // the proof for the exact rename, not any progress or notifications.
        if (issue == null) pendingNtfs = probe.pendingNtfs;
        if (progress.Confirm(end.Next, probe.deniedParent))
        {
            RetryLater = true;
            GapDetail = probe.GapDetail;
            return issue;
        }
        if (!StopsScan(issue, probe.GapDetail)) return null;
        if (issue == "USN parent limit") RetryLater = true;
        GapDetail = probe.GapDetail;
        return issue;
    }

    // Fixed capacities apply to the final read too. Its longer history
    // and time budgets can still resolve a short probe's other limits.
    internal static bool StopsScan(string? issue, string? detail) => issue switch
    {
        "USN parent limit" or "USN journal discontinuity" => true,
        "USN missing parent" => detail is not ("delete history time limit" or
            "delete history span limit" or "delete history changed" or
            "delete history window exhausted"),
        DeletedDirectory => detail == "mixed deletion",
        _ => false
    };

    // A non-null result requires a fresh baseline. Do not report the
    // names or file IDs of other directories on the volume.
    public string? Drain(HashSet<string> directories, out bool ambiguous,
        out List<DeletedTree>? deleted, out FileEdits edits,
        ImportedDirectories? imports = null,
        Action<UInt128>? observeFile = null,
        Action<UInt128, UInt128, uint>? observeIndex = null,
        IgnoredDirectories? ignored = null, LfsSnapshots? lfs = null,
        bool largeRead = false, GitMetadataBatch? gitChanges = null)
    {
        Batch++;
        using var preview = TakeJournalCache();
        deniedParent = null;
        LinksChanged = false;
        GapDetail = null;
        imports?.Begin();
        ambiguous = false;
        deleted = null;
        edits = default;
        // Publish pending histories only with a successful cursor advance.
        var pending = pendingDeletes;
        pendingDeletes = null;
        var previous = _cursor;
        _cursor = Query(_volume);
        if (previous is not { } start || _cursor is not { } end ||
            !end.Covers(start))
        {
            outside.Clear();
            pendingNtfs = null;
            ntfsDestination = null;
            return "USN journal discontinuity";
        }
        if (pending != null && pending.First < end.First) pending = null;
        if (pendingNtfs?.First < end.First) pendingNtfs = null;
        if (ntfsDestination is { } seed && (!seed.CoveredBy(start) || !seed.CoveredBy(end)))
            ntfsDestination = null;
        if (start.Next == end.Next)
        {
            pendingDeletes = pending;
            return null;
        }

        var parents = new ParentBatch(stackalloc ParentId[InlineParents]);
        var prefix = new DeferredDeletes.Prefix();
        byte[] buffer = ArrayPool<byte>.Shared.Rent(PageSize);
        bool complete = false;
        try
        {
            capture = imports;
            indexObserver = observeIndex;
            snapshots = lfs;
            var budget = new ReadBudget(TimeProvider.System, largeRead);
            var changed = new List<string>();
            long position = start.Next;
            while (true)
            {
                while (position < end.Next)
                {
                    if (!budget.TryBeginPage()) return TimeLimit();
                    if (!ReadDrainPage(preview, start, end, position,
                        buffer.AsSpan(0, PageSize), out int size))
                        return "USN read failed";
                    long before = position;
                    var page = buffer.AsSpan(0, size);
                    if (!parents.Append(page, ref position,
                        ref budget, out var pageError, this, observeFile))
                    {
                        if (budget.Expired) return TimeLimit();
                        RetryLater = pageError == PageError.ParentLimit;
                        return pageError switch
                        {
                            PageError.ParentLimit => "USN parent limit",
                            PageError.MissingParent => "USN missing parent",
                            _ => "USN invalid page"
                        };
                    }
                    // Only ReFS can use a saved prefix for a parentless
                    // close. Leave ordinary single-page reads untouched.
                    if (before == start.Next && (position < end.Next || LinksChanged) &&
                        VolumeFormat != "ReFS")
                        prefix.Dispose();
                    if (pending != null && !pending.Continue(page, before, position, deferred))
                    {
                        pending = null;
                        prefix.Dispose();
                    }
                    else if (_layout != null)
                        pending = prefix.Remember(page, before, position, position < end.Next,
                            LinksChanged, pending);
                }

                // Recheck extended reads even on an exact page boundary.
                if (budget.Expired) return TimeLimit();
                var consumed = end;
                if (budget.Extended || position > end.Next)
                {
                    if (start.ReadThrough(position, Query(_volume))
                        is not { } confirmed)
                        return "USN journal discontinuity";
                    consumed = confirmed;
                }

                if (!parents.CanResolve)
                {
                    GapDetail = "transient deletion unconfirmed";
                    return "USN parent open failed: 87";
                }

                var error = Resolve(parents.Items, buffer, ref budget, changed,
                    LinksChanged ? null : ignored, gitChanges,
                    start, consumed, out int outsideHits, out int transient,
                    out var ntfs,
                    out var uncertain, out var candidate, out var vanished,
                    out var files);
                if (error == null)
                {
                    if (deferred != null)
                    {
                        if (!ConfirmDeletes(deferred, start.Next, consumed, buffer, budget, pending))
                            return "USN missing parent";
                        RecoveredDeletes += deferred.Count;
                        pending = pending?.CopyExcept(deferred);
                    }
                    _cursor = consumed;
                    if (pending != null && pending.First >= consumed.First)
                        pendingDeletes = pending;
                    ambiguous = uncertain;
                    deleted = candidate;
                    if (changed.Count != 1)
                        files.DataWrite = files.RuleWrite = null;
                    edits = files;
                    directories.UnionWith(changed);
                    capture?.Complete(this);
                    OutsideParentHits += outsideHits;
                    TransientDirectories += transient;
                    ntfsDestination = ntfs.Verified ?? ntfsDestination;
                    NtfsUnlinks += ntfs.Unlinks;
                    NtfsUnlinksFromHistory += ntfs.FromHistory;
                    complete = true;
                    return null;
                }
                // ReFS can report ERROR_INVALID_PARAMETER for a parent
                // deleted between the read and OpenFileById. Each
                // continuous suffix requires a fresh parent map.
                if (vanished is not { } id ||
                    !parents.TryFollowDeletion(id, ref budget))
                    return error;
                // Never retain a partial parent map across a retry.
                capture = null;
                outside.Clear();
                gitChanges?.ResetParents();
                if (budget.Expired) return TimeLimit();
                if (Query(_volume) is not { } latest ||
                    !latest.Covers(start) || latest.Next < position)
                    return "USN journal discontinuity";
                if (latest.Next == position) return error;
                end = latest;
                GapDetail = null;
                changed.Clear();
            }
        }
        finally
        {
            if (!complete)
            {
                outside.Clear();
                pendingNtfs = null;
                ntfsDestination = null;
            }
            capture = null;
            indexObserver = null;
            dataWrites = null;
            snapshots = null;
            deferred = null;
            prefix.Dispose();
            parents.Dispose();
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private string? Resolve(ReadOnlySpan<ParentId> parents, byte[] buffer,
        ref ReadBudget budget, List<string> changed, IgnoredDirectories? ignored,
        GitMetadataBatch? gitChanges,
        Watermark start, Watermark end, out int outsideHits, out int transient,
        out NtfsDeletes.Recovery ntfs,
        out bool ambiguous,
        out List<DeletedTree>? candidate, out ParentId? vanished,
        out FileEdits files)
    {
        outsideHits = 0;
        transient = 0;
        ntfs = default;
        List<ParentId>? missing = null;
        UInt128 unlinkTarget = 0;
        ambiguous = false;
        candidate = null;
        vanished = null;
        files = default;
        var path = MemoryMarshal.Cast<byte, char>(buffer.AsSpan(0, PageSize));
        foreach (ParentId id in parents)
        {
            if (budget.Expired) return TimeLimit();
            if (outside.Contains(id))
            {
                capture?.Locate(id, null);
                outsideHits++;
                continue;
            }
            using var directory = OpenById(id.Value, id.Extended);
            if (directory.IsInvalid)
            {
                const int accessDenied = 5, invalidParameter = 87;
                int error = Marshal.GetLastPInvokeError();
                if (error == accessDenied && id.Extended && !id.DeletedSubtree &&
                    unlinkTarget == 0)
                {
                    // Keep the first access error if a later parent
                    // includes the same unlink in a deleted subtree.
                    budget.Extend();
                    if (ConfirmNtfsDeletes(id.Value, start, end, buffer, budget, out ntfs))
                    {
                        unlinkTarget = id.Value;
                        capture = null;
                        continue;
                    }
                }
                if (error == invalidParameter)
                {
                    GapDetail = TransientBlocker(id, missing?.Count ?? 0);
                    if (GapDetail == null)
                    {
                        // The file may have been created before this read.
                        // Recheck all vanished directories in one replay.
                        budget.Extend();
                        (missing ??= []).Add(id);
                        continue;
                    }
                    vanished = id;
                }
                RetryLater = error == accessDenied;
                if (error == accessDenied) deniedParent = (id.Value, id.Extended);
                return $"USN parent open failed: {error}";
            }
            int length = ReadPath(directory, path);
            if (length == 0) return "USN parent path unavailable";
            int before = changed.Count;
            if (!CollectDirectory(_root, path[..length], changed,
                id, ref candidate, ignored))
            {
                if (!path[..length].StartsWith(_root, StringComparison.Ordinal))
                    GapDetail = "directory casing";
                else if (path[..length].TrimEnd('\\').Length == _root.Length)
                    GapDetail = "root deletion";
                else if (id.Rewrite == RewriteStage.TreeRemoved)
                    GapDetail = "unverified ignored root";
                else
                    GapDetail = id.Edits.Unsafe ? "mixed deletion" : "incomplete deletion";
                return DeletedDirectory;
            }
            capture?.Locate(id, changed.Count == before ? null : changed[^1]);
            if (changed.Count != before && gitChanges != null &&
                changed[^1].StartsWith(".git/", StringComparison.Ordinal))
                gitChanges.Locate(changed[^1], id);
            if (changed.Count == before &&
                path[..length].StartsWith(_root.AsSpan(0, 6), StringComparison.OrdinalIgnoreCase))
                outside.Remember(id);
            // A deletion needs stronger proof from the watch below.
            // Keep unrelated ambiguity separate from that decision.
            if (changed.Count == before || id.DeletedSubtree) continue;
            string parent = changed[^1];
            if (id.BlocksRenewal(parent)) ambiguous = true;
            const StringComparison cmp = StringComparison.OrdinalIgnoreCase;
            if (parent.Equals(".git", cmp) || parent.StartsWith(".git/", cmp))
                continue;
            files.WorktreeLinksChanged |= id.FileLinkChanged;
            dataWrites?.Collect(id.WriteHead, ref files);
            if (before == 0 && id.RuleWrite)
                files.RuleWrite = new(parent, id.FirstChild, id.Value, id.Extended);
            if (before == 0 && id.DataWrite && !id.Ambiguous && parent.Length != 0)
                files.DataWrite = new(parent, id.FirstChild, id.Value, id.Extended);
        }
        if (missing != null)
        {
            if (!ConfirmTransientDirectories(missing, start, end, buffer, budget,
                out var failed))
            {
                vanished = failed;
                return "USN parent open failed: 87";
            }
            transient = missing.Count;
            capture = null;
        }
        if (budget.Expired) return TimeLimit();
        if (unlinkTarget != 0)
        {
            pendingNtfs = ntfs.Pending;
            snapshots?.ConfirmUnlinks(unlinkTarget);
        }
        return null;
    }

    internal static string? TransientBlocker(ParentId id, int count)
    {
        if (!id.Extended) return "transient unsupported ID";
        if (id.DeletedSubtree || id.Ambiguous || id.Edits.Pending != 0 ||
            id.Edits is not { Unsafe: false, Created: 0 or 1, Removed: 1 })
            return "transient mixed edits";
        return count >= TransientLimit ? "transient directory limit" : null;
    }

    private string TimeLimit()
    {
        RetryLater = true;
        return "USN time limit";
    }

    private static Watermark? Query(SafeFileHandle volume)
    {
        Span<byte> data = stackalloc byte[128];
        fixed (byte* output = data)
        {
            if (DeviceIoControl(volume, QueryJournal, null, 0, output, data.Length, out int size, 0) == 0 ||
                size < 60 || ReadUInt16LittleEndian(data[56..]) > 3 || ReadUInt16LittleEndian(data[58..]) < 2)
                return null;
        }
        long first = Math.Max(ReadInt64LittleEndian(data[8..]), ReadInt64LittleEndian(data[24..]));
        long next = ReadInt64LittleEndian(data[16..]);
        return first >= 0 && next >= first ? new Watermark(ReadUInt64LittleEndian(data), first, next) : null;
    }

    private static bool ReadPage(SafeFileHandle volume, ulong journal, long start, Span<byte> buffer, out int size)
    {
        // READ_USN_JOURNAL_DATA_V1. 全部原因, 不等待关闭或更多记录.
        Span<byte> request = stackalloc byte[48];
        request.Clear();
        WriteInt64LittleEndian(request, start);
        WriteUInt32LittleEndian(request[8..], uint.MaxValue);
        WriteUInt64LittleEndian(request[32..], journal);
        WriteUInt16LittleEndian(request[40..], 2);
        WriteUInt16LittleEndian(request[42..], 3);
        fixed (byte* input = request, output = buffer)
            return DeviceIoControl(volume, ReadUnprivilegedJournal, input, request.Length, output,
                buffer.Length, out size, 0) != 0 && size >= 8 && size <= buffer.Length;
    }

    internal static int RecordSize(ReadOnlySpan<byte> data, long minimum,
        long next, out long usn, out bool extended)
    {
        usn = 0;
        extended = false;
        if (data.Length < 8) return 0;
        int size = ReadInt32LittleEndian(data);
        int version = ReadUInt16LittleEndian(data[4..]);
        extended = version == 3;
        if (version is not (2 or 3) || size < (extended ? 76 : 60) ||
            (size & 7) != 0 || size > data.Length) return 0;
        usn = ReadInt64LittleEndian(data[(extended ? 40 : 24)..]);
        return usn >= minimum && usn < next ? size : 0;
    }

    // Re-read a bounded range without consuming notifications or advancing
    // the active cursor. Directory and file proofs both require V3.0 IDs
    // and strictly increasing USNs, including the verification suffix.
    internal sealed class HistoryReader(ReadBudget budget,
        Func<long, ReadOnlyMemory<byte>> read)
    {
        internal delegate bool Accept(long usn, UInt128 child, UInt128 parent,
            uint reason, uint source, FileAttributes attributes);

        private int pages;

        internal bool Exceeded(int limit) => pages > limit;

        internal bool Replay(ref long position, long through, Accept accept,
            int limit = BasePages)
        {
            while (position < through)
            {
                if (++pages > limit || budget.Expired) return false;
                var page = read(position).Span;
                if (page.Length is <= 8 or > PageSize) return false;
                long next = ReadInt64LittleEndian(page);
                long minimum = position;
                for (var data = page[8..]; !data.IsEmpty;)
                {
                    int size = RecordSize(data, minimum, next,
                        out long usn, out bool extended);
                    if (size == 0 || !extended ||
                        ReadUInt16LittleEndian(data[6..]) != 0) return false;
                    if (usn >= through) break;
                    if (!accept(usn, ReadUInt128LittleEndian(data[8..]),
                        ReadUInt128LittleEndian(data[24..]),
                        ReadUInt32LittleEndian(data[56..]),
                        ReadUInt32LittleEndian(data[60..]),
                        (FileAttributes)ReadUInt32LittleEndian(data[68..]))) return false;
                    minimum = usn + 1;
                    data = data[size..];
                }
                position = Math.Min(next, through);
            }
            return true;
        }
    }

    internal static bool ParsePage(ReadOnlySpan<byte> data, ref long position,
        Span<ParentId> parents, ref int count, ref ReadBudget budget,
        out PageError error, JournalFence? source = null,
        Action<UInt128>? observeFile = null, DeletionRace? race = null,
        Dictionary<(UInt128, bool), int>? positions = null)
    {
        error = PageError.Invalid;
        if (data.Length <= 8)
            return false;
        long next = ReadInt64LittleEndian(data);
        data = data[8..];
        long previous = position;
        while (!data.IsEmpty)
        {
            if (budget.Expired) return false;
            int size = RecordSize(data, previous, next, out long usn, out bool extended);
            if (size == 0) return false;
            previous = usn;
            var id = ReadId(data[(extended ? 24 : 16)..], extended);
            var child = ReadId(data[8..], extended);
            int offset = extended ? 56 : 40;
            uint reason = ReadUInt32LittleEndian(data[offset..]);
            var attrs = (FileAttributes)ReadUInt32LittleEndian(
                data[(offset + 12)..]);
            bool directory = (attrs & FileAttributes.Directory) != 0;
            if (source?.pendingNtfs is { } saved &&
                saved.Conflicts(id.Value, child.Value, usn, reason))
                source.pendingNtfs = null;
            if (source?.ntfsDestination is { } seed &&
                (!extended || !seed.Allows(id.Value, child.Value, reason,
                    ReadUInt32LittleEndian(data[(offset + 4)..]), attrs)))
                source.ntfsDestination = null;
            if (directory) source?.outside.Observe(child, reason);
            const uint closedDelete = 0x80000200;
            const FileAttributes special = FileAttributes.ReparsePoint | FileAttributes.Device;
            bool removed = reason == closedDelete && (attrs & special) == 0;
            race?.Observe(id, child, directory && removed);
            const uint dataWrite = 0x7, basic = 0x8000, hardLink = 0x10000;
            // A link outside the worktree may share a tracked file.
            // Test before collapsing deleted parents or scoping paths.
            if (source != null && (reason & hardLink) != 0)
                source.LinksChanged = true;
            if (!directory && (reason & (dataWrite | basic | hardLink)) != 0)
                observeFile?.Invoke(child.Value);
            if (id.Value == 0)
            {
                // Keep all earlier writes and link changes. Only the
                // final close can be explained by a separate history read.
                if (source == null || !extended || reason != 0x80000200 ||
                    attrs != FileAttributes.Archive ||
                    ReadUInt32LittleEndian(data[60..]) != 0 ||
                    !(source.deferred ??= new()).Add(child.Value, usn))
                {
                    if (source != null)
                        source.GapDetail = directory ? "parentless directory" :
                            (reason & hardLink) != 0 ? "parentless link change" :
                            (reason & dataWrite) != 0 ? "parentless data change" :
                            source.deferred?.FileLimitExceeded == true
                                ? "delete file limit" : "unclassified parentless record";
                    error = PageError.MissingParent;
                    return false;
                }
                observeFile?.Invoke(child.Value);
                source.snapshots?.Observe(0, child.Value, reason, attrs, 0);
                source.indexObserver?.Invoke(0, child.Value, reason);
                data = data[size..];
                continue;
            }
            int parent = FindId(parents[..count], id, positions);
            bool first = parent < 0;
            if (first)
            {
                if (count == InlineParents)
                {
                    budget.Extend(busy: true);
                    if (budget.Expired) return false;
                }
                if (count == parents.Length)
                {
                    error = PageError.ParentLimit;
                    return false;
                }
                parent = count++;
                parents[parent] = id with { FirstChild = child.Value };
                positions?.Add(id.Key, parent);
            }

            // One notification can cover repeated writes to one file.
            // It cannot account for a sibling, an ACL change or a
            // directory swap. Keep that uncertainty across page breaks.
            const uint create = 0x100, delete = 0x200, security = 0x800;
            const uint rename = 0x3000;
            const uint reparse = 0x100000;
            source?.capture?.Record(id, child.Value, reason, attrs);
            source?.indexObserver?.Invoke(id.Value, child.Value, reason);
            source?.snapshots?.Observe(id.Value, child.Value, reason, attrs,
                ReadUInt32LittleEndian(data[(offset + 4)..]));
            ref var current = ref parents[parent];
            // Keep the general mixed-delete veto. A separate, narrower
            // sequence can be checked against an ignored directory and
            // exact watch events. Removing one of several names reports
            // HARD_LINK_CHANGE, not the final FILE_DELETE | CLOSE.
            // A timestamp restored after writing a rule is still a rule
            // change. Never extend the ordinary data-only proof to it.
            const uint close = 0x80000000;
            bool same = reason != 0 && current.SameFile(child.Value, attrs);
            bool pureWrite = same && (reason & ~(dataWrite | close)) == 0 &&
                (first ? (reason & dataWrite) != 0 : current.DataWrite);
            const uint write = dataWrite | basic, oldName = 0x1000;
            // A write through another link can be attributed to this
            // parent even when only a sibling woke the directory watch.
            // A rename out of the tree can hide an edit attributed to
            // a different parent. Keep the old ID through name reuse.
            int head = current.WriteHead;
            if (source is { scanProbe: false } && !directory &&
                (reason & (write | oldName)) != 0 && (reason & create) == 0)
                head = (source.dataWrites ??= new()).Record(head, child.Value);
            current = current with
            {
                Edits = current.Edits.Record(child.Value, reason, attrs),
                WriteHead = head,
                DataWrite = pureWrite,
                RuleWrite = same && (reason & ~(write | close)) == 0 &&
                    (first ? (reason & write) != 0 : current.RuleWrite),
                FileLinkChanged = current.FileLinkChanged ||
                    !directory && (reason & hardLink) != 0,
                Rewrite = pureWrite && (reason & close) != 0
                    ? RewriteStage.Closed
                    : current.Rewrite == RewriteStage.Closed && removed &&
                        !directory && child.Value == current.FirstChild
                    ? RewriteStage.FileRemoved : RewriteStage.None
            };
            if (current.FirstChild != child.Value ||
                (reason & (security | hardLink | reparse)) != 0 ||
                directory && (reason & (create | delete | rename)) != 0)
                current = current with { Ambiguous = true };

            // A directory removed in this batch cannot be opened by ID.
            // Roll up the entire chain. A prior rename, link or other
            // edit must still disqualify the surviving parent.
            if (directory && (reason & delete) != 0)
            {
                int old = FindId(parents[..count], child, positions);
                if (old == parent) return false;
                if (old >= 0)
                {
                    current = current with
                    {
                        DeletedSubtree = true,
                        Rewrite = first && removed &&
                            parents[old].Rewrite == RewriteStage.FileRemoved
                            ? RewriteStage.TreeRemoved : RewriteStage.None,
                        Edits = current.Edits.Merge(parents[old].Edits)
                    };
                    parents[old] = parents[--count];
                    if (positions != null)
                    {
                        positions.Remove(child.Key);
                        if (old != count) positions[parents[old].Key] = old;
                    }
                }
            }
            data = data[size..];
        }
        position = next;
        return true;
    }

    private static ParentId ReadId(ReadOnlySpan<byte> data, bool extended) =>
        new(extended ? ReadUInt128LittleEndian(data) :
            ReadUInt64LittleEndian(data), extended);

    private static int FindId(ReadOnlySpan<ParentId> parents, ParentId id,
        Dictionary<(UInt128, bool), int>? positions)
    {
        if (positions != null)
            return positions.TryGetValue(id.Key, out int index) ? index : -1;
        for (int i = 0; i < parents.Length; i++)
            if (parents[i].Extended == id.Extended &&
                parents[i].Value == id.Value)
                return i;
        return -1;
    }

    private SafeFileHandle OpenById(UInt128 value, bool extended,
        int flags = BackupSemantics)
    {
        // FILE_ID_DESCRIPTOR. ReFS 目录 ID 低 64 位可能全为零.
        Span<byte> descriptor = stackalloc byte[24];
        WriteInt32LittleEndian(descriptor, descriptor.Length);
        WriteInt32LittleEndian(descriptor[4..], extended ? 2 : 0);
        WriteUInt128LittleEndian(descriptor[8..], value);
        fixed (byte* data = descriptor)
            return OpenFileById(_volume, data, 0, ShareAll, 0, flags);
    }

    // Only an unmatched worktree parent needs this extra lookup. Require
    // the same physical directory and a single, still reachable child.
    public string? ResolveWrite(FileWrite write) =>
        ResolveChild(write, directory: false);

    internal string? ResolveChild(FileWrite write, bool directory)
    {
        if (string.IsNullOrEmpty(write.Parent) || write.ParentId == 0 ||
            write.Child == 0 || write.Child == write.ParentId) return null;
        const int openReparsePoint = 0x00200000;
        const int flags = BackupSemantics | openReparsePoint;
        Span<char> path = stackalloc char[4096];
        try
        {
            using var parent = OpenById(write.ParentId, write.Extended, flags);
            if (parent.IsInvalid) return null;
            string expected = _root + "\\" + write.Parent.Replace('/', '\\');
            int length = ReadPath(parent, path);
            if (!path[..length].SequenceEqual(expected)) return null;

            using var file = OpenById(write.Child, write.Extended, flags);
            if (file.IsInvalid || !directory &&
                FileIdentity.Inspect(file) != FileIdentity.Links.Single)
                return null;
            var full = path[..ReadPath(file, path)];
            if (full.Length <= length + 1 || full[length] != '\\' ||
                !full[..length].SequenceEqual(expected)) return null;
            var leaf = full[(length + 1)..];
            if (leaf.ContainsAny('\\', '/', ':') || leaf is "." or "..")
                return null;

            string name = full.ToString();
            const FileAttributes special = FileAttributes.Directory |
                FileAttributes.ReparsePoint | FileAttributes.Device;
            if (directory && (File.GetAttributes(name) & special) !=
                FileAttributes.Directory) return null;
            var dirId = FileIdentity.Read(parent);
            var fileId = FileIdentity.Read(file);
            if (dirId.Id != write.ParentId || fileId.Id != write.Child ||
                dirId.Volume != fileId.Volume ||
                FileIdentity.At(expected) != dirId ||
                FileIdentity.At(name) != fileId) return null;
            return write.Parent + "/" + leaf.ToString();
        }
        catch (Exception e) when (e is IOException or
            UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
        finally { path.Clear(); }
    }

    private static int ReadPath(SafeFileHandle handle, Span<char> path)
    {
        if (handle.IsInvalid)
            return 0;
        fixed (char* output = path)
        {
            int size = GetFinalPathNameByHandleW(handle, output, path.Length, 0);
            return size > 0 && size < path.Length ? size : 0;
        }
    }

    internal static bool CollectDirectory(string root, ReadOnlySpan<char> path,
        List<string> changed, ParentId id, ref List<DeletedTree>? candidate,
        IgnoredDirectories? ignored = null)
    {
        path = path.TrimEnd('\\');
        if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase) ||
            (path.Length > root.Length && path[root.Length] != '\\'))
            return true;
        // 无法区分根目录大小写变化和同名的大小写敏感目录时, 不发布路径.
        if (!path.StartsWith(root, StringComparison.Ordinal)) return false;
        string parent = path.Length == root.Length ? "" :
            path[(root.Length + 1)..].ToString().Replace('\\', '/');
        // Rebase removes its own progress directories. A surviving
        // parent strictly inside .git can only cover Git metadata.
        // Observation still checks those events and repository stamps.
        if (id.DeletedSubtree && parent != ".git" &&
            !parent.StartsWith(".git/", StringComparison.Ordinal))
        {
            var edits = id.Edits;
            if (id.Rewrite == RewriteStage.TreeRemoved)
            {
                if (ignored?.VerifyRoot(parent) != true) return false;
                (candidate ??= []).Add(new(parent, 2) { Rewritten = true });
            }
            else
            {
                if (edits.Unsafe || edits.Pending != 0 || edits.Removed < 2 ||
                    edits.Direct == 0 || edits.Direct >= edits.Removed ||
                    edits.Created > edits.Removed) return false;
                // At the worktree root, counts alone cannot distinguish
                // two sibling deletions. Bind the one removed directory
                // to the identity retained from the previous baseline.
                string? removedRoot = null;
                if (parent.Length == 0 && (edits.Direct != 1 ||
                    edits.Created != 0 ||
                    (removedRoot = ignored?.RemovedRoot(id.FirstChild)) == null))
                    return false;
                (candidate ??= []).Add(new(parent, edits.Removed,
                    edits.Direct, edits.Created) { RemovedRoot = removedRoot });
            }
        }
        changed.Add(parent);
        return true;
    }

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial DriveType GetDriveTypeW(string root);

    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string path, int access, FileShare share, nint security,
        FileMode mode, int flags, nint template);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial SafeFileHandle OpenFileById(SafeFileHandle volume, byte* id, int access, FileShare share,
        nint security, int flags);

    [LibraryImport("kernel32.dll")]
    private static partial int GetFinalPathNameByHandleW(SafeFileHandle handle, char* path, int capacity, int flags);

    [LibraryImport("kernel32.dll")]
    private static partial int DeviceIoControl(SafeFileHandle handle, uint code, byte* input, int inputLength,
        byte* output, int outputLength, out int size, nint overlapped);
}
