using static System.Buffers.Binary.BinaryPrimitives;
using static FastGit.IndexFixture;
using static FastGit.JournalFence;

namespace FastGit;

public sealed partial class JournalFenceTests
{
    internal enum RefsView { Replace, SharedParent, SeparateParents, Neighbor, Outside }
    internal enum RefsFault
    {
        None, MissingClose, MissingBasic, WrongTarget, Reappeared, NoBirth,
        AsParent, JournalReset, LostPage, LostLink, Parent, Suffix, NoTerminalProof, LateSuffix
    }

    // Alias slots have IDs from the journal but no matching name. The
    // opposite holds for the cached names below each affected parent.
    private static readonly GitIndex RefsIndex = GitIndex.Parse(Create(2, [
        Entry("alias/a"), Entry("alias/b"), Entry("edit/item"), Entry("keep"),
        Entry("one/item"), Entry("one/other"), Entry("runs/other"), Entry("stage/other")
    ]));
    private static readonly byte[] Replaced = SeedReplay(22, 31, 71, 72, 73, 74, 75, 76);
    private static readonly byte[] Unlinked = SeedReplay(41, 51, 71, 72, 73, 74, 75, 76);

    private static Row[] Written(uint parent, uint id) =>
        [new(parent, id, 0x100), new(parent, id, 0x102), new(parent, id, 0x80000102)];

    private static Row[] Renamed(uint from, uint to, uint id) =>
        [new(from, id, 0x1000), new(to, id, 0x2000), new(to, id, 0x80002000)];

    // BTD creates, populates and removes a temporary tree. S commits its
    // sibling. X sends another new file through the tree and back before
    // removal. ORA moves the old file away, installs its replacement at
    // the original name and finally resets and deletes the retired file.
    internal static ReplayResult ReplayReplacement(string order, RefsFault fault, int width)
    {
        const FileAttributes normal = FileAttributes.Normal;
        Row[] Reset(uint id) => [
            new(30, id, 0x8000, normal), new(30, id, 0x80008000, normal), new(30, id, Deleted, normal)
        ];
        Row[] Step(char step) => step switch
        {
            'B' => [new(10, 11, 0x100, Dir), new(10, 11, 0x80000100, Dir)],
            'T' => [.. Written(11, 12), .. Renamed(11, 11, 12)],
            'D' => [new(11, 12, Deleted), new(10, 11, Deleted, Dir)],
            'S' => [.. Written(10, 13), .. Renamed(10, 10, 13)],
            'X' => [.. Written(30, 32), .. Renamed(30, 11, 32),
                new(11, 32, 0x80000000), .. Renamed(11, 30, 32), .. Reset(32)],
            'O' => [new(30, 31, 0x100), new(30, 31, 0x102), new(30, 31, 0x103),
                new(30, 31, 0x80000103), new(30, 31, 1), new(30, 31, 0x80000001),
                .. Renamed(20, 30, 22)],
            'R' => Renamed(30, 20, 31),
            'A' => Reset(22),
            'E' => [new(70, 71, 0x80000002)],
            _ => throw new ArgumentException(order)
        };
        var rows = order.SelectMany(Step).Where(row => fault switch
        {
            RefsFault.MissingClose => row != new Row(20, 31, 0x80002000),
            RefsFault.MissingBasic => row != new Row(30, 22, 0x8000, normal),
            RefsFault.NoBirth => row != new Row(30, 32, 0x100),
            _ => true
        }).ToArray();

        var cache = new ReplayCache(RefsIndex, Replaced);
        var batch = new ImportedDirectories();
        var budget = new ReadBudget(new TestClock(), largeRead: true);
        budget.Extend(busy: true);
        var start = new Watermark(1, 100, 100);
        var end = start with { Next = start.Next + rows.Length };
        var parents = ReadReplay(rows, start.Next, width, ref budget, cache.Observe, batch, out var closing);
        Assert.Null(closing);
        byte byId = cache.Bits;
        foreach (var parent in parents)
            batch.Locate(parent, (uint)(parent.Value >> 80) switch
            {
                10 => "runs", 20 => "one", 30 => "stage", 70 => "edit",
                _ => throw new InvalidOperationException()
            });
        List<PathChange> watch = [];
        if (order.Contains('E')) watch.Add(new("edit/item", ChangeKind.Modified));
        string? Resolve(FileWrite file, bool directory) => directory ? null : (uint)(file.Child >> 80) switch
        {
            13 => "runs/log",
            31 => fault == RefsFault.WrongTarget ? "stage/item" : "one/item",
            _ => null
        };
        bool Confirm(IReadOnlySet<UInt128> members, ReadBudget deadline)
        {
            // A separate, ordinary edit must not block a valid proof.
            // Reusing the retired ID in the identical suffix must veto it.
            uint id = fault == RefsFault.Suffix ? 22u : 91u;
            return CheckRotationSuffix(start, end, deadline, members,
                at => ReplayPage(at, [new(90, id, 0x80000002)]), () => end with { Next = end.Next + 1 });
        }
        var plan = batch.CheckBoundaries([], true, Resolve, BoundaryChecks with
        {
            Gone = id => id == Id(11) || id == Id(12) || id == Id(32) ||
                id == Id(22) && fault != RefsFault.Reappeared,
            Parent = file => fault != RefsFault.Parent || file.ParentId != Id(30),
            Confirm = Confirm
        }, budget, new(watch, _ => false));
        if (plan == null) return cache.Finish(batch.BoundaryFailure?.ToString() ?? "fallback", watch, byId);
        plan.Value.Apply(watch, cache.Observe);
        return cache.Finish("scoped", watch, byId);
    }

