using System.Buffers;
using System.Numerics;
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
    private readonly Watermark opened;
    private Watermark? _cursor;
    internal long? BatchFirst { get; private set; }
    internal long? BatchEnd { get; private set; }
    internal long? NextUsn => _cursor?.Next;
    internal int? MixedParents { get; private set; }
    private ImportedDirectories? capture;
    private TrackedWrites? writes;
    private LfsSnapshots? snapshots;
    private DeferredDeletes? deferred;
    private DeferredDeletes? pendingDeletes;
    private InitialUnlinks? initialUnlinks;
    private NtfsDeletes? pendingNtfs;
    private NtfsDeletes.Destination? ntfsDestination;
    private readonly DirectoryLocations locations = new();

    private DrainResult lastRead;
    internal enum ReadStage : byte { Pages, Parents, History, Boundaries }
    internal readonly record struct ReadMetrics(double ElapsedMs, double ResolveMs,
        int Pages, int Records, int Parents, int Lookups, int OutsideHits,
        int BudgetMs, ReadStage? TimeoutStage);
    internal ReadMetrics? LastRead { get; private set; }

    internal void RecordBoundaryTimeout(ReadBudget budget)
    {
        if (LastRead is { } read)
            LastRead = read with
            {
                ElapsedMs = Math.Round(budget.Elapsed.TotalMilliseconds, 2),
                BudgetMs = budget.LimitMs,
                TimeoutStage = ReadStage.Boundaries
            };
    }

    private struct ReadProgress
    {
        public ReadStage Stage;
        public int Pages, Lookups, OutsideHits;
        public TimeSpan Resolve;
    }

    public bool RetryLater => lastRead.RetryLater;
    internal bool Deferred => lastRead.Outcome == DrainOutcome.Deferred;
    internal long RecoveredDeletes { get; private set; }
    internal long RecoveredDeletesFromMemory { get; private set; }
    internal int CachedOutsideParents => locations.OutsideCount;
    internal long OutsideParentHits { get; private set; }
    internal long MatchedWriteParents { get; private set; }
    internal long TransientDirectories { get; private set; }
    internal long NtfsUnlinks { get; private set; }
    internal long NtfsUnlinksFromHistory { get; private set; }
    public bool LinksChanged { get; private set; }
    private GapDetailCode? GapDetail { get; set; }
    internal long Batch { get; private set; }

    public const string DeletedDirectory =
        "USN ambiguous or deleted worktree directory";
    internal enum PageError { Invalid, MissingParent, ParentLimit, TimeLimit }
    internal enum RewriteStage : byte { None, Closed, FileRemoved, TreeRemoved }
    internal readonly record struct DeletedTree(string Parent, int Count,
        int Roots = 1, int Created = 0, int DirectCreated = 0)
    {
        public bool Rewritten { get; init; }
        public bool LeafLinkChanged { get; init; }
        public bool TransientProbe { get; init; }
        public string? KnownPath { get; init; }
    }
    internal readonly record struct FileWrite(string Parent, UInt128 Child,
        UInt128 ParentId, bool Extended);

    internal struct FileEdits
    {
        public FileWrite? DataWrite;
        public FileWrite? RuleWrite;
        public HashSet<string>? LinkParents;
        public HashSet<string>? ScopedDeletes;
        public List<string>? StructuralParents;
        public bool UnsafeDirectory;
        public bool DirectoryMove;
        // Like DeletedTree, a folded graph still needs a decision from
        // Observation after BOTH directory watches have been drained.
        public GapDetailCode? UnmatchedTree;

        internal void ObserveParent(ParentId id, string parent)
        {
            if (id.LinkChanged)
                (LinkParents ??= new(StringComparer.Ordinal)).Add(parent);
            if (id.NameChanged)
                (StructuralParents ??= []).Add(parent);
            UnsafeDirectory |= id.UnsafeDirectory;
            DirectoryMove |= id.DirectoryMove;
        }
    }

    // One continuous batch, for large edits spread over many directories.
    // Only a previously certified, single-link regular file and a watch
    // event for that exact name can account for a USN write by file ID.
    internal sealed class TrackedWrites
    {
        private const uint Data = 0x7, Basic = 0x8000, NewName = 0x2000, Close = 0x80000000;
        private readonly Dictionary<UInt128, (UInt128, bool)> parents = [];

        internal static TrackedWrites? Capture(TrackedCache tracked, ReadOnlySpan<PathChange> events)
        {
            if (events.Length <= InlineParents || !tracked.CanMatchWrites) return null;
            TrackedWrites? result = null;
            foreach (var item in events)
            {
                if (item.Kind != ChangeKind.Modified) continue;
                var id = tracked.VerifiedId(item.Path);
                if (id != 0 && RepositoryLayout.OrdinaryPath(item.Path))
                    (result ??= new()).parents.TryAdd(id, default);
            }
            return result;
        }

        internal void Observe(ParentId parent, UInt128 child, uint reason, FileAttributes attributes)
        {
            const uint create = 0x100, delete = 0x200, security = 0x800,
                rename = 0x3000, link = 0x10000, reparse = 0x100000;
            if (parents.Count == 0) return;
            if ((reason & link) != 0 || (attributes & FileAttributes.Directory) != 0 &&
                (reason & (create | delete | rename | reparse | security)) != 0)
            {
                parents.Clear();
                return;
            }
            if (!parents.TryGetValue(child, out var seen)) return;
            if (parent.Value == 0 || reason == 0 || (reason & ~(Data | Basic | Close)) != 0 ||
                seen != default && seen != parent.Key)
                parents.Remove(child);
            else
                parents[child] = parent.Key;
        }

        // A close that starts a parent's history can belong to an earlier
        // watch batch. Skipping even one other parent would discard the
        // complete set of locations needed to verify the delayed close.
        internal bool NeedsCloseCheck(ParentId parent, UInt128 child, uint reason,
            FileAttributes attributes, DirectoryLocations locations) =>
            parents.Count != 0 && (reason & Close) != 0 &&
            ((reason & ~(Data | Basic | Close)) == 0 || reason == (NewName | Close)) &&
            (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device)) == 0 &&
            parent.Extended && child != 0 && child != parent.Value &&
            !parents.ContainsKey(child) && locations.WasLocal(parent);

        internal bool Matches(ParentId parent) =>
            parent.RuleWrite && !parent.Ambiguous && !parent.DeletedSubtree && !parent.LinkChanged &&
            parents.TryGetValue(parent.FirstChild, out var seen) && seen == parent.Key;
    }

    // Keep the original small batch even on slow volumes. A large
    // foreground read can spend longer on a busy volume to avoid a full
    // scan. Leave room for the rest of a 50 ms writer probe otherwise.
    internal struct ReadBudget(TimeProvider clock, bool largeRead = false,
        int worktreeChanges = 0, long journalBytes = 0, int cleanEntries = 0)
    {
        internal const int MaxHistoryBytes = 16 * 1024 * 1024;
        private const int ProbeMs = 12, LargeReadMs = 40, MaxReadMs = 1_000;
        private readonly long started = clock.GetTimestamp();
        // Other worktrees can fill the volume journal while this watch
        // stays quiet. Allow 1 ms per 64 KiB already waiting, up to 1 ms
        // per 128 verified entries at risk. The local queue can justify
        // more time for parent lookups. Neither estimate grows on retry.
        private readonly int foregroundMs = LargeReadMs + (int)Math.Min(
            MaxReadMs - LargeReadMs, Math.Max(
                Math.Max(0, worktreeChanges - InlineParents) / 8,
                Math.Min(journalBytes / PageSize, cleanEntries / 128)));
        private readonly int cleanMs = largeRead
            ? Math.Min(MaxReadMs - LargeReadMs, cleanEntries / 128) : 0;
        private bool planned;
        private int pages, limitMs;

        internal int Records;
        internal readonly int LimitMs => limitMs;
        internal readonly bool ShortDeadline => limitMs == ProbeMs;
        internal readonly TimeSpan Elapsed => clock.GetElapsedTime(started);
        public readonly int ReplayPages => Math.Max(BasePages, pages);
        public readonly bool Extended => limitMs != 0;
        public readonly bool Expired => Extended &&
            Elapsed >= TimeSpan.FromMilliseconds(limitMs);

        public bool TryBeginPage()
        {
            if (++pages > BasePages) Extend(busy: true);
            return !Expired;
        }

        // A directory deletion race alone keeps its short deadline.
        // Later pages and retries cannot restart the clock.
        public void Extend(bool busy = false)
        {
            if (!Extended) limitMs = busy && largeRead ? foregroundMs : ProbeMs;
        }

        // A short journal can still require thousands of OpenFileById /
        // GetFinalPathNameByHandle calls. Allow 1 ms per four lookups
        // in the first complete parent table, after invalidating moved
        // locations. Keep the original start and the clean-set cap.
        internal void PlanParents(ReadOnlySpan<ParentId> parents,
            DirectoryLocations locations, TrackedWrites? writes)
        {
            if (planned) return;
            planned = true;
            const int perMs = 4;
            if (limitMs < LargeReadMs || limitMs >= LargeReadMs + cleanMs ||
                parents.Length / perMs <= limitMs - LargeReadMs) return;
            int lookups = 0;
            if (locations.OutsideCount == 0 && writes == null)
                lookups = parents.Length;
            else
                for (int i = 0; i < parents.Length; i++)
                {
                    if (i % InlineParents == 0 && Expired) return;
                    ref readonly var id = ref parents[i];
                    if (writes?.Matches(id) == true || locations.IsOutside(id, promote: false)) continue;
                    if (++lookups >= cleanMs * perMs) break;
                }
            if (!Expired)
                limitMs = Math.Max(limitMs, LargeReadMs + Math.Min(lookups / perMs, cleanMs));
        }

        // An imported tree may have one notification for hundreds of
        // physical ID lookups. Allow 1 ms per distinct local child, once,
        // from the original start. Never widen a probe or a deletion race.
        internal readonly ReadBudget ForImport(int children)
        {
            var result = this;
            if (limitMs >= LargeReadMs)
                result.limitMs = Math.Max(limitMs,
                    LargeReadMs + Math.Min(children, MaxReadMs - LargeReadMs));
            return result;
        }

        internal readonly bool CanProbeImport(int children) =>
            children < ProbeMs && clock.GetElapsedTime(started) <
                TimeSpan.FromMilliseconds(ProbeMs - children);

        internal readonly bool CanSampleIndex => Elapsed < TimeSpan.FromMilliseconds(ProbeMs);

        public int BeginHistory()
        {
            Extend(busy: true);
            return limitMs >= LargeReadMs ? MaxHistoryBytes : MaxHistoryBytes / 2;
        }

        // Estimate one last replay only after the 16 MiB read missed a
        // birth. Price the retained prefix and the tail from the first
        // close at the observed rate. Keep the original start, clean-set
        // ceiling and the cost of the initial drain for parent/suffix checks.
        internal int EstimateDeleteHistory(long bytes, TimeSpan began, long available, long tail)
        {
            if (!largeRead || limitMs < LargeReadMs || available <= MaxHistoryBytes ||
                bytes <= 0) return 0;
            var now = Elapsed;
            long spent = (now - began).Ticks;
            if (spent <= 0 || now >= TimeSpan.FromMilliseconds(limitMs)) return 0;
            long span = Math.Min(available, int.MaxValue - 1024 * 1024);
            var reserved = now + began;
            double rate = (double)bytes / spent;
            double distance = rate * (TimeSpan.FromMilliseconds(limitMs) - reserved).Ticks;
            if (distance < span + (double)tail && limitMs < LargeReadMs + cleanMs)
            {
                double replayMs = (span + (double)tail) / rate / TimeSpan.TicksPerMillisecond;
                int deadline = (int)Math.Min(LargeReadMs + cleanMs,
                    Math.Ceiling(Math.Max(LargeReadMs, reserved.TotalMilliseconds) + replayMs));
                double prefix = rate * (TimeSpan.FromMilliseconds(deadline) - reserved).Ticks - tail;
                if (prefix >= MaxHistoryBytes + 1)
                {
                    limitMs = deadline;
                    distance = Math.Max(distance, prefix);
                }
            }
            return (int)Math.Clamp(distance, 0, span);
        }

        // The deadline bounds ordinary growth. For larger arrays, leave
        // room for the ID maps and old buffers during a resize. Query
        // memory pressure only when growing beyond one history window.
        internal static bool CanGrow(long bytes)
        {
            if (bytes <= MaxHistoryBytes) return true;
            var memory = GC.GetGCMemoryInfo();
            long available = memory.TotalAvailableMemoryBytes - GC.GetTotalMemory(false);
            if (memory.MemoryLoadBytes > 0)
                available = Math.Min(available,
                    memory.HighMemoryLoadThresholdBytes - memory.MemoryLoadBytes);
            return bytes <= available / 4;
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
        public int DirectCreated { get; init; }
        public UInt128 Pending { get; init; }
        public bool Unsafe { get; init; }

        public TreeEdits Record(UInt128 child, uint reason,
            FileAttributes attributes)
        {
            const uint create = 0x100, delete = 0x200, close = 0x80000000;
            const uint data = 0x7; // overwrite, extend, truncate
            if (Unsafe) return this;
            if (child != 0 &&
                (attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) == 0)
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
                        : this with
                        {
                            Pending = 0, Created = Created + 1,
                            DirectCreated = DirectCreated + 1
                        };
            }
            return this with { Unsafe = true };
        }

        // A vanished directory cannot have surviving children. Only
        // creations directly under the final parent can outlive a delete.
        public TreeEdits Merge(TreeEdits nested) => this with
        {
            Removed = Removed + nested.Removed,
            Created = Created + nested.Created,
            Unsafe = Unsafe || nested.Unsafe || nested.Pending != 0 ||
                nested.DirectCreated > nested.Direct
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
        public bool LinkChanged { get; init; }
        public bool NameChanged { get; init; }
        public bool UnsafeDirectory { get; init; }
        public bool DirectoryMove { get; init; }
        public bool TransientEnd { get; init; }
        public RewriteStage Rewrite { get; init; }

        public bool SameFile(UInt128 child, FileAttributes attributes)
        {
            const FileAttributes special = FileAttributes.Directory |
                FileAttributes.ReparsePoint | FileAttributes.Device;
            return child != 0 && child != Value && child == FirstChild &&
                (attributes & special) == 0;
        }

        // Metadata writes need not disqualify an unrelated worktree edit.
        public bool AmbiguousWorktreeChange(string parent) =>
            (FirstChild == 0 || Ambiguous) && parent != ".git" &&
            !parent.StartsWith(".git/", StringComparison.Ordinal);
    }

    // A cleanup can remove a directory and then its parent between
    // successive lookups. Follow at most two such races. Once an ID
    // closes, seeing it again in either role invalidates the proof.
    internal sealed class DeletionRace(ParentId id, bool shortDeadline)
    {
        private (UInt128, bool) current = (id.Value, id.Extended);
        private (UInt128, bool)? previous;
        private bool closed, conflict;
        private readonly bool allowLink = shortDeadline && !id.DeletedSubtree &&
            TransientBlocker(id) == GapDetailCode.TransientMissingLinkClose;

        internal bool Complete => closed && !conflict;
        internal UInt128 RequiredReplay { get; private set; }

        internal bool TryNext(ParentId next)
        {
            if (!Complete || previous != null || RequiredReplay != 0) return false;
            previous = current;
            current = (next.Value, next.Extended);
            closed = false;
            return true;
        }

        internal void Observe(ParentId parent, ParentId child, bool directoryDeleted,
            bool directoryLinkClosed)
        {
            var parentId = (parent.Value, parent.Extended);
            var childId = (child.Value, child.Extended);
            if (previous == parentId || previous == childId ||
                closed && (current == parentId || current == childId))
                conflict = true;
            else if (current == childId)
            {
                if (directoryDeleted) closed = true;
                else if (directoryLinkClosed && allowLink && previous == null)
                {
                    // This is a hint to replay, never a deletion. The ID
                    // must still be in the batch and fail another open.
                    RequiredReplay = child.Value;
                    closed = true;
                }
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
        private Span<ParentId> storage = initial;
        private ParentId[]? rented;
        private Dictionary<(UInt128, bool), int>? positions;
        private int count;
        private DeletionRace? race;

        public readonly ReadOnlySpan<ParentId> Items => storage[..count];

        // Only an explicit directory deletion can remove the failed ID
        // from this batch. A later successful open is not sufficient.
        public readonly bool CanResolve => race == null || race.Complete;
        internal readonly UInt128 RequiredReplay => race?.RequiredReplay ?? 0;

        internal readonly bool CanReplayLink(List<ParentId>? missing, int openError) =>
            CanResolve && RequiredReplay != 0 && openError == 87 &&
            missing is [var id] && id.Key == (RequiredReplay, true) &&
            !id.DeletedSubtree && TransientBlocker(id) == null;

        public bool TryFollowDeletion(ParentId id, ref ReadBudget budget)
        {
            int index = FindId(Items, id, positions);
            if (index < 0 || race != null && !race.TryNext(id)) return false;
            budget.Extend();
            race ??= new(storage[index], budget.ShortDeadline);
            return true;
        }

        public bool Append(scoped ReadOnlySpan<byte> page, ref long position,
            ref ReadBudget budget, out PageError error,
            JournalFence? source = null, Action<UInt128>? observeFile = null)
        {
            int possible = count + (page.Length - 8) / ShortestRecord;
            // Even under pressure repeated IDs may fit the current table.
            if (possible > storage.Length && ReadBudget.CanGrow(
                (long)BitOperations.RoundUpToPowerOf2((uint)possible) * sizeof(ParentId)))
            {
                var next = ArrayPool<ParentId>.Shared.Rent(possible);
                Items.CopyTo(next);
                ReleaseStorage();
                rented = next;
                storage = next;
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
        opened = cursor;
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
        indexHints?.Dispose();
        indexHints = null;
        _volume.Dispose();
    }

    internal string? VolumeFormat => _layout == null ? null :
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

    internal bool CanCheckImport(ImportedDirectories imports) =>
        !LinksChanged || VolumeFormat == "ReFS" && imports.OnlyExternalLinks();

    // Report possible file writes before dropping parents outside the root:
    // a hard link can name the same tracked file from another directory.
    public DrainResult Drain(HashSet<string> directories, out bool ambiguous,
        out List<DeletedTree>? deleted, out FileEdits edits,
        ImportedDirectories? imports = null,
        Action<UInt128>? observeFile = null,
        LfsSnapshots? lfs = null, bool largeRead = false, TrackedWrites? trackedWrites = null,
        TimeProvider? clock = null, int worktreeChanges = 0, int cleanEntries = 0,
        DirectoryWatch? notifications = null)
    {
        // A writer or :path probe has less time than a foreground scan.
        // Decline a probe without consuming any part of the interval.
        // A later read must cover the original cursor.
        var saved = (_cursor, pendingDeletes, pendingNtfs, ntfsDestination, indexObservations);
        var outcome = DrainOutcome.Lost;
        LastRead = null;
        try
        {
            var result = ReadChanges(directories, out ambiguous, out deleted, out edits,
                imports, observeFile, lfs, largeRead, trackedWrites, clock ?? TimeProvider.System,
                worktreeChanges, cleanEntries, notifications);
            if (LastRead is { } read && result.Gap != GapReason.TimeLimit &&
                result.Detail is not (GapDetailCode.TransientTimeLimit or GapDetailCode.DeleteHistoryTimeLimit))
                LastRead = read with { TimeoutStage = null };
            if (!largeRead) result = result.ForProbe();
            outcome = result.Outcome;
            if (outcome == DrainOutcome.Deferred)
                (_cursor, pendingDeletes, pendingNtfs, ntfsDestination, indexObservations) = saved;
            return lastRead = result;
        }
        finally
        {
            locations.EndBatch(outcome, _cursor);
            if (outcome == DrainOutcome.Lost)
            {
                pendingNtfs = null;
                ntfsDestination = null;
                indexObservations = null;
            }
        }
    }

    private DrainResult Lost(GapReason reason, int error = 0) =>
        DrainResult.Lost(reason, GapDetail, error);

    // Capture the failed observation itself. Asking the volume again
    // could hide an overrun or report a different journal generation.
    internal static GapDetailCode Discontinuity(Watermark? before, Watermark? after) =>
        after is not { } current ? GapDetailCode.JournalUnavailable :
        before is not { } previous ? GapDetailCode.JournalNoCursor :
        current.Journal != previous.Journal ? GapDetailCode.JournalChanged :
        current.First > previous.Next ? GapDetailCode.JournalOverrun :
        GapDetailCode.JournalRegression;

    private DrainResult LostCoverage(Watermark? before, Watermark? after)
    {
        BatchFirst = after?.First;
        BatchEnd = after?.Next;
        return DrainResult.Lost(GapReason.JournalDiscontinuity, Discontinuity(before, after));
    }

    private DrainResult ReadChanges(HashSet<string> directories, out bool ambiguous,
        out List<DeletedTree>? deleted, out FileEdits edits, ImportedDirectories? imports,
        Action<UInt128>? observeFile, LfsSnapshots? lfs, bool largeRead,
        TrackedWrites? trackedWrites, TimeProvider clock, int worktreeChanges, int cleanEntries,
        DirectoryWatch? notifications)
    {
        Batch++;
        using var preview = TakeJournalCache();
        LinksChanged = false;
        MixedParents = null;
        GapDetail = null;
        LastDeletes = null;
        confirmedIndex = null;
        imports?.Begin();
        ambiguous = false;
        deleted = null;
        edits = default;
        // Publish pending histories only with a successful cursor advance.
        var pending = pendingDeletes;
        pendingDeletes = null;
        var previous = _cursor;
        _cursor = Query(_volume);
        BatchFirst = _cursor?.First;
        BatchEnd = _cursor?.Next;
        if (previous is not { } start || _cursor is not { } end ||
            !end.Covers(start))
            return LostCoverage(previous, _cursor);
        locations.BeginBatch(start);
        if (pending != null && !pending.Covers(start, end)) pending = null;
        if (pendingNtfs?.First < end.First) pendingNtfs = null;
        if (ntfsDestination is { } seed && (!seed.CoveredBy(start) || !seed.CoveredBy(end)))
            ntfsDestination = null;
        if (start.Next == end.Next)
        {
            pendingDeletes = pending;
            if (largeRead && (indexObservations?.Refresh == true || indexHints?.Changed == true))
                SampleIndexes(end, new(clock));
            return DrainResult.Complete;
        }

        writes = trackedWrites;
        var parents = new ParentBatch(stackalloc ParentId[InlineParents]);
        var prefix = new DeferredDeletes.Prefix();
        byte[] buffer = ArrayPool<byte>.Shared.Rent(PageSize);
        var progress = new ReadProgress();
        var budget = new ReadBudget(clock, largeRead, worktreeChanges,
            end.Next - start.Next, cleanEntries);
        try
        {
            capture = imports;
            snapshots = lfs;
            // Continue mutates ReFS history. Charge a short probe for
            // preserving the original evidence in case it must defer.
            if (!largeRead && pending != null)
            {
                budget.Extend();
                pending = pending.CopyExcept();
            }
            if (!largeRead && indexObservations != null)
            {
                indexObservations = indexObservations.Copy();
                if (!budget.CanSampleIndex)
                {
                    budget.Extend();
                    return Lost(GapReason.TimeLimit);
                }
            }
            var changed = new List<string>();
            long position = start.Next;
            while (true)
            {
                progress.Stage = ReadStage.Pages;
                while (position < end.Next)
                {
                    if (!budget.TryBeginPage()) return Lost(GapReason.TimeLimit);
                    if (!ReadDrainPage(preview, start, end, position,
                        buffer.AsSpan(0, PageSize), out int size))
                        return Lost(GapReason.ReadFailed);
                    progress.Pages++;
                    long before = position;
                    var page = buffer.AsSpan(0, size);
                    if (!parents.Append(page, ref position,
                        ref budget, out var pageError, this, observeFile))
                    {
                        return Lost(pageError switch
                        {
                            PageError.TimeLimit => GapReason.TimeLimit,
                            PageError.ParentLimit => GapReason.ParentLimit,
                            PageError.MissingParent => GapReason.MissingParent,
                            _ => GapReason.InvalidPage
                        });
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
                if (budget.Expired) return Lost(GapReason.TimeLimit);
                var consumed = end;
                if (budget.Extended || position > end.Next)
                {
                    var observed = Query(_volume);
                    if (start.ReadThrough(position, observed) is not { } confirmed)
                        return LostCoverage(start, observed);
                    consumed = confirmed;
                }

                BatchFirst = consumed.First;
                BatchEnd = consumed.Next;
                if (!parents.CanResolve)
                {
                    GapDetail = GapDetailCode.TransientDeletionUnconfirmed;
                    return Lost(GapReason.ParentOpenFailed, 87);
                }

                progress.Stage = ReadStage.Parents;
                var resolution = budget.Elapsed;
                budget.PlanParents(parents.Items, locations, writes);
                int previousHits = progress.OutsideHits;
                var result = Resolve(in parents, buffer, ref budget, ref progress, changed,
                    start, consumed, out int matchedWrites, out int transient,
                    out var ntfs,
                    out var uncertain, out var candidate, out var vanished,
                    out var files);
                progress.Resolve += budget.Elapsed - resolution;
                if (result.Outcome == DrainOutcome.Complete)
                {
                    if (indexObservations?.Advance(start, consumed) == false)
                        indexObservations = null;
                    if (deferred != null)
                    {
                        progress.Stage = ReadStage.History;
                        bool allowScoped = candidate == null && transient == 0 &&
                            (!files.UnsafeDirectory ||
                                capture != null && (!LinksChanged || files.LinkParents != null));
                        if (!ConfirmDeletes(deferred, start.Next, consumed, buffer, ref budget, pending,
                            allowScoped, allowScoped && files.UnsafeDirectory && LinksChanged,
                            largeRead, out bool probeRetry))
                            return probeRetry && !largeRead ? DrainResult.Deferred : Lost(GapReason.MissingParent);
                        // A terminal from a previous unlink can only be
                        // discounted by the independent late-write check.
                        capture?.VerifyLateTerminals(deferred, start.Next);
                        if (!largeRead && !files.UnsafeDirectory && candidate == null &&
                            !LinksChanged && changed.Count != 0 &&
                            capture?.NeedsFullCloseRead(budget) == true &&
                            Observation.MissingParents(changed, notifications))
                            return DrainResult.Deferred;
                        if (files.UnsafeDirectory && allowScoped)
                        {
                            // The independent history excludes moves of
                            // the files' parents and ancestors. Prove the
                            // active moves separately after both watches.
                            var moves = capture!;
                            bool separate = moves.VerifyTerminals(deferred, start.Next, files.LinkParents, budget);
                            if (deferred.ScopedParents != null)
                            {
                                if (budget.Expired) return Lost(GapReason.TimeLimit);
                                if (!separate)
                                    return DrainResult.Lost(GapReason.MissingParent,
                                        GapDetailCode.DeleteHistoryDirectoryRename);
                                files.UnmatchedTree = GapDetailCode.MixedOrigin;
                            }
                            if (!largeRead && separate &&
                                (files.UnmatchedTree != null || moves.NeedsMoveRead(budget)))
                                return DrainResult.Deferred;
                        }
                        if (deferred.ScopedParents is { } scopes)
                        {
                            files.DataWrite = files.RuleWrite = null;
                            files.ScopedDeletes = scopes;
                        }
                        RecoveredDeletes += deferred.Count;
                        RecoveredDeletesFromMemory += LastDeletes?.Reused ?? 0;
                        if (indexObservations != null) deferred.ForgetIndexes(indexObservations);
                        pending = pending?.CopyExcept(deferred);
                    }
                    // Defer costly identity lookups before either the
                    // journal cursor or the watch is consumed. An unmatched
                    // folded tree already requires a full boundary proof.
                    else if (!largeRead && capture != null &&
                        (files.UnmatchedTree != null || (files.UnsafeDirectory
                            ? CanCheckImport(capture) && (capture.NeedsFullRead(budget) ||
                                VolumeFormat == "ReFS" && capture.NeedsMoveRead(budget))
                            : changed.Count != 0 && VolumeFormat == "ReFS" &&
                                (capture.NeedsFullCloseRead(budget) && CanCheckImport(capture) ||
                                    candidate == null && capture.NeedsLinkHistory(files.LinkParents, budget) &&
                                    Observation.MissingParents(changed, notifications)))))
                        return DrainResult.Deferred;
                    _cursor = consumed;
                    if (pending != null && pending.Publish(start, consumed))
                        pendingDeletes = pending;
                    ambiguous = uncertain;
                    deleted = candidate;
                    edits = files;
                    directories.UnionWith(changed);
                    capture?.Complete(this, budget, start, locations);
                    OutsideParentHits += progress.OutsideHits - previousHits;
                    MatchedWriteParents += matchedWrites;
                    TransientDirectories += transient;
                    ntfsDestination = ntfs.Verified ?? ntfsDestination;
                    NtfsUnlinks += ntfs.Unlinks;
                    NtfsUnlinksFromHistory += ntfs.FromHistory;
                    if (largeRead) SampleIndexes(consumed, budget);
                    return DrainResult.Complete;
                }
                // ReFS can report ERROR_INVALID_PARAMETER for a parent
                // deleted between the read and OpenFileById. Each
                // continuous suffix requires a fresh parent map.
                if (vanished is not { } id ||
                    !parents.TryFollowDeletion(id, ref budget))
                    return result;
                // Never retain a partial parent map across a retry.
                capture = null;
                locations.Clear();
                if (budget.Expired) return Lost(GapReason.TimeLimit);
                var retry = Query(_volume);
                if (retry is not { } latest ||
                    !latest.Covers(start) || latest.Next < position)
                    return LostCoverage(start, retry);
                BatchFirst = latest.First;
                BatchEnd = latest.Next;
                if (latest.Next == position) return result;
                end = latest;
                GapDetail = null;
                changed.Clear();
            }
        }
        finally
        {
            LastRead = new(Math.Round(budget.Elapsed.TotalMilliseconds, 2),
                Math.Round(progress.Resolve.TotalMilliseconds, 2), progress.Pages, budget.Records,
                parents.Items.Length, progress.Lookups, progress.OutsideHits, budget.LimitMs,
                progress.Stage);
            RecordDeleteBatch(deferred, pending, start, end);
            capture = null;
            writes = null;
            snapshots = null;
            deferred = null;
            prefix.Dispose();
            parents.Dispose();
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private DrainResult Resolve(scoped in ParentBatch parents, byte[] buffer,
        ref ReadBudget budget, ref ReadProgress progress, List<string> changed,
        Watermark start, Watermark end, out int matchedWrites, out int transient,
        out NtfsDeletes.Recovery ntfs,
        out bool ambiguous,
        out List<DeletedTree>? candidate, out ParentId? vanished,
        out FileEdits files)
    {
        matchedWrites = 0;
        transient = 0;
        ntfs = default;
        List<ParentId>? missing = null;
        UInt128 unlinkTarget = 0;
        MixedParents = null;
        int worktreeParents = 0;
        ambiguous = false;
        candidate = null;
        vanished = null;
        files = default;
        var path = MemoryMarshal.Cast<byte, char>(buffer.AsSpan(0, PageSize));
        UInt128 required = parents.RequiredReplay;
        if (required != 0 && deferred != null) return Unconfirmed();
        foreach (ParentId id in parents.Items)
        {
            if (budget.Expired) return Lost(GapReason.TimeLimit);
            if (required != 0 && id.Extended && id.Value == required)
            {
                // Never substitute a cached location or a watch match for
                // the failed lookup. Reject a conflicting reopen now so
                // that a later timeout cannot turn it into a deferred probe.
                progress.Lookups++;
                using var retry = OpenById(id.Value, true);
                int error = retry.IsInvalid ? Marshal.GetLastPInvokeError() : 0;
                (missing ??= []).Add(id);
                if (!parents.CanReplayLink(missing, error)) return Unconfirmed();
                continue;
            }
            if (writes?.Matches(id) == true)
            {
                // The watch covers this edit and ParsePage already
                // withdrew its ID. Do not infer a physical parent name
                // or let another edit claim a single-write exception.
                matchedWrites++;
                worktreeParents++;
                files.DataWrite = files.RuleWrite = null;
                capture = null;
                continue;
            }
            if (locations.IsOutside(id))
            {
                capture?.Locate(id, null);
                progress.OutsideHits++;
                continue;
            }
            progress.Lookups++;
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
                    progress.Stage = ReadStage.History;
                    budget.Extend();
                    if (ConfirmNtfsDeletes(id.Value, start, end, buffer, budget,
                        out ntfs, out bool timedOut))
                    {
                        unlinkTarget = id.Value;
                        capture = null;
                        progress.Stage = ReadStage.Parents;
                        continue;
                    }
                    if (timedOut) return Lost(GapReason.TimeLimit);
                }
                if (error == invalidParameter)
                {
                    if (required != 0) return Unconfirmed();
                    GapDetail = TransientBlocker(id);
                    if (GapDetail == null)
                    {
                        // The file may have been created before this read.
                        // Recheck all vanished directories in one replay.
                        budget.Extend(busy: true);
                        (missing ??= []).Add(id);
                        continue;
                    }
                    vanished = id;
                }
                return Lost(GapReason.ParentOpenFailed, error);
            }
            int length = ReadPath(directory, path);
            if (length == 0) return Lost(GapReason.ParentPathUnavailable);
            int before = changed.Count;
            if (!CollectDirectory(_root, path[..length], changed,
                id, ref candidate, locations))
            {
                if (!path[..length].StartsWith(_root, StringComparison.Ordinal))
                    GapDetail = GapDetailCode.DirectoryCasing;
                else if (path[..length].TrimEnd('\\').Length == _root.Length)
                {
                    progress.Stage = ReadStage.History;
                    if (candidate == null && ConfirmRootDeletion(id, budget) is { } tree)
                    {
                        candidate = [tree];
                        changed.Add("");
                    }
                    else if (budget.Expired) return Lost(GapReason.TimeLimit);
                    else if (capture != null && deferred == null && id.Extended &&
                        id.DeletedSubtree && VolumeFormat == "ReFS")
                    {
                        // No name can be inferred from the root ID. Keep
                        // every branch for one physical and watch proof.
                        files.UnmatchedTree = GapDetailCode.RootDeletion;
                        changed.Add("");
                    }
                    else GapDetail = GapDetailCode.RootDeletion;
                    progress.Stage = ReadStage.Parents;
                }
                else if (!id.Edits.Unsafe) GapDetail = GapDetailCode.IncompleteDeletion;
                else if (!id.Extended || capture == null ||
                    !id.DeletedSubtree || VolumeFormat != "ReFS")
                    GapDetail = GapDetailCode.MixedDeletion;
                else
                {
                    // Folding loses the intermediate parents. Preserve the
                    // surviving ID and force a full proof even if a sibling
                    // notification subsequently accounts for this name.
                    MixedParents = (MixedParents ?? 0) + 1;
                    files.UnmatchedTree ??= GapDetailCode.MixedDeletion;
                    changed.Add(path[(_root.Length + 1)..length]
                        .TrimEnd('\\').ToString().Replace('\\', '/'));
                }
                if (GapDetail != null) return Lost(GapReason.DeletedDirectory);
            }
            capture?.Locate(id, changed.Count == before ? null : changed[^1]);
            if (changed.Count == before &&
                path[..length].StartsWith(_root.AsSpan(0, 6), StringComparison.OrdinalIgnoreCase))
                locations.RememberOutside(id);
            // A deletion needs stronger proof from the watch below.
            // Keep unrelated ambiguity separate from that decision.
            if (changed.Count == before || id.DeletedSubtree) continue;
            string parent = changed[^1];
            locations.RememberLocal(id, parent);
            if (id.AmbiguousWorktreeChange(parent)) ambiguous = true;
            const StringComparison cmp = StringComparison.OrdinalIgnoreCase;
            if (parent.Equals(".git", cmp) || parent.StartsWith(".git/", cmp))
                continue;
            files.ObserveParent(id, parent);
            if (++worktreeParents == 1)
            {
                if (id.RuleWrite)
                    files.RuleWrite = new(parent, id.FirstChild, id.Value, id.Extended);
                if (id.DataWrite && !id.Ambiguous)
                    files.DataWrite = new(parent, id.FirstChild, id.Value, id.Extended);
            }
            else files.DataWrite = files.RuleWrite = null;
        }
        if (required != 0 && missing == null) return Unconfirmed();
        if (missing != null)
        {
            progress.Stage = ReadStage.History;
            var scope = required == 0 ? new TransientScope(ConfirmedGone) : null;
            if (!ConfirmTransientDirectories(missing, start, end, buffer, budget,
                scope, out var failed))
            {
                if (GapDetail != GapDetailCode.TransientTimeLimit) vanished = failed;
                return Lost(GapReason.ParentOpenFailed, 87);
            }
            transient = missing.Count;
            if (scope == null || scope.Parents.Count == 0) capture = null;
            else
            {
                if (capture == null || deferred != null || !capture.PrepareTransients(scope, budget))
                {
                    GapDetail = budget.Expired ? GapDetailCode.TransientTimeLimit :
                        GapDetailCode.TransientCapture;
                    return Lost(GapReason.ParentOpenFailed, 87);
                }
                // The complete capture has no other LINK or directory
                // movement. Never let an ordinary watch match
                // replace the mandatory physical proof of both parents.
                LinksChanged = false;
                files.LinkParents = null;
                files.UnsafeDirectory = false;
                files.UnmatchedTree = GapDetailCode.TransientBoundary;
            }
        }
        if (files.UnmatchedTree != null)
        {
            budget.Extend(busy: true);
            // Keep every LINK for the mandatory physical boundary proof
            // after both watches drain. A partial capture or a separate
            // parentless close cannot establish that proof.
            if (capture == null || deferred != null)
            {
                GapDetail = GapDetailCode.MixedCapture;
                return Lost(budget.Expired ? GapReason.TimeLimit : GapReason.DeletedDirectory);
            }
            candidate = null;
            files.DataWrite = files.RuleWrite = null;
            ambiguous = true;
        }
        if (budget.Expired) return Lost(GapReason.TimeLimit);
        if (unlinkTarget != 0) pendingNtfs = ntfs.Pending;
        return DrainResult.Complete;

        static DrainResult Unconfirmed() => DrainResult.Lost(GapReason.ParentOpenFailed,
            GapDetailCode.TransientDeletionUnconfirmed, 87);
    }

    private DeletedTree? ConfirmRootDeletion(ParentId id, ReadBudget budget)
    {
        if (capture == null || deferred != null || VolumeFormat != "ReFS") return null;
        if (!LinksChanged)
            return capture.IsTransientRootProbe(id, budget) ? TransientRootProbe.Tree : null;
        // A hard link change only confirms the final removal of the directory.
        return capture.IsRootLinkChange(id, budget)
            ? new("", 1) { LeafLinkChanged = true, KnownPath = locations.RemovedName(id) }
            : null;
    }

    internal static GapDetailCode? TransientBlocker(ParentId id)
    {
        if (!id.Extended) return GapDetailCode.TransientUnsupportedId;
        // Report edits that veto replay even if a terminal event arrives
        // later. Aggregate file counts cannot identify separate lifetimes.
        if (id.DirectoryMove) return GapDetailCode.TransientDirectoryMove;
        if (id.LinkChanged) return GapDetailCode.TransientLinkChange;
        if (id.UnsafeDirectory) return GapDetailCode.TransientUnsafeDirectory;
        return id.TransientEnd ? null : GapDetailCode.TransientMissingLinkClose;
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

    private static bool ReadPage(SafeFileHandle volume, ulong journal, long start, Span<byte> buffer,
        out int size, uint reasons = uint.MaxValue)
    {
        // READ_USN_JOURNAL_DATA_V1. 不等待关闭或更多记录.
        Span<byte> request = stackalloc byte[48];
        request.Clear();
        WriteInt64LittleEndian(request, start);
        WriteUInt32LittleEndian(request[8..], reasons);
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

        internal int RecordBytes { get; private set; }
        internal bool TimedOut { get; private set; }
        internal bool Exceeded(int limit) => pages > limit;

        internal bool Replay(ref long position, long through, Accept accept,
            int limit = BasePages, bool filtered = false)
        {
            TimedOut = false;
            while (position < through)
            {
                if (++pages > limit) return false;
                if (budget.Expired)
                {
                    TimedOut = true;
                    return false;
                }
                var page = read(position).Span;
                if (page.Length is < 8 or > PageSize) return false;
                long next = ReadInt64LittleEndian(page);
                // A reason filter may skip a whole range of records.
                if (page.Length == 8 && (!filtered || next <= position)) return false;
                long minimum = position;
                for (var data = page[8..]; !data.IsEmpty;)
                {
                    int size = RecordSize(data, minimum, next,
                        out long usn, out bool extended);
                    if (size == 0 || !extended ||
                        ReadUInt16LittleEndian(data[6..]) != 0) return false;
                    if (usn >= through) break;
                    RecordBytes = size;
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
        int firstLength = data.Length;
        long previous = position;
        int previousParent = -1;
        while (!data.IsEmpty)
        {
            if (budget.Expired)
            {
                error = PageError.TimeLimit;
                return false;
            }
            int size = RecordSize(data, previous, next, out long usn, out bool extended);
            if (size == 0) return false;
            budget.Records++;
            bool invalid = usn == previous && data.Length != firstLength ||
                ReadUInt16LittleEndian(data[6..]) != 0;
            if (invalid)
                source?.capture?.RejectIncompleteJournal();
            previous = usn;
            var id = ReadId(data[(extended ? 24 : 16)..], extended);
            var child = ReadId(data[8..], extended);
            int offset = extended ? 56 : 40;
            uint reason = ReadUInt32LittleEndian(data[offset..]);
            var attrs = (FileAttributes)ReadUInt32LittleEndian(
                data[(offset + 12)..]);
            bool directory = (attrs & FileAttributes.Directory) != 0;
            source?.indexObservations?.Observe(usn, child.Value, id.Value, reason,
                ReadUInt32LittleEndian(data[(offset + 4)..]), attrs, extended && !invalid);
            source?.writes?.Observe(id, child.Value, reason, attrs);
            if (source?.pendingNtfs is { } saved &&
                saved.Conflicts(id.Value, child.Value, usn, reason))
                source.pendingNtfs = null;
            if (source?.ntfsDestination is { } seed &&
                (!extended || !seed.Allows(id.Value, child.Value, reason,
                    ReadUInt32LittleEndian(data[(offset + 4)..]), attrs)))
                source.ntfsDestination = null;
            if (directory) source?.locations.Observe(child, reason, id.Value, usn);
            const uint closedDelete = 0x80000200;
            const FileAttributes special = FileAttributes.ReparsePoint | FileAttributes.Device;
            bool removed = reason == closedDelete && (attrs & special) == 0;
            const uint dataWrite = 0x7, basic = 0x8000, hardLink = 0x10000, close = 0x80000000;
            bool directoryLinkClosed = reason == (hardLink | close) && attrs == FileAttributes.Directory;
            race?.Observe(id, child, directory && removed,
                directoryLinkClosed && extended && !invalid && id.Value != 0 &&
                child.Value != 0 && child.Value != id.Value && ReadUInt32LittleEndian(data[60..]) == 0);
            // A link outside the worktree may share a tracked file.
            // Test before collapsing deleted parents or scoping paths.
            if (source != null && (reason & hardLink) != 0)
                source.LinksChanged = true;
            // A directory removal can collapse a whole forest into
            // one parent. Invalidate the deleted files by ID first.
            const uint security = 0x800, rename = 0x3000, delete = 0x200;
            if (!directory && (reason & (dataWrite | basic | hardLink |
                security | rename | delete)) != 0)
                observeFile?.Invoke(child.Value);
            if (id.Value == 0)
            {
                // Keep all earlier writes and link changes. Only the
                // final close can be explained by a separate history read.
                if (source == null || !extended || reason != 0x80000200 ||
                    attrs != FileAttributes.Archive &&
                    (attrs != FileAttributes.Normal || source.VolumeFormat != "ReFS") ||
                    ReadUInt32LittleEndian(data[60..]) != 0 ||
                    !(source.deferred ??= new()).Add(child.Value, usn))
                {
                    if (source != null)
                        source.GapDetail = directory ? GapDetailCode.ParentlessDirectory :
                            (reason & hardLink) != 0 ? GapDetailCode.ParentlessLinkChange :
                            (reason & dataWrite) != 0 ? GapDetailCode.ParentlessDataChange :
                            GapDetailCode.UnclassifiedParentlessRecord;
                    error = PageError.MissingParent;
                    return false;
                }
                source.capture?.RecordTerminal(source.deferred);
                source.snapshots?.Observe(0, child.Value, reason, attrs, 0);
                data = data[size..];
                continue;
            }
            // Siblings often arrive together. A directory deletion can
            // move the last slot, so recheck its bounds and full ID.
            int parent = (uint)previousParent < (uint)count &&
                parents[previousParent].Key == id.Key
                ? previousParent : FindId(parents[..count], id, positions);
            bool first = parent < 0;
            if (first)
            {
                if (source?.writes is { } writes && source.capture != null &&
                    writes.NeedsCloseCheck(id, child.Value, reason, attrs, source.locations) &&
                    source.VolumeFormat == "ReFS")
                    source.writes = null;
                if (count == InlineParents)
                {
                    budget.Extend(busy: true);
                    if (budget.Expired)
                    {
                        error = PageError.TimeLimit;
                        return false;
                    }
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
            previousParent = parent;

            // One notification can cover repeated writes to one file.
            // It cannot account for a sibling, an ACL change or a
            // directory swap. Keep that uncertainty across page breaks.
            const uint create = 0x100;
            const uint reparse = 0x100000;
            source?.capture?.Record(id, child.Value, reason, attrs,
                ReadUInt32LittleEndian(data[(offset + 4)..]));
            source?.snapshots?.Observe(id.Value, child.Value, reason, attrs,
                ReadUInt32LittleEndian(data[(offset + 4)..]));
            ref var current = ref parents[parent];
            // Keep the general mixed-delete veto. A separate, narrower
            // sequence can be checked against the surviving parent and
            // exact watch events. Removing one of several names reports
            // HARD_LINK_CHANGE, not the final FILE_DELETE | CLOSE.
            // A timestamp restored after writing a rule is still a rule
            // change. Never extend the ordinary data-only proof to it.
            bool same = reason != 0 && current.SameFile(child.Value, attrs);
            bool pureWrite = same && (reason & ~(dataWrite | close)) == 0 &&
                (first ? (reason & dataWrite) != 0 : current.DataWrite);
            const uint write = dataWrite | basic;
            current = current with
            {
                Edits = current.Edits.Record(child.Value, reason, attrs),
                DataWrite = pureWrite,
                RuleWrite = same && (reason & ~(write | close)) == 0 &&
                    (first ? (reason & write) != 0 : current.RuleWrite),
                LinkChanged = current.LinkChanged || (reason & hardLink) != 0,
                NameChanged = current.NameChanged || (reason & (create | delete | rename)) != 0,
                UnsafeDirectory = current.UnsafeDirectory || directory &&
                    (reason & (rename | reparse | hardLink | security)) != 0,
                DirectoryMove = current.DirectoryMove || directory && (reason & rename) != 0,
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

            // A folder can vanish after LINK | CLOSE without a directory
            // delete. This is only a hint to replay, never evidence by itself.
            if (directoryLinkClosed)
            {
                int ended = FindId(parents[..count], child, positions);
                if (ended >= 0) parents[ended] = parents[ended] with { TransientEnd = true };
            }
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

    internal string[]? ResolveLocalLinks(FileWrite write, ReadBudget budget) =>
        ResolveLinks(write, [], localOnly: true, budget);

    internal string[]? ResolveLinks(FileWrite write, List<PathChange> notifications,
        bool localOnly = false, ReadBudget budget = default)
    {
        const int openReparsePoint = 0x00200000;
        using var file = OpenById(write.Child, write.Extended, BackupSemantics | openReparsePoint);
        return WorktreeLinks.Resolve(_root[4..], write, file, notifications, localOnly, budget);
    }

    internal string? ResolveChild(FileWrite write, bool directory) =>
        ResolveChild(write, directory, _root);

    // Enumeration certificates do not include a link count. Require the
    // current single name to predate the whole continuous observation.
    internal string? ResolvePriorChild(FileWrite write) =>
        _cursor is { } end && end.Journal == opened.Journal && end.Next >= opened.Next
            ? ResolveChild(write, false, _root, opened.Next) : null;

    private string? ResolveChild(FileWrite write, bool directory, string root, long? before = null)
    {
        if (write.Parent == null || write.ParentId == 0 ||
            write.Child == 0 || write.Child == write.ParentId) return null;
        const int openReparsePoint = 0x00200000;
        const int flags = BackupSemantics | openReparsePoint;
        Span<char> path = stackalloc char[4096];
        try
        {
            using var parent = OpenById(write.ParentId, write.Extended, flags);
            if (parent.IsInvalid) return null;
            string expected = write.Parent.Length == 0 ? root :
                root + "\\" + write.Parent.Replace('/', '\\');
            int length = ReadPath(parent, path);
            if (!path[..length].SequenceEqual(expected)) return null;

            using var file = OpenById(write.Child, write.Extended, flags);
            if (file.IsInvalid || !directory &&
                FileIdentity.Inspect(file) != FileIdentity.Links.Single)
                return null;
            if (before is { } limit && (FileUsn(file, write.Child, write.ParentId) is not { } usn ||
                usn <= 0 || usn >= limit)) return null;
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
            return write.Parent.Length == 0 ? leaf.ToString() : write.Parent + "/" + leaf.ToString();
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
        DirectoryLocations? locations = null)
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
                (candidate ??= []).Add(new(parent, 2)
                {
                    Rewritten = true,
                    KnownPath = parent.Length == 0 ? locations?.RemovedName(id) : null
                });
            }
            else
            {
                if (edits.Unsafe || edits.Pending != 0 || edits.Removed < 2 ||
                    edits.Direct == 0 || edits.Direct >= edits.Removed ||
                    edits.Created - edits.DirectCreated > edits.Removed - edits.Direct)
                    return false;
                (candidate ??= []).Add(new(parent, edits.Removed,
                    edits.Direct, edits.Created, edits.DirectCreated)
                {
                    KnownPath = edits.Direct == 1 && edits.Created == 0
                        ? locations?.RemovedName(id) : null
                });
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
