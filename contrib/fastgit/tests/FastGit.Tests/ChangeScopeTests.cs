using static System.Buffers.Binary.BinaryPrimitives;
using static FastGit.ImportedDirectories;
using static FastGit.JournalFence;

namespace FastGit;

public sealed partial class JournalFenceTests
{
    private static readonly UInt128 OtherScope = (UInt128)1 << 96;

    // Two parents, one replacement, a separate directory move and three
    // final closes. Only two unlinks belong to the active interval.
    private static (ImportedDirectories Batch, DeferredDeletes Closes, long From) MixedScopes(
        bool earlierMove = false, string second = "second", UInt128? firstOwner = null,
        string name = "first", uint ancestor = 9, bool exterior = false, bool shared = false)
    {
        var batch = new ImportedDirectories();
        var closes = new DeferredDeletes();
        var rows = new List<(UInt128 Child, UInt128 Parent, uint Reason, bool Directory)>();
        UInt128 other = OtherScope;
        void Move(uint child)
        {
            rows.Add((child, 1, 0x1000, true));
            rows.Add((child, 2, 0x2000, true));
            rows.Add((child, 2, 0x80002000, true));
        }
        if (earlierMove) Move(5);
        foreach (UInt128 id in new UInt128[] { 22, other + 22, 23 })
            foreach (uint reason in new uint[] { 0x100, 0x102, 0x80000102 })
                rows.Add((id, id == 23 ? 21 : id - 1, reason, false));
        rows.Add((23, 21, LinkClose, false));
        int first = earlierMove ? 0 : rows.Count;
        rows.Add((22, 21, LinkClose, false));
        rows.Add((31, 21, 0x1000, false));
        if (!earlierMove) Move(3);
        rows.Add((other + 22, other + 21, LinkClose, false));
        rows.Add((31, 21, 0x2000, false));
        rows.Add((31, 21, 0x80002000, false));
        if (exterior)
        {
            if (shared) rows.Add((72, 90, 0x80000002, false));
            rows.Add((72, 71, DeleteClose, false));
            rows.Add((71, 70, DeleteClose, true));
        }
        foreach (UInt128 id in new UInt128[] { other + 22, 23, 22 })
        {
            Assert.True(closes.Add(id, Usn(rows.Count)));
            rows.Add((id, 0, DeleteClose, false));
        }

        long at = Usn(0);
        for (int i = 0; i < rows.Count; i++)
        {
            var (child, parent, reason, directory) = rows[i];
            var page = ChildPage(at, 3, child, parent, reason, directory);
            if (!directory) WriteUInt32LittleEndian(page.AsSpan(8 + 68), 0x20);
            Assert.True(closes.Replay(page, ref at, Usn(rows.Count),
                collectRemoved: true, moveStart: Usn(first)));
            if (i < first) continue;
            if (parent == 0) batch.RecordTerminal(closes);
            else
            {
                if (child == 22 && reason == LinkClose) parent = firstOwner ?? parent;
                batch.Record(new(parent, true), child, reason,
                    directory ? FileAttributes.Directory : FileAttributes.Archive);
            }
        }
        if (exterior)
        {
            batch.Locate(new(70, true) { DeletedSubtree = true }, null);
            if (shared) batch.Locate(new(90, true), "matched");
        }
        batch.Locate(new(1, true), "left");
        batch.Locate(new(2, true), "right");
        batch.Locate(new(21, true), name);
        batch.Locate(new(other + 21, true), second);
        const string root = @"E:\tree";
        string one = root + "\\" + name.Replace('/', '\\'), two = root + @"\second";
        Assert.True(closes.CheckMoves);
        if (!closes.Confirm(_ => true, [(one, new(1, 21)), (two, new(1, other + 21))],
            p => new(1, p.EndsWith(@"\right\5", StringComparison.Ordinal) ? ancestor : 9u)))
            return (batch, closes, Usn(first));
        Assert.True(closes.TryScope(root, one, 2));
        Assert.True(closes.TryScope(root, two, 2));
        return (batch, closes, Usn(first));

        static long Usn(int i) => 100L * (i + 1);
    }