    // The same closed handles are read by several worktrees on a volume.
    // Compare a fresh replay of the complete history to a continuous reader
    // whose journal no longer retains the births. A second | splits closes
    // into distinct reads and exercises retirement of only the first ID.
    internal static ReplayResult ReplayDelayed(string order, RefsView view, RefsFault fault,
        int width, bool retained)
    {
        uint other = view == RefsView.SharedParent ? 40u : 50u;
        Row[] Step(char step) => step switch
        {
            'A' => Written(40, 41), 'a' => Written(other, 51),
            'R' => Renamed(40, 40, 41), 'r' => Renamed(other, other, 51),
            'U' => [new(40, 41, LinkClose)], 'u' => [new(other, 51, LinkClose)],
            'D' => [new(0, 41, Deleted)], 'd' => [new(0, 51, Deleted)],
            'E' => [new(70, 71, 0x80000002)],
            'C' => [new(70, 75, 0x80000000)], 'c' => [new(70, 79, 0x80000000)],
            _ => throw new ArgumentException(order)
        };
        var groups = order.Split('|');
        var cache = new ReplayCache(RefsIndex, Unlinked);
        var history = groups[0].SelectMany(Step).ToList();
        if (fault == RefsFault.NoBirth) history.Remove(new(40, 41, 0x100));
        var budget = new ReadBudget(new TestClock(), largeRead: true);
        budget.Extend(busy: true);
        var first = new Watermark(1, 100, 100);
        var start = first with { Next = first.Next + history.Count };
        var prefix = new DeferredDeletes.Prefix();
        DeferredDeletes? pending = null;
        List<PathChange> watch = [];
        byte? beforeRecovery = null;
        ReplayResult Finish(string stage) => cache.Finish(stage, watch, beforeRecovery ?? cache.Bits);
        try
        {
            ReadReplay(history.ToArray(), first.Next, width, ref budget, cache.Observe, null,
                out _, (page, at, reader) =>
                {
                    if (retained) return;
                    long next = ReadInt64LittleEndian(page);
                    if (pending != null && !pending.Continue(page, at, next, null))
                    {
                        pending = null;
                        prefix.Dispose();
                    }
                    pending = prefix.Remember(page, at, next, next < start.Next, reader.LinksChanged, pending);
                });
        }
        finally { prefix.Dispose(); }
        if (!retained && (pending == null || !pending.Publish(first, start))) return Finish("birth");

        foreach (string group in groups.Skip(1))
        {
            var rows = group.SelectMany(Step).ToList();
            if (fault == RefsFault.AsParent && group.Contains('D')) rows.Insert(0, new(41, 91, 0x80000002));
            if (group.Contains('E')) watch.Add(new("edit/item", ChangeKind.Modified));
            history.AddRange(rows);
            // The open survivor has no physical verification. Leave its
            // unlink in the journal until its own terminal drain.
            long oldest = start.Next;
            if (groups.Length == 3 && group == groups[1])
            {
                uint survivor = group.Contains('D') ? 51u : 41u;
                oldest = first.Next + history.FindIndex(row => row.Child == survivor && row.Reason == LinkClose);
                if (fault == RefsFault.LostLink) oldest++;
            }
            if (fault == RefsFault.LostPage) oldest = start.Next + 1;
            var end = new Watermark(fault == RefsFault.JournalReset ? 2UL : 1UL,
                retained ? first.First : oldest, start.Next + rows.Count);
            if (pending != null && !pending.Covers(start, end)) return Finish("continuity");
            var batch = new ImportedDirectories();
            var parents = ReadReplay(rows.ToArray(), start.Next, width, ref budget, cache.Observe, batch,
                out var closing, (page, at, reader) =>
                {
                    if (pending != null && !pending.Continue(page, at, ReadInt64LittleEndian(page),
                        ReplayClosing(reader))) pending = null;
                });
            var deletes = Assert.IsType<DeferredDeletes>(closing);
            if (retained)
            {
                long at = first.Next;
                foreach (var slice in history.Chunk(width))
                    if (!deletes.Replay(ReplayPage(at, slice), ref at, end.Next)) return Finish("history");
                Assert.Equal(end.Next, at);
            }
            else if (pending == null || !deletes.Restore(pending, start.Next, end, 512 * 1024))
                return Finish("memory");

            HashSet<UInt128> resolved = [];
            if (!deletes.Confirm(id => (fault != RefsFault.Parent || id != Id(40)) && resolved.Add(id)))
                return Finish("parent");
            Assert.True(resolved.SetEquals(group.Where(c => c is 'D' or 'd')
                .Select(c => Id(c == 'D' ? 40u : other))));
            foreach (var id in resolved)
            {
                bool local = view != RefsView.Outside && (id == Id(40) || view != RefsView.Neighbor);
                string parent = id == Id(40) ? "one" : "stage";
                string root = local ? @"E:\tree\" : @"E:\other\";
                if (deletes.TryScope(@"E:\tree", root + parent, resolved.Count) != local)
                    return Finish("scope");
            }
            if (deletes.ScopedParents != null)
                foreach (var path in deletes.ScopedParents) watch.Add(new(path, ChangeKind.Removed));
            if (fault == RefsFault.Suffix && group.Contains('D'))
            {
                long at = end.Next;
                if (!deletes.Replay(ReplayPage(at, [new(90, 41, 1)]), ref at, end.Next + 1))
                    return Finish("suffix");
            }
            // Cc are two independent bare CLOSE records with no names
            // from the watch. One revokes an ID and a different cached
            // spelling. Only the verified terminals may be set aside.
            if (group.Contains('C'))
            {
                beforeRecovery = cache.Bits;
                foreach (var parent in parents) batch.Locate(parent, "edit");
                if (fault != RefsFault.NoTerminalProof) batch.VerifyLateTerminals(deletes, start.Next);
                string? Resolve(FileWrite file, bool _) => file.Child == Id(75) ? "edit/item" :
                    fault == RefsFault.WrongTarget ? null : "edit/other";
                var plan = batch.CheckWrites(["edit"], Resolve, budget, BoundaryChecks with
                {
                    Confirm = (ids, deadline) => ids.SetEquals([Id(70), Id(75), Id(79)]) &&
                        CheckRotationSuffix(start, end, deadline, ids,
                            at => ReplayPage(at, [new(90, fault == RefsFault.LateSuffix ? 79u : 91u, 1)]),
                            () => end with { Next = end.Next + 1 })
                });
                if (plan == null) return Finish(batch.LateWriteFailure?.ToString() ?? "fallback");
                plan.Value.Apply(watch, cache.Observe);
            }
            pending = pending?.CopyExcept(deletes);
            if (pending != null && !pending.Publish(start, end)) return Finish("publish");
            start = end;
        }
        return Finish("scoped");
    }
}
