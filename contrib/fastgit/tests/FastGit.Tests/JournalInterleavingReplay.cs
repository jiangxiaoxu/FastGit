using static System.Buffers.Binary.BinaryPrimitives;
using static FastGit.IndexFixture;
using static FastGit.JournalFence;

namespace FastGit;

public sealed partial class JournalFenceTests
{
    internal enum Disturbance
    {
        None, NoBirth, MissingMoveEnd, Ancestor, ReturnedAncestor, PathOverlap, ConflictingLink, Gap, Suffix
    }
    internal readonly record struct ReplayResult(string Decision, byte ById, byte Live, byte Published);

    // The old reader has already inspected the files. U unlinks an open
    // file and D closes it without a parent. ONR is a directory move.
    // E changes a tracked file, L changes a link under another name.
    // '|' starts the last query. CWF (create/write/close) can also be
    // interleaved explicitly instead of coming from the historical read.
    private static Row JournalStep(char step, Disturbance fault) => step switch
    {
        'C' => new(41, 42, 0x100),
        'W' => new(41, 42, 0x102),
        'F' => new(41, 42, 0x80000102),
        'U' => new(41, 42, LinkClose),
        'D' => new(0, 42, DeleteClose),
        'O' => new(1, 3, 0x1000, Dir),
        'N' => new(fault == Disturbance.ReturnedAncestor ? 77u : 2u, 3, 0x2000, Dir),
        'R' => new(fault == Disturbance.ReturnedAncestor ? 77u : 2u, 3, 0x80002000, Dir),
        // Modify a descendant while outside the watch, then return the
        // very same directory to its original parent and spelling.
        'A' => new(3, 53, 0x80000002),
        'o' => new(77, 3, 0x1000, Dir),
        'n' => new(1, 3, 0x2000, Dir),
        'r' => new(1, 3, 0x80002000, Dir),
        'E' => new(11, 12, 0x80000002),
        'L' => new(10, fault == Disturbance.ConflictingLink ? 42u : 13u, LinkClose),
        _ => throw new ArgumentException($"Unknown journal step {step}")
    };

    private static readonly GitIndex ReplayIndex = GitIndex.Parse(Create(2, [
        Entry("alias"), Entry("gone/old"), Entry("gone/sibling"), Entry("keep"),
        Entry("left/old/item"), Entry("left/other"), Entry("matched/edit"), Entry("right/other")
    ]));
    private static readonly byte[] ReplayRecords = SeedReplay();

    private static byte[] SeedReplay()
    {
        uint[] ids = [13, 42, 43, 50, 53, 51, 12, 52];
        byte[] records = new byte[20 * ids.Length];
        for (int i = 0; i < ids.Length; i++)
        {
            WriteInt32LittleEndian(records.AsSpan(i * 20), i);
            WriteUInt128LittleEndian(records.AsSpan(i * 20 + 4), Id(ids[i]));
        }
        return records;
    }