    [Fact]
    public void DirectoryBoundaryCombinesUnlinksAcrossParentsAndConfirmsTheirUnion()
    {
        var (batch, closes, from) = MixedScopes();
        Assert.False(batch.VerifyTerminals(closes, from));
        Assert.True(batch.VerifyTerminals(closes, from, ["first", "second"]));
        Assert.True(batch.HasScopedUnlinks);
        var checks = BoundaryChecks with
        {
            Gone = id => id == 22 || id == OtherScope + 22,
            Confirm = (ids, _) => ids.SetEquals([1, 2, 3, 21, 22, 31, OtherScope + 21, OtherScope + 22]),
            Watch = new([], (_, _) => throw new InvalidOperationException())
        };
        BoundaryPlan? Check(LateWriteChecks verify) =>
            batch.CheckBoundaries([], true, BoundaryName, verify, watch: new([], _ => false));
        var plan = Assert.NotNull(Check(checks));
        Assert.Equal(["first", "left", "right", "second"], plan.Scopes.Select(p => p.Path).Order());
        Assert.All(plan.Scopes, p => Assert.Equal(ChangeKind.Removed, p.Kind));
        Assert.Null(Check(checks with { Gone = id => id == 22 }));
        Assert.Null(Check(checks with { Parent = f => f.ParentId != 21 }));
        Assert.Null(Check(checks with { Confirm = (_, _) => false }));
        batch.Record(new(21, true), 22, LinkClose, FileAttributes.Archive);
        Assert.False(batch.HasScopedUnlinks);
        Assert.Null(Check(checks));
        Assert.False(batch.VerifyTerminals(closes, from, ["first", "second"]));
    }

    [Fact]
    public void DirectoryBoundaryRequiresExactUnlinkCoverage()
    {
        var (batch, closes, from) = MixedScopes();
        Assert.False(batch.VerifyTerminals(closes, from - 100, ["first", "second"]));
        Assert.False(batch.VerifyTerminals(closes, from + 100, ["first", "second"]));
        Assert.False(batch.VerifyTerminals(closes, from, ["first"]));
        Assert.False(batch.VerifyTerminals(closes, from, ["first", "other"]));
        var (alias, history, start) = MixedScopes(second: "SECOND");
        Assert.False(alias.VerifyTerminals(history, start, ["first", "SECOND"]));
        var (wrong, other, begin) = MixedScopes(firstOwner: OtherScope + 21);
        Assert.False(wrong.VerifyTerminals(other, begin, ["first", "second"]));
        batch.Record(new(61, true), 62, LinkClose, FileAttributes.Archive);
        batch.Locate(new(61, true), null);
        Assert.False(batch.VerifyTerminals(closes, from, ["first", "second"]));
    }

    [Theory]
    [InlineData("first", 9, true, true)]
    [InlineData("right/5/first", 5, false, false)]
    [InlineData("right/5/first", 9, true, false)]
    public void DirectoryBoundaryChecksAnEarlierMoveBeforeTheFirstBirth(
        string name, uint ancestor, bool verified, bool accepted)
    {
        var (batch, closes, from) = MixedScopes(earlierMove: true, name: name, ancestor: ancestor);
        Assert.Equal(verified, batch.VerifyTerminals(closes, from, [name, "second"]));
        var plan = batch.CheckBoundaries([], true, BoundaryName, BoundaryChecks, watch: new([], _ => false));
        Assert.Equal(accepted, plan != null);
    }

    [Fact]
    public void DirectoryBoundaryBindsExteriorDeletesToTheSameSuffix()
    {
        var (batch, closes, from) = MixedScopes(exterior: true);
        Assert.True(batch.VerifyTerminals(closes, from, ["first", "second"]));
        var checks = BoundaryChecks with
        {
            Outside = id => id == 70,
            Confirm = (ids, _) => ids.IsSupersetOf([21, 22, 70, 71, 72])
        };
        BoundaryPlan? Check(ImportedDirectories capture, LateWriteChecks verify) =>
            capture.CheckBoundaries([], true, BoundaryName, verify, watch: new([], _ => false));
        var plan = Assert.NotNull(Check(batch, checks));
        Assert.Equal(4, plan.Scopes.Count);
        Assert.Null(Check(batch, checks with { Outside = _ => false }));
        Assert.Null(Check(batch, checks with { Gone = id => id != 72 }));
        Assert.Null(Check(batch, checks with { Confirm = (ids, _) => !ids.Contains(72) }));

        // An already matched local write can precede the exterior loss.
        var (shared, history, start) = MixedScopes(exterior: true, shared: true);
        Assert.True(shared.VerifyTerminals(history, start, ["first", "second"]));
        Assert.Null(Check(shared, checks));
    }
}
