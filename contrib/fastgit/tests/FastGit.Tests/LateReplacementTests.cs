using static System.Buffers.Binary.BinaryPrimitives;
using static FastGit.ImportedDirectories;
using static FastGit.IndexFixture;
using static FastGit.JournalFence;

namespace FastGit;

public sealed partial class JournalFenceTests
{
    private static readonly ParentId ReplaceParent = new(2, true);
    private static readonly LateWriteChecks ReplacementChecks = new(
        id => id == 3, file => file == new FileWrite("a", 3, 2, true),
        id => id == 7, (_, _) => true);
    private static readonly uint[] SwapReasons = [0x80000200, 0x1000, 0x2000, 0x80002000];

    private static ImportedDirectories ReplacementBatch(string parent = "a",
        int skip = -1, bool staged = false, uint prior = 0)
    {
        var batch = new ImportedDirectories();
        if (prior != 0) batch.Record(ReplaceParent, 4, prior, FileAttributes.Archive);
        if (staged)
            foreach (uint reason in new uint[] { 0x100, 0x102, 0x80000102 })
                batch.Record(ReplaceParent, 4, reason, FileAttributes.Archive);
        for (int i = 0; i < SwapReasons.Length; i++)
            if (i != skip)
                batch.Record(ReplaceParent, i == 0 ? 3u : 4u, SwapReasons[i], FileAttributes.Archive);
        batch.Locate(ReplaceParent, parent);
        return batch;
    }

    [Fact]
    public void LateReplacementRevokesBothIdsAndTheWholeParentAcrossPendingFills()
    {
        var cache = new TrackedCache(GitIndex.Parse(Create(2,
            [Entry("a/item"), Entry("a/sub/sibling"), Entry("keep"), Entry("old"), Entry("tmp")])));
        UInt128[] ids = [30, 31, 32, 3, 4];
        byte[] data = new byte[20 * ids.Length];
        for (int i = 0; i < ids.Length; i++)
        {
            WriteInt32LittleEndian(data.AsSpan(i * 20), i);
            WriteUInt128LittleEndian(data.AsSpan(i * 20 + 4), ids[i]);
        }
        Assert.True(cache.Apply(data, []));
        var fills = new CacheFills();
        var ticket = fills.Begin(1, CacheKind.Tracked, "stat", false);
        var page = Page(100, 104, (3, 2), (3, 2), (3, 2), (3, 2));
        for (int i = 0; i < SwapReasons.Length; i++)
        {
            var record = page.AsSpan(8 + i * 80);
            WriteUInt128LittleEndian(record[8..], i == 0 ? 3u : 4u);
            WriteUInt32LittleEndian(record[56..], SwapReasons[i]);
            WriteUInt32LittleEndian(record[68..], (uint)FileAttributes.Archive);
        }
        var budget = new ReadBudget(new TestClock());
        long cursor = 100;
        int count = 0;
        Assert.True(JournalFence.ParsePage(page, ref cursor, new ParentId[1], ref count,
            ref budget, out _, observeFile: id => { cache.Invalidate(id); fills.Observe(id); }));
        Assert.Equal(104, cursor);
        var plan = Assert.NotNull(ReplacementBatch().CheckWrites(["a"], (file, directory) =>
        {
            Assert.False(directory);
            Assert.Equal(new FileWrite("a", 4, 2, true), file);
            return "a/item";
        }, checks: ReplacementChecks with { Confirm = (members, _) => members.SetEquals([2, 3, 4]) }));
        List<PathChange> paths = [];
        plan.Apply(paths, _ => Assert.Fail("The journal already revoked both IDs."));
        Assert.Equal(new PathChange("a", ChangeKind.Removed), Assert.Single(paths));
        cache.Invalidate(paths);
        fills.Observe(paths);
        Assert.Equal((byte)0b00100, cache.Bitmap()[0]);
        Assert.NotNull(fills.Take(1, ticket, out var changed, out var delta));
        Assert.Equal(new UInt128[] { 3, 4 }, changed.Order());
        Assert.True(cache.Apply(data, changed, delta));
        Assert.Equal((byte)0b00100, cache.Bitmap()[0]);
    }