    internal static ReplayResult ReplayJournal(string order, Disturbance fault, int width)
    {
        var cache = new TrackedCache(ReplayIndex);
        Assert.True(cache.Apply(ReplayRecords, []));
        var fills = new CacheFills();
        var ticket = fills.Begin(1, CacheKind.Tracked, "stat", false);
        void Observe(UInt128 id) { cache.Invalidate(id); fills.Observe(id); }

        int cut = order.IndexOf('|');
        string prefix = order.Contains('C') ? "" : fault == Disturbance.NoBirth ? "WF" : "CWF";
        string active = order[(cut + 1)..];
        if (fault == Disturbance.NoBirth) active = active.Replace("C", "");
        if (fault == Disturbance.MissingMoveEnd) active = active.Replace("R", "");
        if (fault == Disturbance.ReturnedAncestor) active += "Aonr";
        string history = prefix + order[..cut] + active;
        long from = 100 + prefix.Length + cut, end = 100 + history.Length;
        string owner = fault switch
        {
            Disturbance.Ancestor or Disturbance.PathOverlap => "right/new/gone",
            Disturbance.ReturnedAncestor => "left/old/gone",
            _ => "gone"
        };
        byte[] Encode(string steps, long start)
        {
            var rows = steps.Select(c => JournalStep(c, fault)).ToArray();
            var page = Page(start, start + rows.Length, rows.Select(r => ((ushort)3, Id(r.Parent))).ToArray());
            for (int i = 0; i < rows.Length; i++)
            {
                var record = page.AsSpan(8 + i * 80);
                WriteUInt128LittleEndian(record[8..], Id(rows[i].Child));
                WriteUInt32LittleEndian(record[56..], rows[i].Reason);
                WriteUInt32LittleEndian(record[68..], (uint)rows[i].Attributes);
            }
            return page;
        }

        var batch = new ImportedDirectories();
        var deletes = new DeferredDeletes();
        var budget = new ReadBudget(new TestClock(), largeRead: true);
        budget.Extend(busy: true);
        HashSet<string> links = new(StringComparer.Ordinal);
        List<PathChange> watch = [];
        // ParsePage without a live volume dispatches the parentless close
        // back to us as MissingParent. It still revokes the ID first.
        void Drain(string steps, long cursor, bool current)
        {
            var parents = new ParentId[steps.Length];
            int count = 0;
            for (int i = 0; i < steps.Length;)
            {
                int length = Math.Min(width, steps.Length - i);
                int close = steps.IndexOf('D', i, length);
                if (close >= 0) length = close - i + 1;
                var page = Encode(steps.Substring(i, length), cursor);
                bool parsed = JournalFence.ParsePage(page, ref cursor, parents, ref count,
                    ref budget, out var error, observeFile: Observe);
                if (close < 0) Assert.True(parsed);
                else
                {
                    Assert.False(parsed);
                    Assert.Equal(PageError.MissingParent, error);
                    cursor += length;
                    Assert.True(deletes.Add(Id(42), cursor - 1));
                }
                i += length;
            }
            if (!current) return;
            foreach (char step in steps)
            {
                var row = JournalStep(step, fault);
                if (row.Parent == 0) batch.RecordTerminal();
                else batch.Record(new(Id(row.Parent), true), Id(row.Child), row.Reason, row.Attributes);
                switch (step)
                {
                    case 'C': watch.Add(new(owner + "/old", ChangeKind.Added)); break;
                    case 'U': watch.Add(new(owner + "/old", ChangeKind.Removed)); break;
                    case 'O' when fault == Disturbance.ReturnedAncestor:
                        watch.Add(new("left/old", ChangeKind.Removed)); break;
                    case 'N' when fault == Disturbance.ReturnedAncestor: break;
                    case 'n': watch.Add(new("left/old", ChangeKind.Added)); break;
                    case 'O': watch.Add(new("left/old", ChangeKind.RenamedFrom)); break;
                    case 'N': watch.Add(new("right/new", ChangeKind.RenamedTo)); break;
                    case 'E': watch.Add(new("matched/edit", ChangeKind.Modified)); break;
                    case 'L': watch.Add(new("links/other", ChangeKind.Added)); break;
                }
            }
            foreach (var parent in parents.AsSpan(0, count))
            {
                string? name = (uint)(parent.Value >> 80) switch
                {
                    1 => "left", 2 => "right", 3 => "left/old", 10 => "links",
                    11 => "matched", 41 => owner, 77 => null,
                    _ => throw new InvalidOperationException()
                };
                batch.Locate(parent, name);
                if (parent.LinkChanged && name != null) links.Add(name);
            }
        }

        Drain(order[..cut], 100 + prefix.Length, false);
        Drain(active, from, true);
        byte byId = cache.Bitmap()[0];
        if (fault == Disturbance.Gap) batch.RejectIncompleteJournal();

        ReplayResult Finish(string decision)
        {
            if (decision == "scoped")
            {
                cache.Invalidate(watch);
                fills.Observe(watch);
            }
            else
            {
                fills.Clear();
                cache = new(ReplayIndex);
            }
            byte live = cache.Bitmap()[0];
            if (fills.Take(1, ticket, out var ids, out var paths) != null)
                Assert.True(cache.Apply(ReplayRecords, ids, paths));
            return new(decision, byId, live, cache.Bitmap()[0]);
        }

        // Historical pages must never deliver active notifications twice.
        long position = 100;
        foreach (var steps in history.Chunk(width))
            if (!deletes.Replay(Encode(new(steps), position), ref position, end,
                collectRemoved: true, moveStart: from))
                return Finish("history");
        Assert.Equal(end, position);
        const string root = @"E:\tree";
        string directory = root + "\\" + owner.Replace('/', '\\');
        FileIdentity? Identify(string path) => new(1, Id(path switch
        {
            root + @"\right\new" when fault == Disturbance.PathOverlap => 62,
            root + @"\right\new" or root + @"\left\old" => 3,
            root + @"\left" => 1, root + @"\right" => 2, root => 60, _ => 61
        }));
        if (!deletes.Confirm(id => id == Id(41), [(directory, new(1, Id(41)))], Identify) ||
            !deletes.TryScope(root, directory, 1)) return Finish("identity");
        if (!batch.VerifyTerminals(deletes, from, links.Count == 0 ? null : links, budget))
            return Finish("terminals");

        var checks = BoundaryChecks with
        {
            Gone = id => id == Id(42),
            Confirm = (ids, _) => fault != Disturbance.Suffix &&
                ids.IsSupersetOf([Id(1), Id(2), Id(3)]) &&
                (!active.Contains('U') || ids.IsSupersetOf([Id(41), Id(42)])),
            Watch = links.Count == 0 ? null : new(watch, (_, _) => null)
        };
        var plan = batch.CheckBoundaries([], true, (file, _) => file.Parent + "/new",
            checks, budget, new(watch, _ => false));
        if (plan == null) return Finish("boundaries");
        plan.Value.Apply(watch, Observe);
        foreach (string parent in deletes.ScopedParents!)
            watch.Add(new(parent, ChangeKind.Removed));
        return Finish("scoped");
    }
}
