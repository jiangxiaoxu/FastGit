using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;
using static FastGit.IndexFixture;

namespace FastGit;

public sealed partial class IgnoreInputsTests
{
    // tT and dD are independent tracked and directory reads/publications.
    // I replaces the index, R is a journal-only write through another name
    // of an ignore file, W is an ordinary worktree edit. No volume required.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CacheInterleavingKeepsIndependentProofsAcrossGenerations(bool warm)
    {
        var initial = GitIndex.Parse(Create(2, [Entry("edit"), Entry("keep"), Entry("late"), Entry("stat")]));
        var next = GitIndex.Parse(Create(2, [Entry("added"), Entry("edit"), Entry("keep"),
            Entry("late"), Entry("stat", mode: 0x81ed)]));
        HashSet<string> changed = ["added", "stat"];
        var structural = initial.DirectoryChanges(next, changed);
        Assert.NotNull(structural);
        string root = Path.GetTempPath();
        var oldRule = Record(First, Name, contents: "*.tmp");
        var newRule = Record(First, Name, contents: "*.bin");
        // Keep's ID differs only in the high half from the rule's ID.
        var seed = Rows((0, 11), (1, Second.Id), (3, 12));
        int count = 0;
        foreach (string order in EventOrders.Merge("tT", "dD", "I", "R", "W"))
        {
            count++;
            if (Replay(order) is not { } problem) continue;
            string minimal = EventOrders.Smallest(order, candidate =>
                candidate.Contains('t') == candidate.Contains('T') &&
                candidate.Contains('d') == candidate.Contains('D') &&
                Replay(candidate) == problem);
            Assert.Fail($"{problem}, warm={warm}, order={order}, minimal={minimal}");
        }
        Assert.Equal(1260, count);

        string? Replay(string order)
        {
            var tracked = new TrackedCache(initial);
            var views = new DirectoryCache();
            var rules = new IgnoreInputs();
            var fills = new CacheFills();
            if (!tracked.Apply(seed, [])) return "tracked seed rejected";
            if (warm)
            {
                var baseline = new IgnoreInputs();
                if (!baseline.Read(oldRule, root) ||
                    rules.Merge("all", baseline) != IgnoreInputs.MergeResult.Merged ||
                    !views.Put("all", [1], [])) return "directory seed rejected";
            }
            Guid walk = default, stat = default;
            byte[] records = [], frame = [];
            byte marker = 0;
            int offset = 0;
            for (int i = 0; i < order.Length; i++)
            {
                var prefix = order.AsSpan(0, i + 1);
                switch (order[i])
                {
                    case 't':
                        stat = fills.Begin(1, CacheKind.Tracked, "stat", true);
                        records = prefix.Contains('W') ? Rows((offset + 2, 13)) :
                            Rows((offset, 11), (offset + 2, 13));
                        break;
                    case 'T':
                        if (fills.Take(1, stat, out var files, out var paths) != null &&
                            !tracked.Apply(records, files, paths)) return "tracked publication rejected";
                        break;
                    case 'd':
                        walk = fills.Begin(2, CacheKind.Directory, "all", views.Contains("all"));
                        frame = prefix.Contains('R') ? newRule : oldRule;
                        marker = (byte)(frame == newRule ? 3 : 2);
                        break;
                    case 'D':
                        if (fills.Take(2, walk, out var ids, out var delta) is not { } ticket) break;
                        var inputs = new IgnoreInputs();
                        if (!inputs.Read(frame, root)) return "rule frame rejected";
                        if (inputs.Intersects(ids) || inputs.Changed(root, First.Volume, delta)) break;
                        if (rules.Merge("all", inputs) != IgnoreInputs.MergeResult.Merged)
                            return "conflicting rule versions";
                        if (!views.Put("all", [marker], delta)) return "directory publication rejected";
                        fills.PublishedDirectory(ticket);
                        break;
                    case 'I':
                        fills.Clear();
                        tracked.Transition(next, changed);
                        views.Invalidate(structural);
                        offset = 1;
                        break;
                    case 'R':
                        tracked.Invalidate(First.Id);
                        fills.Observe(First.Id);
                        rules.Observe(First.Id);
                        if (!rules.Changed(root, First.Volume, [])) break;
                        views.Clear();
                        rules.Clear();
                        fills.Drop(CacheKind.Directory);
                        break;
                    case 'W':
                        List<PathChange> edits = [new("edit", ChangeKind.Modified)];
                        tracked.Invalidate(edits);
                        fills.Observe(edits);
                        views.Invalidate(edits);
                        break;
                }

                // Derive the expected state from the event order alone.
                // A completed read can survive I, an outstanding one cannot.
                int index = prefix.IndexOf('I'), rule = prefix.IndexOf('R'), write = prefix.IndexOf('W');
                int t = prefix.IndexOf('t'), publish = prefix.IndexOf('T');
                bool late = publish >= 0 && !(t < index && index < publish);
                int mask = (write < 0 ? 1 : 0) | 2 | (late ? 4 : 0) | (index < 0 ? 8 : 0);
                int expected = index < 0 ? mask : mask << 1;
                int actual = tracked.Bitmap()[0];
                if ((actual & ~expected) != 0) return "stale tracked entry";
                if (actual != expected || tracked.VerifiedId("keep") != Second.Id ||
                    late && tracked.VerifiedId("late") != 13)
                    return "lost independent tracked proof";

                int d = prefix.IndexOf('d'), done = prefix.IndexOf('D');
                bool fresh = done >= 0 && d > rule && !(d < index && index < done);
                int version = fresh ? (rule < 0 ? 2 : 3) : warm && rule < 0 ? 1 : 0;
                var view = views.Get("all", out var dirty);
                if ((view?[0] ?? 0) != version) return view == null ? "lost view" : "stale view";
                if (rules.Intersects([First.Id]) != (version != 0)) return "wrong rule lifetime";
                if (view == null) continue;
                int observed = fresh ? d : -1;
                var names = Encoding.UTF8.GetString(dirty).Split('\0', StringSplitOptions.RemoveEmptyEntries);
                if (names.Contains("added") != (index > observed) || names.Contains("edit") != (write > observed) ||
                    names.Any(name => name is not ("added" or "edit"))) return "wrong directory refresh scope";
            }
            return null;
        }
    }

    private static byte[] Rows(params (int Position, UInt128 Id)[] entries)
    {
        byte[] records = new byte[20 * entries.Length];
        for (int i = 0; i < entries.Length; i++)
        {
            WriteInt32LittleEndian(records.AsSpan(i * 20), entries[i].Position);
            WriteUInt128LittleEndian(records.AsSpan(i * 20 + 4), entries[i].Id);
        }
        return records;
    }
}