    [Fact]
    public void LateReplacementRequiresBothIdentitiesAndTheCompleteRename()
    {
        static string Live(FileWrite file, bool _) => file.Parent + "/item";
        var batch = ReplacementBatch(staged: true);
        Assert.NotNull(batch.CheckWrites(["a"], Live, checks: ReplacementChecks));
        Assert.Null(batch.CheckWrites(["a"], Live, checks: ReplacementChecks with { Gone = _ => false }));
        Assert.Null(batch.CheckWrites(["a"], Live, checks: ReplacementChecks with { Confirm = (_, _) => false }));
        foreach (string? name in new[] { null, "A/item", "b/item", "a/new/item", "a/.gitignore" })
            Assert.Null(batch.CheckWrites(["a"], (_, _) => name, checks: ReplacementChecks));
        foreach (string parent in new[] { "", ".git", "a/.git", ".gitattributes" })
            Assert.Null(ReplacementBatch(parent).CheckWrites([parent], Live, checks: ReplacementChecks));
        for (int i = 0; i < SwapReasons.Length; i++)
            Assert.Null(ReplacementBatch(skip: i).CheckWrites(["a"], Live, checks: ReplacementChecks));
        foreach (uint prior in new uint[] { 2, 0x100, 0x80000000, 0x80000102 })
            Assert.Null(ReplacementBatch(staged: true, prior: prior)
                .CheckWrites(["a"], Live, checks: ReplacementChecks));

        foreach (uint id in new uint[] { 2, 3, 4 })
        {
            batch = ReplacementBatch();
            var other = new ParentId(9, true);
            batch.Locate(other, null);
            batch.Record(other, id, 0x80000002, FileAttributes.Archive);
            Assert.Null(batch.CheckWrites(["a"], Live, checks: ReplacementChecks));
        }
    }

    [Fact]
    public void LateReplacementTemporaryMustAccountForEveryEventAtItsParent()
    {
        static ImportedDirectories Temp(string parent = "a", uint extra = 0, uint other = 9,
            bool alias = false, bool incomplete = false)
        {
            var batch = new ImportedDirectories();
            batch.Record(ReplaceParent, 3, 0x100, FileAttributes.Archive);
            if (!incomplete) batch.Record(ReplaceParent, 3, 0x102, FileAttributes.Archive);
            batch.Record(ReplaceParent, 3, 0x80000102, FileAttributes.Archive);
            if (extra != 0) batch.Record(ReplaceParent, extra, 0x80000002, FileAttributes.Archive);
            batch.Record(new(7, true), other, 0x80000002, FileAttributes.Archive);
            batch.Record(ReplaceParent, 3, 0x80000200, FileAttributes.Archive);
            batch.Locate(ReplaceParent, parent);
            batch.Locate(new(7, true), alias ? "A" : null);
            return batch;
        }
        static string? NoSurvivor(FileWrite _, bool __) => throw new InvalidOperationException();
        var checks = ReplacementChecks with { Confirm = (members, _) => members.SetEquals([2, 3]) };
        var plan = Assert.NotNull(Temp().CheckWrites(["a"], NoSurvivor, checks: checks));
        List<PathChange> paths = [];
        plan.Apply(paths, _ => Assert.Fail("The journal already revoked this ID."));
        Assert.Equal(new PathChange("a", ChangeKind.Removed), Assert.Single(paths));
        Assert.Null(Temp().CheckWrites(["a"], NoSurvivor, checks: checks with { Parent = _ => false }));
        Assert.Null(Temp().CheckWrites(["a"], NoSurvivor, checks: checks with { Gone = _ => false }));
        Assert.Null(Temp().CheckWrites(["a"], NoSurvivor, checks: checks with { Confirm = (_, _) => false }));
        var clock = new TestClock();
        var budget = new ReadBudget(clock);
        budget.Extend();
        Assert.Null(Temp().CheckWrites(["a"], NoSurvivor, budget, checks with
        {
            Gone = _ => { clock.Milliseconds = 100; return true; },
            Parent = _ => throw new InvalidOperationException("The first lookup used the budget.")
        }));
        foreach (var batch in new[] { Temp(extra: 3), Temp(extra: 4), Temp(other: 2), Temp(other: 3),
            Temp(alias: true), Temp(incomplete: true) })
            Assert.Null(batch.CheckWrites(["a"], NoSurvivor, checks: checks));
        foreach (string parent in new[] { "", ".git", "a/.git" })
            Assert.Null(Temp(parent).CheckWrites([parent], NoSurvivor, checks: checks with { Parent = _ => true }));
    }

    [Fact]
    public void LateReplacementWithExteriorRemovalRequiresAnIndependentVerifiedChain()
    {
        static ImportedDirectories Sample(bool missing = false, bool conflict = false,
            string? anchor = null, bool reuse = false, bool repeatCreate = false,
            bool lateChild = false)
        {
            var batch = new ImportedDirectories();
            var outside = new ParentId(7, true) { DeletedSubtree = true };
            foreach (uint reason in SwapReasons)
                batch.Record(ReplaceParent, reason == 0x80000200 ? 3u : 4u, reason, FileAttributes.Archive);
            batch.Record(ReplaceParent, 5, 0x80000102, FileAttributes.Archive);
            if (repeatCreate) batch.Record(outside, 8, 0x100, FileAttributes.Directory);
            batch.Record(outside, 8, 0x100, FileAttributes.Directory);
            batch.Record(outside, 8, 0x80000100, FileAttributes.Directory);
            batch.Record(new(8, true), conflict ? 4u : 9u, 0x80000200, FileAttributes.Archive);
            if (!missing) batch.Record(outside, 8, 0x80000200, FileAttributes.Directory);
            if (reuse) batch.Record(outside, 8, 0x80000102, FileAttributes.Archive);
            if (lateChild) batch.Record(new(8, true), 9, 0x80000102, FileAttributes.Archive);
            batch.Locate(outside, anchor);
            batch.Locate(ReplaceParent, "a");
            return batch;
        }
        static string Live(FileWrite file, bool _) => "a/" + file.Child;
        var checks = ReplacementChecks with
        {
            Confirm = (members, _) => members.SetEquals([2, 3, 4, 5, 7, 8])
        };
        Assert.NotNull(Sample().CheckWrites(["a"], Live, checks: checks));
        Assert.Null(Sample().CheckWrites(["a"], Live, checks: checks with { Outside = _ => false }));
        Assert.Null(Sample(missing: true).CheckWrites(["a"], Live, checks: checks));
        Assert.Null(Sample(conflict: true).CheckWrites(["a"], Live, checks: checks));
        Assert.Null(Sample(anchor: ".git").CheckWrites(["a"], Live, checks: checks));
        Assert.Null(Sample(reuse: true).CheckWrites(["a"], Live, checks: checks));
        Assert.Null(Sample(repeatCreate: true).CheckWrites(["a"], Live, checks: checks));
        Assert.Null(Sample(lateChild: true).CheckWrites(["a"], Live, checks: checks));
        // Widening the local rescan must not waive the exterior proof.
        var boundary = checks with { Parent = _ => true };
        Assert.NotNull(Sample().CheckBoundaries(["a"], false, Live, boundary));
        Assert.Null(Sample().CheckBoundaries(["a"], false, Live, boundary with { Outside = _ => false }));
        foreach (var invalid in new[] { Sample(missing: true), Sample(conflict: true),
            Sample(anchor: ".git"), Sample(reuse: true), Sample(repeatCreate: true), Sample(lateChild: true) })
            Assert.Null(invalid.CheckBoundaries(["a"], false, Live, boundary));
        var duplicate = Sample();
        duplicate.Locate(new(7, true), null);
        Assert.Null(duplicate.CheckWrites(["a"], Live, checks: checks));
    }
}
